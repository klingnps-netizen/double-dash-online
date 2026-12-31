using System;
using System.IO;

namespace Ddo.NetL2
{
    /// <summary>
    /// Writes Ethernet frames to a classic pcap file (magic a1b2c3d4, version 2.4, link type 1),
    /// readable by Wireshark. Diagnostics only. Thread-safe. Never throws: a write error closes
    /// the file and sets Failed. Stops by itself at MaxBytes.
    /// The file holds game traffic of the virtual LAN (10.77.x.x addresses only, no real addresses).
    /// </summary>
    internal sealed class PcapWriter : IDisposable
    {
        internal const long DefaultMaxBytes = 256L * 1024 * 1024;
        private static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private readonly object gate = new object();
        private readonly long maxBytes;
        private Stream stream;
        private long written;
        private long frames;
        private bool failed;
        private bool full;

        public PcapWriter(string path) : this(path, DefaultMaxBytes) { }

        public PcapWriter(string path, long maxBytes)
        {
            this.maxBytes = maxBytes;
            try
            {
                stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024);
                byte[] header = new byte[24];
                WriteU32(header, 0, 0xA1B2C3D4u);
                WriteU16(header, 4, 2);
                WriteU16(header, 6, 4);
                // time zone 0, accuracy 0
                WriteU32(header, 16, 65535);
                WriteU32(header, 20, 1);
                stream.Write(header, 0, header.Length);
                written = header.Length;
            }
            catch (Exception)
            {
                failed = true;
                CloseQuietly();
            }
        }

        public bool Failed { get { lock (gate) { return failed; } } }
        public bool Full { get { lock (gate) { return full; } } }
        public long FramesWritten { get { lock (gate) { return frames; } } }
        public bool IsOpen { get { lock (gate) { return stream != null; } } }

        public void Write(DateTime utcNow, byte[] frame)
        {
            if (frame == null) return;
            lock (gate)
            {
                if (stream == null) return;
                int length = Math.Min(frame.Length, 65535);
                if (written + 16 + length > maxBytes)
                {
                    full = true;
                    CloseQuietly();
                    return;
                }
                try
                {
                    long ticks = (utcNow - UnixEpoch).Ticks;
                    if (ticks < 0) ticks = 0;
                    long seconds = ticks / TimeSpan.TicksPerSecond;
                    long micros = (ticks % TimeSpan.TicksPerSecond) / 10;
                    byte[] record = new byte[16];
                    WriteU32(record, 0, (uint)seconds);
                    WriteU32(record, 4, (uint)micros);
                    WriteU32(record, 8, (uint)length);
                    WriteU32(record, 12, (uint)frame.Length);
                    stream.Write(record, 0, 16);
                    stream.Write(frame, 0, length);
                    written += 16 + length;
                    frames++;
                }
                catch (Exception)
                {
                    failed = true;
                    CloseQuietly();
                }
            }
        }

        public void Flush()
        {
            lock (gate)
            {
                if (stream == null) return;
                try
                {
                    stream.Flush();
                }
                catch (Exception)
                {
                    failed = true;
                    CloseQuietly();
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                CloseQuietly();
            }
        }

        private void CloseQuietly()
        {
            Stream s = stream;
            stream = null;
            if (s == null) return;
            try { s.Flush(); } catch (Exception) { }
            try { s.Dispose(); } catch (Exception) { }
        }

        // pcap files are written in the byte order of the writer; little-endian here.
        private static void WriteU32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v;
            b[o + 1] = (byte)(v >> 8);
            b[o + 2] = (byte)(v >> 16);
            b[o + 3] = (byte)(v >> 24);
        }

        private static void WriteU16(byte[] b, int o, int v)
        {
            b[o] = (byte)v;
            b[o + 1] = (byte)(v >> 8);
        }
    }
}
