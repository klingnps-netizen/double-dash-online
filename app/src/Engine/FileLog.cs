using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Ddo.Engine
{
    /// <summary>
    /// The two plain-English log files (CONTRACTS.md 12): logs\app.log and logs\online.log.
    /// At start-up the files of the previous session become *.previous.log. Write() only queues the
    /// line; a background thread writes it within half a second, so logging never blocks the frame
    /// path and never throws. A file stops growing at 5 MB. As a last line of defence, anything that
    /// looks like an IPv4 address is blanked before it reaches the disk.
    /// </summary>
    internal sealed class FileLog : ILog, IDisposable
    {
        public const long MaxFileBytes = 5L * 1024 * 1024;
        public const int MaxQueuedLines = 20000;
        public const string AddressBlank = "[address removed]";

        private sealed class Pending
        {
            public LogChannel Channel;
            public string Text;
        }

        private sealed class Sink
        {
            public string BaseName;
            public string Path;
            public FileStream Stream;
            public long Bytes;
            public bool Full;
            public bool Broken;
        }

        private readonly object queueGate = new object();
        private readonly object writeGate = new object();
        private readonly List<Pending> queue = new List<Pending>();
        private readonly AutoResetEvent wake = new AutoResetEvent(false);
        private readonly IClock clock;
        private readonly string dir;
        private readonly Sink[] sinks = new Sink[2];
        private readonly long maxBytes;
        private Thread writer;
        private volatile bool stopping;
        private int dropped;

        public FileLog(string logsDir, IClock clock) : this(logsDir, clock, MaxFileBytes, true) { }

        internal FileLog(string logsDir, IClock clock, long maxFileBytes, bool startThread)
        {
            this.clock = clock ?? new SystemClock();
            dir = logsDir;
            maxBytes = maxFileBytes;
            sinks[(int)LogChannel.App] = OpenSink("app");
            sinks[(int)LogChannel.Online] = OpenSink("online");
            if (startThread)
            {
                writer = new Thread(WriterLoop);
                writer.IsBackground = true;
                writer.Name = "ddo-log";
                writer.Start();
            }
        }

        /// <summary>Full path of the file a channel writes to, or null when it could not be opened.</summary>
        public string PathOf(LogChannel channel)
        {
            Sink s = sinks[(int)channel];
            return s == null || s.Broken ? null : s.Path;
        }

        public void Write(LogChannel channel, string source, string line)
        {
            try
            {
                if (stopping) return;
                Pending p = new Pending();
                p.Channel = channel == LogChannel.Online ? LogChannel.Online : LogChannel.App;
                p.Text = LogFormat.FileLine(clock.UtcNow, source, line);
                lock (queueGate)
                {
                    if (queue.Count >= MaxQueuedLines)
                    {
                        dropped++;
                        return;
                    }
                    queue.Add(p);
                }
                wake.Set();
            }
            catch (Exception)
            {
                // Logging must never throw.
            }
        }

        /// <summary>Writes everything queued so far to disk. Safe from any thread.</summary>
        public void Flush()
        {
            try
            {
                Drain();
            }
            catch (Exception) { }
        }

        public void Dispose()
        {
            if (stopping) return;
            stopping = true;
            try
            {
                wake.Set();
                Thread t = writer;
                if (t != null && t != Thread.CurrentThread) t.Join(2000);
                Drain();
                lock (writeGate)
                {
                    for (int i = 0; i < sinks.Length; i++)
                    {
                        Sink s = sinks[i];
                        if (s != null && s.Stream != null)
                        {
                            try { s.Stream.Dispose(); } catch (Exception) { }
                            s.Stream = null;
                        }
                    }
                }
            }
            catch (Exception) { }
        }

        private void WriterLoop()
        {
            while (!stopping)
            {
                try
                {
                    wake.WaitOne(500);
                    Drain();
                }
                catch (Exception)
                {
                    // Keep the thread alive whatever happens.
                }
            }
        }

        private void Drain()
        {
            lock (writeGate)
            {
                List<Pending> batch;
                int lost;
                lock (queueGate)
                {
                    if (queue.Count == 0 && dropped == 0) return;
                    batch = new List<Pending>(queue);
                    queue.Clear();
                    lost = dropped;
                    dropped = 0;
                }
                for (int i = 0; i < batch.Count; i++)
                {
                    WriteLine(sinks[(int)batch[i].Channel], batch[i].Text);
                }
                if (lost > 0)
                {
                    WriteLine(sinks[(int)LogChannel.App], LogFormat.FileLine(clock.UtcNow, "engine",
                        lost.ToString(CultureInfo.InvariantCulture) + " log lines were skipped because too many arrived at once."));
                }
                for (int i = 0; i < sinks.Length; i++)
                {
                    Sink s = sinks[i];
                    if (s != null && s.Stream != null)
                    {
                        try { s.Stream.Flush(); } catch (Exception) { s.Broken = true; }
                    }
                }
            }
        }

        private void WriteLine(Sink sink, string text)
        {
            if (sink == null || sink.Broken || sink.Full || sink.Stream == null) return;
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(ScrubAddresses(text) + "\r\n");
                if (sink.Bytes + bytes.Length > maxBytes)
                {
                    sink.Full = true;
                    byte[] last = Encoding.UTF8.GetBytes(LogFormat.FileLine(clock.UtcNow, "engine",
                        "This log reached its size limit and stopped here.") + "\r\n");
                    sink.Stream.Write(last, 0, last.Length);
                    sink.Bytes += last.Length;
                    return;
                }
                sink.Stream.Write(bytes, 0, bytes.Length);
                sink.Bytes += bytes.Length;
            }
            catch (Exception)
            {
                sink.Broken = true;
            }
        }

        /// <summary>
        /// Previous session's file becomes *.previous.log (replacing the older one), then a fresh
        /// file is opened. If another running copy of the app holds the file, a numbered file
        /// (app.2.log ...) is used instead so two copies on one PC never fight over a log.
        /// </summary>
        private Sink OpenSink(string baseName)
        {
            Sink sink = new Sink();
            sink.BaseName = baseName;
            if (!PathLayout.EnsureDir(dir))
            {
                sink.Broken = true;
                return sink;
            }
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                string stem = attempt == 1 ? baseName : baseName + "." + attempt.ToString(CultureInfo.InvariantCulture);
                string current = Path.Combine(dir, stem + ".log");
                string previous = Path.Combine(dir, stem + ".previous.log");
                try
                {
                    if (File.Exists(current))
                    {
                        if (File.Exists(previous)) File.Delete(previous);
                        File.Move(current, previous);
                    }
                    sink.Stream = new FileStream(current, FileMode.Create, FileAccess.Write, FileShare.Read, 4096);
                    sink.Path = current;
                    string first = "Double Dash Online " + Proto.AppVersion + ", protocol "
                        + Proto.ProtocolVersion.ToString(CultureInfo.InvariantCulture) + ", session started "
                        + clock.UtcNow.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ".";
                    byte[] bytes = Encoding.UTF8.GetBytes(first + "\r\n");
                    sink.Stream.Write(bytes, 0, bytes.Length);
                    sink.Stream.Flush();
                    sink.Bytes = bytes.Length;
                    return sink;
                }
                catch (Exception)
                {
                    if (sink.Stream != null)
                    {
                        try { sink.Stream.Dispose(); } catch (Exception) { }
                        sink.Stream = null;
                    }
                }
            }
            sink.Broken = true;
            return sink;
        }

        /// <summary>
        /// Replaces anything shaped like a dotted IPv4 address (four numbers 0-255 separated by dots,
        /// not part of a longer number or word) with "[address removed]". Version numbers with three
        /// parts ("1.0.0") are left alone.
        /// </summary>
        internal static string ScrubAddresses(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('.') < 0) return text;
            StringBuilder sb = null;
            int i = 0;
            int copiedTo = 0;
            while (i < text.Length)
            {
                if (IsDigit(text[i]) && (i == 0 || !IsWordChar(text[i - 1]) && text[i - 1] != '.'))
                {
                    int end = MatchAddress(text, i);
                    if (end > 0)
                    {
                        if (sb == null) sb = new StringBuilder(text.Length + 16);
                        sb.Append(text, copiedTo, i - copiedTo);
                        sb.Append(AddressBlank);
                        i = end;
                        copiedTo = end;
                        continue;
                    }
                }
                i++;
            }
            if (sb == null) return text;
            sb.Append(text, copiedTo, text.Length - copiedTo);
            return sb.ToString();
        }

        // Returns the index just past an address that starts at 'start', or -1.
        private static int MatchAddress(string t, int start)
        {
            int pos = start;
            for (int part = 0; part < 4; part++)
            {
                int digits = 0;
                int value = 0;
                while (pos < t.Length && IsDigit(t[pos]) && digits < 4)
                {
                    value = value * 10 + (t[pos] - '0');
                    pos++;
                    digits++;
                }
                if (digits == 0 || digits > 3 || value > 255) return -1;
                if (part < 3)
                {
                    if (pos >= t.Length || t[pos] != '.') return -1;
                    pos++;
                }
            }
            if (pos < t.Length)
            {
                char next = t[pos];
                if (IsWordChar(next)) return -1;
                // "1.2.3.4.5" is a longer dotted number, not an address.
                if (next == '.' && pos + 1 < t.Length && IsDigit(t[pos + 1])) return -1;
            }
            return pos;
        }

        private static bool IsDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static bool IsWordChar(char c)
        {
            return char.IsLetterOrDigit(c) || c == '_';
        }
    }
}
