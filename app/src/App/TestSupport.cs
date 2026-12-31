using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.App
{
    /// <summary>
    /// TEST MODE only (--test-loopback). A socket that can talk to this PC and nothing else: a
    /// datagram for any address outside 127.0.0.0/8 is dropped here and counted, so a scripted run
    /// cannot reach another machine whatever the rest of the app decides to send.
    /// </summary>
    internal sealed class LoopbackOnlyTransport : ITransport
    {
        private readonly ITransport inner;
        private readonly LinkImpairment link;
        private readonly SortedDictionary<long, Action> late = new SortedDictionary<long, Action>();
        private readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        private readonly Random random = new Random();
        private volatile bool closed;
        private long serial;
        private long refused;

        public LoopbackOnlyTransport(ITransport inner, LinkImpairment linkOrNull)
        {
            this.inner = inner;
            link = linkOrNull;
            if (link != null)
            {
                Thread t = new Thread(SendLate);
                t.IsBackground = true;
                t.Priority = ThreadPriority.AboveNormal;
                t.Start();
            }
            inner.Received += OnInner;
        }

        public event DatagramHandler Received;
        public IPEndPoint LocalEndPoint { get { return inner.LocalEndPoint; } }
        public long RefusedSends { get { return Interlocked.Read(ref refused); } }

        public void Start()
        {
            inner.Start();
        }

        public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (to == null || !IPAddress.IsLoopback(to.Address))
            {
                Interlocked.Increment(ref refused);
                return;
            }
            if (link == null)
            {
                inner.Send(datagram, offset, count, to);
                return;
            }
            byte[] copy = new byte[count];
            Buffer.BlockCopy(datagram, offset, copy, 0, count);
            lock (late)
            {
                if (random.NextDouble() * 100 < link.LossPercent) return;
                long due = watch.ElapsedMilliseconds + link.DelayMs + random.Next(link.JitterMs + 1);
                late.Add(due << 24 | serial++ & 0xFFFFFF, delegate { inner.Send(copy, 0, count, to); });
            }
        }

        private void SendLate()
        {
            List<Action> due = new List<Action>();
            while (!closed)
            {
                due.Clear();
                lock (late)
                {
                    long now = watch.ElapsedMilliseconds;
                    List<long> keys = new List<long>();
                    foreach (KeyValuePair<long, Action> e in late)
                    {
                        if (e.Key >> 24 > now) break;
                        keys.Add(e.Key);
                        due.Add(e.Value);
                    }
                    for (int i = 0; i < keys.Count; i++) late.Remove(keys[i]);
                }
                for (int i = 0; i < due.Count; i++)
                {
                    try { due[i](); }
                    catch (ObjectDisposedException) { return; }
                }
                Thread.Sleep(1);
            }
        }

        private void OnInner(byte[] datagram, IPEndPoint from)
        {
            if (from == null || !IPAddress.IsLoopback(from.Address)) return;
            DatagramHandler h = Received;
            if (h != null) h(datagram, from);
        }

        public void Dispose()
        {
            closed = true;
            inner.Received -= OnInner;
            inner.Dispose();
        }
    }

    /// <summary>
    /// TEST MODE only (--test-loopback). The outside world as one PC: the socket binds one loopback
    /// address, "the home network" is the other test instances' loopback addresses, there are no STUN
    /// servers to ask (the connection test is told a scripted answer without sending anything), and
    /// no router is ever asked to open a port.
    /// </summary>
    internal sealed class LoopbackEnvironment : INetworkEnvironment
    {
        private readonly ILog log;
        private readonly IPAddress me;
        private readonly IPAddress[] peers;
        private readonly IPAddress pretendPublic;
        private readonly IPortMapper mapper = new Ddo.NetOverlay.FakePortMapper(false, null);
        private readonly object gate = new object();
        private readonly LinkImpairment link;
        private LoopbackOnlyTransport transport;

        public LoopbackEnvironment(ILog log, IPAddress me, IPAddress[] peers, IPAddress pretendPublic)
            : this(log, me, peers, pretendPublic, null)
        {
        }

        public LoopbackEnvironment(ILog log, IPAddress me, IPAddress[] peers, IPAddress pretendPublic, LinkImpairment linkOrNull)
        {
            if (me == null || !IPAddress.IsLoopback(me)) throw new ArgumentException("A test instance binds a 127.x.x.x address only.");
            this.log = log ?? NullLog.Instance;
            this.me = me;
            this.peers = peers ?? new IPAddress[0];
            this.pretendPublic = pretendPublic;
            link = linkOrNull;
        }

        public IPortMapper PortMapper { get { return mapper; } }

        /// <summary>Datagrams this instance tried to send off this PC (all refused).</summary>
        public long RefusedSends
        {
            get
            {
                lock (gate) { return transport == null ? 0 : transport.RefusedSends; }
            }
        }

        public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount)
        {
            // Whatever was asked for, a test instance binds its own loopback address only. The real
            // environment (router, name lookups) is never even created in test mode.
            if (portCount < 1) portCount = 1;
            for (int i = 0; i < portCount; i++)
            {
                int port = preferredPort + i;
                if (port < 1 || port > 65535) break;
                try
                {
                    LoopbackOnlyTransport t = new LoopbackOnlyTransport(new Ddo.NetOverlay.UdpTransport(me, port, log), link);
                    lock (gate) { transport = t; }
                    return t;
                }
                catch (System.Net.Sockets.SocketException)
                {
                    // busy: try the next one
                }
            }
            throw new IOException("No free network port was found for the test instance.");
        }

        public IPEndPoint[] ResolveStunServers()
        {
            // No name lookup. Two made-up loopback "servers" so the test's bookkeeping has two entries;
            // the scripted STUN below never sends to them.
            return new IPEndPoint[] { new IPEndPoint(IPAddress.Loopback, 3478), new IPEndPoint(IPAddress.Loopback, 3479) };
        }

        public IPAddress[] GetLanAddresses()
        {
            return new IPAddress[] { me };
        }

        public IPAddress[] GetBroadcastAddresses()
        {
            return (IPAddress[])peers.Clone();
        }

        public IStun CreateStun()
        {
            if (pretendPublic == null) return new Ddo.NetOverlay.FakeStun();
            int port;
            lock (gate) { port = transport == null ? Proto.OverlayPortFirst : transport.LocalEndPoint.Port; }
            IPEndPoint seen = new IPEndPoint(pretendPublic, port);
            return new Ddo.NetOverlay.FakeStun(seen, seen);
        }
    }

    /// <summary>
    /// Drives the real window from a text file, one command a line, for the two-instances-on-one-PC
    /// test. It presses the same buttons a player would (through IUiDriver) and writes what it saw
    /// to the result file. The first command that fails ends the run with exit code 2.
    ///
    ///   wait page NAME [ms]        until the page is NAME (Setup, MainMenu, Online, Join, Busy, Lobby, InGame ...)
    ///   wait text "TEXT" [ms]      until the window shows TEXT somewhere
    ///   wait notext "TEXT" [ms]    until the window no longer shows TEXT
    ///   wait button "LABEL" [ms]   until a button with LABEL can be chosen
    ///   wait file PATH [ms]        until the file exists and is not empty
    ///   wait members N [ms]        until the room has N players
    ///   wait phase NAME [ms]       until the room phase is lobby / linking / racing
    ///   wait stage NAME [ms]       until my own game's stage is idle / booted / waiting / searching / linked / racing
    ///   wait out [ms]              until this instance is in no room
    ///   press "LABEL"              choose the button with that label
    ///   key NAME                   up down left right accept back paste copy backspace tab
    ///   type TEXT                  type characters
    ///   type-file PATH             type the first line of a file (a room code written by another instance)
    ///   paste-file PATH            put a file's first line on the private clipboard and press Paste
    ///   clip-to-file PATH          write the private clipboard to a file
    ///   drop PATH                  drop a file on the window
    ///   expect text "TEXT"         fail unless the window shows TEXT now
    ///   expect notext "TEXT"       fail if the window shows TEXT now
    ///   status TAG                 write the app's state (phase, room, players, links) to the result file
    ///   dump TAG                   write the page, its buttons and all its text to the result file
    ///   touch PATH                 create a marker file (so another instance can wait for it)
    ///   sleep MS
    ///   close                      close the window
    ///
    /// The result file may contain a room code; it is a test artefact and belongs in a scratch folder.
    /// </summary>
    internal sealed class ScriptRunner
    {
        private readonly string[] lines;
        private readonly string resultPath;
        private readonly AppController controller;
        private readonly object gate = new object();
        private int failures;

        public ScriptRunner(string scriptPath, string resultPath, AppController controller)
        {
            lines = File.ReadAllLines(scriptPath);
            this.resultPath = resultPath;
            this.controller = controller;
            if (!string.IsNullOrEmpty(resultPath))
            {
                try { File.WriteAllText(resultPath, ""); }
                catch (Exception) { }
            }
        }

        public int Failures { get { lock (gate) { return failures; } } }
        public bool Finished { get; private set; }

        public void Run(Ddo.Ui.IUiDriver ui)
        {
            Out("SCRIPT start, " + lines.Length + " lines");
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                string problem;
                try
                {
                    problem = Step(ui, line);
                }
                catch (Exception e)
                {
                    problem = "threw " + e.GetType().Name;
                }
                if (problem == null)
                {
                    Out("OK   " + line);
                    continue;
                }
                lock (gate) { failures++; }
                Out("FAIL " + line + " : " + problem);
                Dump(ui, "at-failure");
                Out(controller.DescribeForTest("at-failure"));
                break;
            }
            Out("SCRIPT end, failures " + Failures);
            Finished = true;
            ui.Close();
        }

        private string Step(Ddo.Ui.IUiDriver ui, string line)
        {
            List<string> w = Words(line);
            if (w.Count == 0) return null;
            string cmd = w[0].ToLowerInvariant();
            switch (cmd)
            {
                case "wait":
                    return Wait(ui, w);
                case "press":
                    if (w.Count < 2) return "press needs a label";
                    return ui.Press(w[1]) ? null : "no such button, or it is off. Buttons: " + string.Join(" | ", ui.Buttons);
                case "key":
                    if (w.Count < 2) return "key needs a name";
                    return ui.Key(w[1]) ? null : "unknown key";
                case "type":
                    if (w.Count < 2) return "type needs text";
                    ui.Type(w[1]);
                    return null;
                case "type-file":
                    {
                        string text = FirstLine(w.Count < 2 ? null : w[1]);
                        if (text == null) return "file missing or empty";
                        ui.Type(text);
                        return null;
                    }
                case "paste-file":
                    {
                        string text = FirstLine(w.Count < 2 ? null : w[1]);
                        if (text == null) return "file missing or empty";
                        ui.Clipboard = text;
                        ui.Key("paste");
                        return null;
                    }
                case "clip-to-file":
                    {
                        if (w.Count < 2) return "clip-to-file needs a path";
                        string clip = ui.Clipboard;
                        if (string.IsNullOrEmpty(clip)) return "the clipboard is empty";
                        string tmp = w[1] + ".tmp";
                        File.WriteAllText(tmp, clip);
                        if (File.Exists(w[1])) File.Delete(w[1]);
                        File.Move(tmp, w[1]);
                        return null;
                    }
                case "drop":
                    if (w.Count < 2) return "drop needs a path";
                    ui.Drop(w[1]);
                    return null;
                case "expect":
                    {
                        if (w.Count < 3) return "expect needs a kind and a text";
                        bool has = ui.ScreenText.IndexOf(w[2], StringComparison.OrdinalIgnoreCase) >= 0;
                        if (w[1] == "text") return has ? null : "the window does not show it";
                        if (w[1] == "notext") return has ? "the window shows it" : null;
                        return "unknown expect kind";
                    }
                case "status":
                    Out(controller.DescribeForTest(w.Count > 1 ? w[1] : ""));
                    return null;
                case "dump":
                    Dump(ui, w.Count > 1 ? w[1] : "");
                    return null;
                case "touch":
                    if (w.Count < 2) return "touch needs a path";
                    File.WriteAllText(w[1], "x");
                    return null;
                case "sleep":
                    Thread.Sleep(w.Count > 1 ? ParseInt(w[1], 100) : 100);
                    return null;
                case "close":
                    ui.Close();
                    return null;
                default:
                    return "unknown command";
            }
        }

        private string Wait(Ddo.Ui.IUiDriver ui, List<string> w)
        {
            if (w.Count < 2) return "wait needs a kind";
            string kind = w[1].ToLowerInvariant();
            string what = w.Count > 2 ? w[2] : "";
            int timeout;
            if (kind == "out")
            {
                timeout = w.Count > 2 ? ParseInt(w[2], 15000) : 15000;
            }
            else
            {
                timeout = w.Count > 3 ? ParseInt(w[3], 15000) : 15000;
            }
            long until = Environment.TickCount + timeout;
            string last = "";
            for (;;)
            {
                switch (kind)
                {
                    case "page":
                        last = ui.Page;
                        if (string.Equals(last, what, StringComparison.OrdinalIgnoreCase)) return null;
                        break;
                    case "text":
                        if (ui.ScreenText.IndexOf(what, StringComparison.OrdinalIgnoreCase) >= 0) return null;
                        last = "page " + ui.Page;
                        break;
                    case "notext":
                        if (ui.ScreenText.IndexOf(what, StringComparison.OrdinalIgnoreCase) < 0) return null;
                        last = "page " + ui.Page;
                        break;
                    case "button":
                        {
                            string[] buttons = ui.Buttons;
                            for (int i = 0; i < buttons.Length; i++)
                            {
                                if (buttons[i].IndexOf(what, StringComparison.OrdinalIgnoreCase) >= 0 && !buttons[i].EndsWith(" (off)", StringComparison.Ordinal)) return null;
                            }
                            last = "buttons: " + string.Join(" | ", buttons);
                            break;
                        }
                    case "file":
                        if (FirstLine(what) != null) return null;
                        last = "no such file yet";
                        break;
                    case "members":
                        {
                            AppStatus s = controller.Status;
                            int n = s.Room == null ? 0 : s.Room.Members.Length;
                            if (n == ParseInt(what, -1)) return null;
                            last = "members " + n;
                            break;
                        }
                    case "phase":
                        {
                            AppStatus s = controller.Status;
                            last = s.Room == null ? "no room" : RoomPhaseText.ToWire(s.Room.Phase);
                            if (string.Equals(last, what, StringComparison.OrdinalIgnoreCase)) return null;
                            break;
                        }
                    case "stage":
                        {
                            last = GameStageText.ToWire(controller.Status.Stage);
                            if (string.Equals(last, what, StringComparison.OrdinalIgnoreCase)) return null;
                            break;
                        }
                    case "out":
                        {
                            AppStatus s = controller.Status;
                            if (s.Phase != AppPhase.InRoom && s.Phase != AppPhase.Joining && s.Phase != AppPhase.Creating) return null;
                            last = "phase " + s.Phase;
                            break;
                        }
                    default:
                        return "unknown wait kind";
                }
                if (unchecked(Environment.TickCount - until) > 0) return "timed out after " + timeout + " ms (" + last + ")";
                Thread.Sleep(50);
            }
        }

        private void Dump(Ddo.Ui.IUiDriver ui, string tag)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("DUMP ").Append(tag).Append(" page=").Append(ui.Page).Append('\n');
            sb.Append("  buttons: ").Append(string.Join(" | ", ui.Buttons)).Append('\n');
            string[] text = ui.ScreenText.Split('\n');
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i].Trim().Length > 0) sb.Append("  | ").Append(text[i].Trim()).Append('\n');
            }
            Out(sb.ToString().TrimEnd());
        }

        private void Out(string text)
        {
            if (string.IsNullOrEmpty(resultPath)) return;
            lock (gate)
            {
                try { File.AppendAllText(resultPath, DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text + "\r\n"); }
                catch (Exception) { }
            }
        }

        private static string FirstLine(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                string[] all = File.ReadAllLines(path);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Trim().Length > 0) return all[i].Trim();
                }
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int ParseInt(string text, int fallback)
        {
            int v;
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        /// <summary>Splits on spaces; "double quotes" keep a phrase together.</summary>
        private static List<string> Words(string line)
        {
            List<string> words = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool quoted = false;
            bool any = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"')
                {
                    quoted = !quoted;
                    any = true;
                    continue;
                }
                if (c == ' ' && !quoted)
                {
                    if (cur.Length > 0 || any) words.Add(cur.ToString());
                    cur.Length = 0;
                    any = false;
                    continue;
                }
                cur.Append(c);
            }
            if (cur.Length > 0 || any) words.Add(cur.ToString());
            return words;
        }
    }
}
