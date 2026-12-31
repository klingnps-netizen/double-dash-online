using System;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ddo.NetL2
{
    /// <summary>
    /// Stands in for the XLink Kai engine that Dolphin's "Broadband Adapter (XLink Kai)" talks to
    /// (CONTRACTS.md section 3, DESIGN 4.3 + 7.7.8). One Dolphin per port.
    ///
    /// Two ways to get datagrams: its own loopback socket (the product), or as one seat of a
    /// DolphinHub, where several local Dolphins share one socket (lab and test use).
    ///
    /// This class never sends "disconnected" - there is no code path that builds that text.
    /// </summary>
    internal sealed class DolphinPort : IDolphinPort
    {
        /// <summary>A different sender may take over once the known client has been silent this long.</summary>
        internal const int AdoptAfterSilenceMs = 2000;
        internal const int MaxOsdChars = 120;

        private static readonly byte[] FramePrefix = Encoding.ASCII.GetBytes("e;e;");
        private static readonly byte[] ConnectPrefix = Encoding.ASCII.GetBytes("connect;");
        private static readonly byte[] KeepalivePrefix = Encoding.ASCII.GetBytes("keepalive");
        private static readonly byte[] DisconnectPrefix = Encoding.ASCII.GetBytes("disconnect;");
        private static readonly byte[] KeepaliveMessage = Encoding.ASCII.GetBytes("keepalive;");

        private readonly object gate = new object();
        private readonly DolphinPortOptions options;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly LoopbackSocket socket;
        private readonly DolphinHub hub;

        private bool started;
        private IPEndPoint client;
        private byte[] learnedMac;
        private long lastHeardMs = -1;
        private long lastKeepaliveMs;
        private bool handlerFaultLogged;

        private long framesFromGame;
        private long framesToGame;
        private long framesTooBig;
        private long fromNonLoopback;
        private long unknownDatagrams;

        public event FrameHandler FrameFromGame;
        public event Action ClientAttached;
        public event Action<string> ClientLost;

        public DolphinPort(DolphinPortOptions options, IClock clock, ILog log)
        {
            this.options = options ?? new DolphinPortOptions();
            this.clock = clock ?? new SystemClock();
            this.log = log ?? NullLog.Instance;
            socket = new LoopbackSocket();
        }

        /// <summary>A seat of a hub: the hub owns the socket and hands this port its client's datagrams.</summary>
        internal DolphinPort(DolphinHub hub, IClock clock, ILog log)
        {
            this.hub = hub;
            options = new DolphinPortOptions();
            this.clock = clock ?? new SystemClock();
            this.log = log ?? NullLog.Instance;
        }

        public void Start()
        {
            lock (gate)
            {
                if (started) return;
            }
            if (socket != null)
            {
                try
                {
                    socket.Open(options.BindAddress, options.Port, HandleDatagram, "ddo-dolphin-port");
                }
                catch (SocketException e)
                {
                    throw new PortBusyException("The port the game needs on this PC is already in use.", e);
                }
            }
            lock (gate)
            {
                started = true;
            }
            // (A hub seat has no socket of its own; the hub logs once for all seats.)
            if (socket != null) log.App("l2", "Listening for the game on this PC.");
        }

        public void Stop()
        {
            bool was;
            lock (gate)
            {
                was = started;
                started = false;
                client = null;
                learnedMac = null;
                lastHeardMs = -1;
            }
            if (socket != null) socket.Close();
            if (was && socket != null) log.App("l2", "Stopped listening for the game.");
        }

        public void Dispose()
        {
            Stop();
        }

        public bool IsRunning
        {
            get
            {
                lock (gate)
                {
                    if (!started) return false;
                }
                return socket != null ? socket.IsOpen : hub.IsRunning;
            }
        }

        public IPEndPoint LocalEndPoint
        {
            get { return socket != null ? socket.LocalEndPoint : hub.LocalEndPoint; }
        }

        public bool IsClientAttached { get { lock (gate) { return client != null; } } }

        public byte[] LearnedMac
        {
            get
            {
                lock (gate)
                {
                    return learnedMac == null ? null : (byte[])learnedMac.Clone();
                }
            }
        }

        /// <summary>Where the attached Dolphin is, or null. Used by the hub to route datagrams.</summary>
        internal IPEndPoint ClientEndPoint { get { lock (gate) { return client; } } }

        public DolphinPortStats GetStats()
        {
            DolphinPortStats s = new DolphinPortStats();
            lock (gate)
            {
                s.FramesFromGame = framesFromGame;
                s.FramesToGame = framesToGame;
                s.FramesTooBig = framesTooBig + (socket != null ? socket.OversizedDatagrams : 0);
                s.DatagramsFromNonLoopback = fromNonLoopback;
                s.UnknownDatagrams = unknownDatagrams;
                s.LastHeardMs = lastHeardMs;
            }
            return s;
        }

        // ------------------------------------------------------------------------------------
        //  From Dolphin
        // ------------------------------------------------------------------------------------

        /// <summary>
        /// One datagram from the socket (or from a test). The buffer is only read during the call.
        /// Runs on the receive thread; raises ClientAttached, FrameFromGame and ClientLost("disconnect").
        /// </summary>
        internal void HandleDatagram(byte[] buffer, int length, IPEndPoint from)
        {
            if (buffer == null || length < 0 || length > buffer.Length) return;
            if (from == null || !IPAddress.IsLoopback(from.Address))
            {
                lock (gate) { fromNonLoopback++; }
                return;
            }

            long now = clock.NowMs;
            bool attached = false;
            bool lost = false;
            byte[] frame = null;
            byte[] reply = null;

            lock (gate)
            {
                if (!started) return;
                bool fromClient = client != null && client.Equals(from);

                if (StartsWith(buffer, length, FramePrefix))
                {
                    int frameLength = length - FramePrefix.Length;
                    if (frameLength > Proto.DolphinMaxFrameBytes)
                    {
                        framesTooBig++;
                        if (fromClient) lastHeardMs = now;
                        return;
                    }
                    if (!fromClient)
                    {
                        // 7.7.8: pick up a running game from its traffic - but never let a second
                        // program push aside a Dolphin that is alive.
                        if (client != null && now - lastHeardMs < AdoptAfterSilenceMs)
                        {
                            unknownDatagrams++;
                            return;
                        }
                        client = new IPEndPoint(from.Address, from.Port);
                        learnedMac = null;
                        lastKeepaliveMs = now;
                        attached = true;
                    }
                    lastHeardMs = now;
                    framesFromGame++;
                    frame = new byte[frameLength];
                    Buffer.BlockCopy(buffer, FramePrefix.Length, frame, 0, frameLength);
                    if (learnedMac == null && frameLength >= 12)
                    {
                        learnedMac = new byte[6];
                        Buffer.BlockCopy(frame, 6, learnedMac, 0, 6);
                    }
                }
                else if (StartsWith(buffer, length, ConnectPrefix))
                {
                    string id = ReadField(buffer, length, ConnectPrefix.Length);
                    if (id == null)
                    {
                        unknownDatagrams++;
                        return;
                    }
                    client = new IPEndPoint(from.Address, from.Port);
                    lastHeardMs = now;
                    lastKeepaliveMs = now;
                    learnedMac = ParseDolphinId(id);
                    reply = Encoding.ASCII.GetBytes("connected;" + id + ";");
                    attached = true;
                }
                else if (!fromClient)
                {
                    // Nothing else is accepted from a sender that is not the attached Dolphin.
                    unknownDatagrams++;
                    return;
                }
                else if (StartsWith(buffer, length, DisconnectPrefix))
                {
                    client = null;
                    learnedMac = null;
                    lastHeardMs = now;
                    lost = true;
                }
                else if (StartsWith(buffer, length, KeepalivePrefix))
                {
                    lastHeardMs = now;
                }
                else
                {
                    // "setting;chat;true;" and anything else Dolphin may say.
                    lastHeardMs = now;
                    unknownDatagrams++;
                }
            }

            if (reply != null) SendRaw(reply, reply.Length, from);
            if (attached)
            {
                log.App("l2", reply != null ? "The game connected to the link." : "The game was picked up from its network traffic.");
                RaiseAttached();
            }
            if (frame != null) RaiseFrame(frame);
            if (lost)
            {
                log.App("l2", "The game closed its link.");
                RaiseLost("disconnect");
            }
        }

        // ------------------------------------------------------------------------------------
        //  To Dolphin
        // ------------------------------------------------------------------------------------

        public bool Deliver(byte[] frame)
        {
            if (frame == null) return false;
            IPEndPoint to;
            lock (gate)
            {
                if (!started || client == null) return false;
                if (frame.Length > Proto.DolphinMaxFrameBytes)
                {
                    framesTooBig++;
                    return false;
                }
                to = client;
            }
            byte[] datagram = new byte[FramePrefix.Length + frame.Length];
            Buffer.BlockCopy(FramePrefix, 0, datagram, 0, FramePrefix.Length);
            Buffer.BlockCopy(frame, 0, datagram, FramePrefix.Length, frame.Length);
            if (!SendRaw(datagram, datagram.Length, to)) return false;
            lock (gate) { framesToGame++; }
            return true;
        }

        public bool Osd(string text)
        {
            IPEndPoint to;
            lock (gate)
            {
                if (!started || client == null) return false;
                to = client;
            }
            byte[] datagram = Encoding.ASCII.GetBytes("message;" + CleanOsdText(text));
            return SendRaw(datagram, datagram.Length, to);
        }

        /// <summary>ASCII only (anything else becomes '?'), at most 120 characters.</summary>
        internal static string CleanOsdText(string text)
        {
            if (text == null) return "";
            int n = Math.Min(text.Length, MaxOsdChars);
            StringBuilder sb = new StringBuilder(n);
            for (int i = 0; i < n; i++)
            {
                char c = text[i];
                sb.Append(c >= 0x20 && c <= 0x7E ? c : '?');
            }
            return sb.ToString();
        }

        public void Tick()
        {
            long now = clock.NowMs;
            IPEndPoint keepaliveTo = null;
            bool lost = false;
            lock (gate)
            {
                if (!started || client == null) return;
                if (now - lastHeardMs >= Proto.DolphinLostMs)
                {
                    client = null;
                    learnedMac = null;
                    lost = true;
                }
                else if (now - lastKeepaliveMs >= Proto.DolphinKeepaliveMs)
                {
                    lastKeepaliveMs = now;
                    keepaliveTo = client;
                }
            }
            if (keepaliveTo != null) SendRaw(KeepaliveMessage, KeepaliveMessage.Length, keepaliveTo);
            if (lost)
            {
                log.App("l2", "Nothing heard from the game for 15 seconds. Treating it as closed.");
                RaiseLost("silent");
            }
        }

        private bool SendRaw(byte[] data, int length, IPEndPoint to)
        {
            if (socket != null) return socket.Send(data, length, to);
            return hub.Send(data, length, to);
        }

        // ------------------------------------------------------------------------------------
        //  Helpers
        // ------------------------------------------------------------------------------------

        private static bool StartsWith(byte[] buffer, int length, byte[] prefix)
        {
            if (length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
            {
                if (buffer[i] != prefix[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// The field that starts at 'start' and ends before the next ';' (or the end). Null when it
        /// is empty, longer than 64 characters, or not plain printable ASCII - Dolphin's id is
        /// "dolphin" + its adapter address, 24 characters.
        /// </summary>
        private static string ReadField(byte[] buffer, int length, int start)
        {
            int end = start;
            while (end < length && buffer[end] != (byte)';') end++;
            int n = end - start;
            if (n <= 0 || n > 64) return null;
            for (int i = start; i < end; i++)
            {
                if (buffer[i] < 0x21 || buffer[i] > 0x7E) return null;
            }
            return Encoding.ASCII.GetString(buffer, start, n);
        }

        /// <summary>"dolphin00:09:bf:77:01:03" gives the six address bytes; anything else gives null.</summary>
        internal static byte[] ParseDolphinId(string id)
        {
            const string tag = "dolphin";
            if (id == null || id.Length < tag.Length + 17) return null;
            if (!id.StartsWith(tag, StringComparison.Ordinal)) return null;
            byte[] mac = new byte[6];
            int p = tag.Length;
            for (int i = 0; i < 6; i++)
            {
                int hi = HexValue(id[p]);
                int lo = HexValue(id[p + 1]);
                if (hi < 0 || lo < 0) return null;
                mac[i] = (byte)((hi << 4) | lo);
                p += 2;
                if (i < 5)
                {
                    if (id[p] != ':') return null;
                    p++;
                }
            }
            return mac;
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private void RaiseFrame(byte[] frame)
        {
            FrameHandler h = FrameFromGame;
            if (h == null) return;
            try
            {
                h(frame);
            }
            catch (Exception e)
            {
                HandlerFault(e);
            }
        }

        private void RaiseAttached()
        {
            Action h = ClientAttached;
            if (h == null) return;
            try
            {
                h();
            }
            catch (Exception e)
            {
                HandlerFault(e);
            }
        }

        private void RaiseLost(string why)
        {
            Action<string> h = ClientLost;
            if (h == null) return;
            try
            {
                h(why);
            }
            catch (Exception e)
            {
                HandlerFault(e);
            }
        }

        private void HandlerFault(Exception e)
        {
            bool first;
            lock (gate)
            {
                first = !handlerFaultLogged;
                handlerFaultLogged = true;
            }
            // The type only: an exception message could carry an address.
            if (first) log.App("l2", "A problem while handling game traffic (" + e.GetType().Name + "). Carrying on.");
        }
    }
}
