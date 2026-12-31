using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.Tests.Integration
{
    /// <summary>
    /// A made-up console that speaks the game's real race protocol (UDP 26512: link, sync, pads, sleep,
    /// awake), so that the race code can be run behind real AppControllers: linking, "press START",
    /// menus, loading screens, races, and every way of dropping out of them. It is the project's own
    /// model of the game's LAN code (bypass/console.py, method by method) behind Dolphin's adapter
    /// protocol. Two things are shortened: the game asks around for some 20 s before it links, and it
    /// loads for longer. What the model computes in a race is a running hash of everybody's button
    /// presses, so two consoles that raced the same race have the same hash in every frame.
    /// Thread-safe.
    /// </summary>
    internal sealed class RaceConsole : IStandInGame
    {
        internal enum Where
        {
            Off,
            /// <summary>Title screen, network off.</summary>
            Title,
            /// <summary>Online Race chosen: asking for an address.</summary>
            Asking,
            /// <summary>"N systems connected, press START".</summary>
            Linking,
            /// <summary>START was pressed by somebody: menus, loading screens and races.</summary>
            Session,
            /// <summary>The communication error screen. Only leaving it helps.</summary>
            Error
        }

        private const int Link = 1, Sync = 2, Pad = 3, Sleep = 4, Awake = 5, Halt = 6;
        private const double ViUs = 1001000000.0 / 60000.0;
        /// <summary>A console on the link screen counts another one for this many frames after its last packet.</summary>
        private const int LinkFrames = 20;

        private sealed class Node
        {
            public int Valid;
            public int Frame;
            public byte[] Pads = new byte[8];
            public byte[] Check = new byte[4];
        }

        private readonly object gate = new object();
        private readonly ITransport cable;
        private readonly IPEndPoint app;
        private readonly int slot;
        private readonly int delay;
        private readonly byte[] mac;
        private readonly byte me;
        private readonly Random random;
        private byte[] ip;
        private bool linkUp, killed;
        private double freezeUntilUs = -1;

        private Where where = Where.Off;
        private uint xid;
        private double dhcpNextUs, dhcpStartUs, notifyNextUs, linkFromUs;
        private byte[] offered;
        private byte[] oldIp;
        private double goodbyeAtUs = -1;
        private readonly bool[] known = new bool[Proto.MaxPlayers + 1];        // by last address byte
        private readonly int[] ttl = new int[Proto.MaxPlayers + 1];
        private int linkTurn;

        // the console
        private int state;
        private int frame, warm, sampling, sleepreq, stalled, stall, awakeWait, tokenWait;
        private byte[] check = new byte[4];
        private byte[] order = new byte[0];
        private int seat, n;
        private int tokenstate;
        private Node[][] q;
        private int[] cur;
        private Node[] own;
        private int ownCur;
        private byte[][] hist;
        private int histCur;
        private readonly byte[][] kartPads = new byte[8][];
        private double nextVi = -1, appDue = -1;

        // what the game does with it
        private string script = "idle";
        private int menuFrames, raceFrame;
        private double loadUntil;
        private uint raceHash;

        // ---- knobs (set them before Boot) -----------------------------------------------------------
        /// <summary>Frames without everybody's presses until the communication error (the game with this app's patch: 900 = 15 s).</summary>
        public int StallLimit = 900;
        public int MenuFrames = 60;
        public double LoadSeconds = 0.6;
        /// <summary>Frames of a race before the next loading screen; 0 = it never ends.</summary>
        public int RaceFramesEach;
        public int RacesLeft = 1;
        /// <summary>The game tells the others when it leaves online play (SSDP "byebye"). false = it only falls silent.</summary>
        public bool SaysGoodbye = true;

        private readonly List<string> errors = new List<string>();
        private readonly List<List<uint>> races = new List<List<uint>>();
        private readonly List<string> osd = new List<string>();
        private int longestStall;

        public RaceConsole(ITransport cable, IPEndPoint app, int slot, int delay)
        {
            this.cable = cable;
            this.app = app;
            this.slot = slot;
            this.delay = delay == 0 ? 2 : delay;
            mac = SlotAddress.Mac(slot);
            me = (byte)(slot + 1);
            random = new Random(1000 + slot);
            for (int i = 0; i < 8; i++) kartPads[i] = new byte[8];
            cable.Received += OnCable;
            cable.Start();
            RaceClock.Add(this);
        }

        // ---- what a test can see ----------------------------------------------------------------------

        public Where At { get { lock (gate) { return where; } } }
        /// <summary>idle, menu, to-sleep, loading, waking or race.</summary>
        public string Script { get { lock (gate) { return script; } } }
        /// <summary>How many OTHER consoles it says are connected.</summary>
        public int LinkedCount
        {
            get
            {
                lock (gate)
                {
                    int count = 0;
                    for (int i = 1; i < ttl.Length; i++) if (ttl[i] > 0) count++;
                    return count;
                }
            }
        }
        /// <summary>Consoles in the session, this one included.</summary>
        public int Players { get { lock (gate) { return where == Where.Session ? n : 0; } } }
        public int RaceFrames { get { lock (gate) { return races.Count == 0 ? 0 : races[races.Count - 1].Count; } } }
        public int RacesStarted { get { lock (gate) { return races.Count; } } }
        public string FirstError { get { lock (gate) { return errors.Count == 0 ? null : errors[0]; } } }
        public double LongestStallSeconds { get { lock (gate) { return longestStall / 59.94; } } }
        public uint[] RaceLog(int race) { lock (gate) { return race < races.Count ? races[race].ToArray() : new uint[0]; } }
        /// <summary>What the app wrote on this console's screen.</summary>
        public string[] Screen { get { lock (gate) { return osd.ToArray(); } } }

        public bool ScreenSaid(string words)
        {
            lock (gate)
            {
                for (int i = 0; i < osd.Count; i++) if (osd[i].IndexOf(words, StringComparison.Ordinal) >= 0) return true;
                return false;
            }
        }

        public string Describe()
        {
            lock (gate)
            {
                return where + "/" + script + ", race " + races.Count + " frame " + (races.Count == 0 ? 0 : races[races.Count - 1].Count)
                    + (errors.Count > 0 ? ", ERROR " + errors[0] : "");
            }
        }

        // ---- what the player does ----------------------------------------------------------------------

        public void Boot()
        {
            lock (gate)
            {
                if (killed || where != Where.Off) return;
                where = Where.Title;
                ToApp(Encoding.ASCII.GetBytes("connect;dolphin" + FrameKit.MacText(mac) + ";dolphin;" + new string('0', 42)));
            }
        }

        public void PowerOff()
        {
            lock (gate)
            {
                if (where == Where.Off) return;
                ToApp(Encoding.ASCII.GetBytes("disconnect;dolphin" + FrameKit.MacText(mac) + ";" + new string('0', 43)));
                where = Where.Off;
                killed = true;
            }
        }

        public void Kill()
        {
            lock (gate)
            {
                killed = true;
                where = Where.Off;
            }
        }

        /// <summary>It runs on its own thread (RaceClock), not on the app's.</summary>
        public void Tick() { }

        /// <summary>The emulator stands still: nothing is computed, sent or read. Afterwards it goes on where it was.</summary>
        public void Freeze(double seconds)
        {
            lock (gate) { freezeUntilUs = RaceClock.NowUs + seconds * 1e6; }
        }

        public void EnterOnlineRace()
        {
            lock (gate)
            {
                if (killed || where == Where.Off || where == Where.Asking || where == Where.Linking) return;
                Forget();
                where = Where.Asking;
                goodbyeAtUs = -1;
                xid = (uint)random.Next();
                offered = null;
                dhcpStartUs = RaceClock.NowUs;
                dhcpNextUs = dhcpStartUs;
            }
        }

        /// <summary>B on the link screen, "quit LAN" in the menus, or the button after an error: title screen, network off.</summary>
        public void BackOut()
        {
            lock (gate)
            {
                if (killed || where == Where.Off) return;
                oldIp = ip;
                goodbyeAtUs = ip == null ? -1 : RaceClock.NowUs + 7e6;
                if (where != Where.Error) Announce(false);
                Forget();
                where = Where.Title;
            }
        }

        /// <summary>START on the link screen: the session begins with everybody who is connected at this moment.</summary>
        public bool PressStart()
        {
            lock (gate)
            {
                if (where != Where.Linking || state != 9) return false;
                List<byte> o = new List<byte>();
                o.Add(me);
                for (byte i = 1; i < ttl.Length; i++) if (ttl[i] > 0) o.Add(i);
                if (o.Count < 2) return false;
                order = o.ToArray();
                n = order.Length;
                seat = 0;
                state = 0xB;
                where = Where.Session;
                return true;
            }
        }

        private void Forget()
        {
            ip = null;
            state = 0;
            frame = warm = sampling = sleepreq = stalled = stall = awakeWait = tokenWait = tokenstate = 0;
            check = new byte[4];
            order = new byte[] { me };
            seat = 0;
            n = 1;
            Fifo();
            script = "idle";
            appDue = -1;
            Array.Clear(known, 0, known.Length);
            Array.Clear(ttl, 0, ttl.Length);
        }

        // ---- the cable ------------------------------------------------------------------------------------

        private void ToApp(byte[] d)
        {
            if (killed) return;
            cable.Send(d, 0, d.Length, app);
        }

        private void SendFrame(byte[] f)
        {
            if (!linkUp) return;
            byte[] d = new byte[4 + f.Length];
            d[0] = (byte)'e'; d[1] = (byte)';'; d[2] = (byte)'e'; d[3] = (byte)';';
            Buffer.BlockCopy(f, 0, d, 4, f.Length);
            ToApp(d);
        }

        private void Udp(byte to, byte[] payload)
        {
            if (ip == null || to < 1 || to > Proto.MaxPlayers) return;
            SendFrame(FrameKit.UdpFrame(SlotAddress.Mac(to - 1), mac, ip, SlotAddress.Ip(to - 1), Proto.GameDataPort, Proto.GameDataPort, payload));
        }

        private static bool Starts(byte[] d, string s)
        {
            if (d.Length < s.Length) return false;
            for (int i = 0; i < s.Length; i++) if (d[i] != (byte)s[i]) return false;
            return true;
        }

        private void OnCable(byte[] d, IPEndPoint from)
        {
            if (d == null) return;
            lock (gate)
            {
                if (killed) return;
                if (freezeUntilUs >= 0) return;             // a paused emulator does not read its adapter
                if (d.Length >= 4 && d[2] == (byte)'e' && d[3] == (byte)';')
                {
                    OnFrame(Bytes.Slice(d, 4, d.Length - 4));
                    return;
                }
                if (Starts(d, "connected"))
                {
                    linkUp = true;
                    ToApp(Encoding.ASCII.GetBytes("setting;chat;true;"));
                }
                else if (Starts(d, "disconnected")) linkUp = false;
                else if (Starts(d, "keepalive")) ToApp(d);
                else if (Starts(d, "message;") && osd.Count < 500) osd.Add(Encoding.ASCII.GetString(d, 8, d.Length - 8));
            }
        }

        private void OnFrame(byte[] f)
        {
            FrameView v = FrameView.Parse(f);
            if (!v.IsUdp) return;
            if (v.SrcPort == 67 && v.DstPort == 68)
            {
                OnDhcp(f, v);
                return;
            }
            if (ip == null) return;
            int from = f[v.SrcIpOffset + 3];
            bool another = from >= 1 && from <= Proto.MaxPlayers && from != me;
            if (v.DstPort == Proto.GameDiscoveryPort)
            {
                if (where != Where.Linking || !another) return;
                known[from] = Encoding.ASCII.GetString(f, v.UdpDataOffset, v.UdpDataLength).IndexOf("ssdp:byebye", StringComparison.Ordinal) < 0;
                return;
            }
            if (v.DstPort != Proto.GameDataPort || !v.DstIpIs(ip)) return;
            byte[] p = Bytes.Slice(f, v.UdpDataOffset, v.UdpDataLength);
            if (p.Length == 0) return;
            if (p[0] != Link)
            {
                Recv(p);
                return;
            }
            if (where != Where.Linking || !another) return;
            known[from] = true;
            ttl[from] = LinkFrames;
        }

        private void OnDhcp(byte[] f, FrameView v)
        {
            if (where != Where.Asking) return;
            int b = v.UdpDataOffset;
            if (v.UdpDataLength < 244 || Bytes.ReadU32(f, b + 4) != xid) return;
            int type = -1;
            for (int o = b + 240; o + 1 < b + v.UdpDataLength && f[o] != 255; o += f[o] == 0 ? 1 : 2 + f[o + 1])
            {
                if (f[o] != 53) continue;
                type = f[o + 2];
                break;
            }
            if (type == 2)
            {
                offered = Bytes.Slice(f, b + 16, 4);
                SendFrame(FrameKit.DhcpRequest(mac, xid, 3, offered, SlotAddress.GatewayIp(), false));
                dhcpNextUs = RaceClock.NowUs + 2e6;
            }
            else if (type == 5)
            {
                ip = Bytes.Slice(f, b + 16, 4);
                where = Where.Linking;
                state = 9;
                notifyNextUs = RaceClock.NowUs + 100000;
                linkFromUs = RaceClock.NowUs + 400000;
            }
        }

        /// <summary>To everybody on the network: here I am, or: I am leaving.</summary>
        private void Announce(bool here)
        {
            if (ip == null || !here && !SaysGoodbye) return;
            string usn = "uuid:00000000-0000-0000-0000-00000000000" + me + "::upnp:rootdevice";
            byte[] text = FrameKit.Ascii("NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nNT: upnp:rootdevice\r\nNTS: ssdp:"
                + (here ? "alive\r\nCACHE-CONTROL: max-age=1800" : "byebye") + "\r\nUSN: " + usn + "\r\n\r\n");
            SendFrame(FrameKit.UdpFrame(SlotAddress.SsdpMac(), mac, ip, SlotAddress.SsdpIp(), Proto.GameDiscoveryPort, Proto.GameDiscoveryPort, text));
        }

        /// <summary>About 7 s after leaving online play the game asks for the gateway and gives its address back.</summary>
        private void Goodbye()
        {
            goodbyeAtUs = -1;
            byte[] nobody = new byte[6];
            SendFrame(FrameKit.Arp(SlotAddress.BroadcastMac(), mac, 1, mac, oldIp, nobody, SlotAddress.GatewayIp()));
            byte[] ask = FrameKit.DhcpRequest(mac, xid, 7, null, SlotAddress.GatewayIp(), false);
            byte[] body = Bytes.Slice(ask, 42, ask.Length - 42);
            Buffer.BlockCopy(oldIp, 0, body, 12, 4);
            SendFrame(FrameKit.UdpFrame(SlotAddress.GatewayMac(), mac, oldIp, SlotAddress.GatewayIp(), 68, 67, body));
        }

        // ---- time ---------------------------------------------------------------------------------------------

        /// <summary>RaceClock only: about every millisecond.</summary>
        internal void Step(double now)
        {
            lock (gate)
            {
                if (killed || where == Where.Off) return;
                if (freezeUntilUs >= 0)
                {
                    if (now < freezeUntilUs) return;
                    freezeUntilUs = -1;
                    nextVi = now;
                }
                if (goodbyeAtUs >= 0 && now >= goodbyeAtUs) Goodbye();
                if (nextVi < 0) nextVi = now + random.NextDouble() * ViUs;
                if (appDue >= 0 && now >= appDue)
                {
                    appDue = -1;
                    if (state != 0x14) Application(now);
                }
                if (now < nextVi) return;
                if (now - nextVi > 100000) nextVi = now;    // this PC was busy: do not run a burst
                nextVi += ViUs;
                if (appDue >= 0)
                {
                    // Catching up after a hiccup: the game never leaves out a step of its race, however late it is.
                    appDue = -1;
                    if (state != 0x14) Application(now);
                }
                if (where == Where.Asking) AskFrame(now);
                else if (where == Where.Linking) LinkFrame(now);
                else if (where == Where.Session) Vi(now);
            }
        }

        private void AskFrame(double now)
        {
            if (now - dhcpStartUs > 28e6)
            {
                errors.Add("no address");
                where = Where.Error;
                return;
            }
            if (now < dhcpNextUs) return;
            dhcpNextUs = now + 2e6;
            SendFrame(offered == null ? FrameKit.DhcpRequest(mac, xid, 1, null, null, false) : FrameKit.DhcpRequest(mac, xid, 3, offered, SlotAddress.GatewayIp(), false));
        }

        private void LinkFrame(double now)
        {
            if (now >= notifyNextUs)
            {
                notifyNextUs = now + 500000;
                Announce(true);
            }
            for (int i = 1; i < ttl.Length; i++) if (ttl[i] > 0) ttl[i]--;
            if (now < linkFromUs) return;
            for (int k = 0; k < Proto.MaxPlayers; k++)
            {
                linkTurn = linkTurn % Proto.MaxPlayers + 1;
                if (!known[linkTurn]) continue;
                byte[] p = new byte[36];
                p[0] = Link;
                Udp((byte)linkTurn, p);
                break;
            }
        }

        // ---- the console (bypass/console.py, method by method) ---------------------------------------------------

        private void Fifo()
        {
            q = new Node[8][];
            for (int s = 0; s < 8; s++)
            {
                q[s] = new Node[5];
                for (int i = 0; i < 5; i++)
                {
                    q[s][i] = new Node();
                    q[s][i].Frame = i;
                }
            }
            cur = new int[8];
            own = new Node[] { new Node(), new Node(), new Node() };
            ownCur = 0;
            hist = new byte[3][];
            histCur = 0;
        }

        private bool IsHead { get { return n == 1 || seat == 0; } }

        private void Send(byte[] b, int length)
        {
            Udp(order[(seat + 1) % n], length == b.Length ? b : Bytes.Slice(b, 0, length));
        }

        private void Error(int code, string what)
        {
            errors.Add(code + " " + what);
            Announce(false);
            state = 0x14;
            where = Where.Error;
        }

        private void DoSleep() { if (state == 0xD) sleepreq = 1; }

        private void DoAwake()
        {
            if (state != 0xF) return;
            state = 0x10;
            frame = warm = 0;
            awakeWait = 0;
            for (int s = 0; s < n; s++)
            {
                for (int i = 0; i < 5; i++)
                {
                    q[s][i].Valid = 0;
                    q[s][i].Frame = i;
                }
                cur[s] = 0;
            }
            for (int i = 0; i < 3; i++) own[i].Valid = 0;
            hist[0] = null;
            hist[1] = null;
        }

        private void Recv(byte[] p)
        {
            int k = p[0];
            if (k == Sync) RecvSync(p);
            else if (k == Pad) RecvPad(p);
            else if (k == Sleep)
            {
                if (state < 0xD || state >= 0x10) return;
                if (p[1] != 0)
                {
                    byte[] b = Bytes.Slice(p, 0, 4);
                    b[1]--;
                    Send(b, 4);
                }
                state = 0xF;
                sleepreq = 0;
            }
            else if (k == Awake)
            {
                if (state != 0xC && state != 0xD && state != 0x10 && state != 0x11) return;
                if (p[2] != 0)
                {
                    byte[] b = Bytes.Slice(p, 0, 4);
                    b[2]--;
                    Send(b, 4);
                    state = 0x11;
                    tokenWait = 0;
                }
                else state = 0xC;
                frame = 0;
                sampling = 0;
                check = new byte[4];
            }
            else if (k == Halt)
            {
                if (state != 0x12) state = 0x13;
            }
        }

        private void RecvSync(byte[] p)
        {
            if (state != 9 && state != 0xB) return;
            int count = p[1];
            if (count < 2 || count > 8 || p.Length < 8 + 4 * count) return;
            byte[] ips = new byte[count];
            for (int i = 0; i < count; i++) ips[i] = p[8 + 4 * i + 3];
            if (ips[0] == me)
            {
                state = 0xC;
                frame = sampling = 0;
                check = new byte[4];
                return;
            }
            if (state == 0xB && me <= ips[0]) return;
            order = ips;
            n = count;
            seat = Math.Max(0, Array.IndexOf(ips, me));
            where = Where.Session;
            Send(p, p.Length);
            for (int i = 0; i < n; i++) cur[i] = 0;
            state = 0xC;
            frame = sampling = 0;
            check = new byte[4];
        }

        private void RecvPad(byte[] p)
        {
            if (state == 0x11) state = 0xC;
            else if (state != 0xC && state != 0xD) return;
            byte[] b = new byte[0x88];
            Buffer.BlockCopy(p, 0, b, 0, Math.Min(p.Length, 0x88));
            if (b[1] >> 4 < n)
            {
                byte[] h = hist[histCur];
                if (h == null || h[3] != b[3])
                {
                    histCur = (histCur + 1) % 3;
                    hist[histCur] = (byte[])b.Clone();
                }
                tokenstate = Append(b[3], b) ? 1 : 2;
            }
            if (tokenstate == 1 || b[1] >> 4 == n)
            {
                int mask = (1 << n) - 1;
                if (IsHead && (b[2] & mask) == mask) state = 0xE;
                else if ((b[1] & 15) != 0)
                {
                    byte[] o = (byte[])b.Clone();
                    o[1] = (byte)((o[1] & 0xF0) | ((o[1] & 15) - 1));
                    Send(o, 0x88 - (8 - (o[1] >> 4)) * 16);
                    tokenstate = 0;
                }
            }
            if (b[1] >> 4 == n) Distribute(b);
        }

        private bool Append(int f, byte[] b)
        {
            f &= 255;
            int at = -1;
            int i = ownCur;
            for (int k = 0; k < 3; k++)
            {
                if (own[i].Valid == 1 && own[i].Frame == f)
                {
                    at = i;
                    break;
                }
                i = (i + 2) % 3;
            }
            if (at < 0) return false;
            byte[] exact = null, prv = null, nxt = null;
            int j = histCur;
            for (int k = 0; k < 3; k++)
            {
                byte[] h = hist[j];
                if (h != null)
                {
                    if (h[3] == f)
                    {
                        exact = h;
                        break;
                    }
                    if (h[3] == ((f - 1) & 255)) prv = h;
                    if (h[3] == ((f + 1) & 255)) nxt = h;
                }
                j = (j + 2) % 3;
            }
            Node nd = own[at];
            if (exact != null)
            {
                Buffer.BlockCopy(exact, 0, b, 0, 0x88);
                Buffer.BlockCopy(nd.Check, 0, b, 4, 4);         // the patched game reports its own value
            }
            else if (prv != null && nxt != null)
            {
                b[0] = prv[0];
                b[1] = prv[1];
                b[2] = 0;
                b[3] = (byte)f;
                for (int k = 0; k < Math.Min(prv[1] >> 4, 8); k++)
                {
                    if (24 + 16 * k > 0x88) break;
                    Buffer.BlockCopy(nxt, 16 + 16 * k, b, 8 + 16 * k, 8);
                    Buffer.BlockCopy(prv, 8 + 16 * k, b, 16 + 16 * k, 8);
                }
                b[4] = b[5] = b[6] = b[7] = 0;
            }
            else return false;
            int c = b[1] >> 4;
            if (c >= 8) return false;
            Buffer.BlockCopy(nd.Pads, 0, b, 8 + 16 * c, 8);
            Buffer.BlockCopy(own[(at + 2) % 3].Pads, 0, b, 16 + 16 * c, 8);
            if (sleepreq != 0) b[2] |= (byte)(1 << c);
            else b[2] &= (byte)(255 & ~(1 << c));
            b[1] = (byte)((b[1] & 15) | ((c + 1) << 4));
            return true;
        }

        private void Distribute(byte[] b)
        {
            for (int s = 0; s < n; s++)
            {
                int i = cur[s];
                for (int k = 0; k < 5; k++)
                {
                    Node nd = q[s][i];
                    if (nd.Frame == b[3])
                    {
                        nd.Valid = 1;
                        nd.Pads = Bytes.Slice(b, 8 + 16 * s, 8);
                        Node pr = q[s][(i + 4) % 5];
                        if (pr.Frame == ((b[3] - 1) & 255) && pr.Valid != 1)
                        {
                            pr.Valid = 1;
                            pr.Pads = Bytes.Slice(b, 16 + 16 * s, 8);
                        }
                        break;
                    }
                    i = (i + 1) % 5;
                }
            }
            if (sampling == 0) return;
            int at = ownCur;
            for (int k = 0; k < 3; k++)
            {
                Node nd = own[at];
                if (nd.Valid == 1 && nd.Frame == b[3])
                {
                    if (!Bytes.Same(nd.Pads, 0, b, 8 + 16 * seat, 8)) Error(6, "my own pads came back changed at frame " + b[3]);
                    break;
                }
                at = (at + 2) % 3;
            }
        }

        private byte[] HeadToken()
        {
            byte[] b = new byte[0x88];
            b[0] = Pad;
            b[1] = (byte)(((n - 1) * 2) & 15);
            b[3] = (byte)frame;
            Buffer.BlockCopy(check, 0, b, 4, 4);
            byte[] h = hist[histCur];
            if (h == null || h[3] != (byte)frame)
            {
                histCur = (histCur + 1) % 3;
                hist[histCur] = (byte[])b.Clone();
            }
            tokenstate = 2;
            return b;
        }

        private void Answer(byte[] b)
        {
            if (tokenstate != 2) return;
            if (!Append(frame, b)) return;
            int mask = (1 << n) - 1;
            if (IsHead && (b[2] & mask) == mask) state = 0xE;
            else if ((b[1] & 15) != 0)
            {
                b[1] = (byte)((b[1] & 0xF0) | ((b[1] & 15) - 1));
                Send(b, 0x88 - (8 - (b[1] >> 4)) * 16);
            }
            if (b[1] >> 4 == n) Distribute(b);
            tokenstate = 0;
        }

        private void Framework()
        {
            int s = state;
            if (s == 0xB && IsHead)
            {
                byte[] b = new byte[40];
                b[0] = Sync;
                b[1] = (byte)n;
                b[3] = (byte)(17 + slot);
                for (int i = 0; i < n; i++) Buffer.BlockCopy(SlotAddress.Ip(order[i] - 1), 0, b, 8 + 4 * i, 4);
                Send(b, 40);
            }
            else if (s == 0xC || s == 0xD)
            {
                state = 0xD;
                Answer(IsHead ? HeadToken() : new byte[0x88]);
            }
            else if (s == 0xE && IsHead) Send(new byte[] { Sleep, (byte)(n - 1), 0, 0 }, 4);
            else if (s == 0x10)
            {
                if (IsHead) Send(new byte[] { Awake, 0, (byte)(n - 1), 0 }, 4);
                if (++awakeWait > 2 * StallLimit) Error(7, "awake never came back");
            }
            else if (s == 0x11)
            {
                if (++tokenWait > StallLimit) Error(7, "no token after the awake");
            }
        }

        private void Retrace()
        {
            if (state == 0 || state == 0xF || state == 0x13 || state == 0x14 || stalled == 0) return;
            Answer(IsHead ? HeadToken() : new byte[0x88]);
        }

        private bool EverybodyIsHere()
        {
            int want = (frame - (delay - 1)) & 255;
            for (int s = 0; s < n; s++)
            {
                Node nd = q[s][cur[s]];
                if (nd.Frame != want || nd.Valid != 1) return false;
            }
            return true;
        }

        private void Vi(double now)
        {
            Retrace();
            if (state == 0x14) return;
            if (stalled != 0)
            {
                if (state != 0xD) stalled = 0;
                else if (EverybodyIsHere()) stalled = 0;
                else
                {
                    StillStalled();
                    return;
                }
                CalcCheck();
                frame = (frame + 1) & 255;
                stall = 0;
            }
            else if (state == 0xD)
            {
                if (warm < delay - 1) frame = (frame + 1) & 255;
                else
                {
                    stall = 0;
                    CalcCheck();
                    if (EverybodyIsHere()) frame = (frame + 1) & 255;
                    else
                    {
                        stalled = 1;
                        StillStalled();
                        return;
                    }
                }
            }
            RestOfFrame(now);
        }

        private void StillStalled()
        {
            stall++;
            if (stall > longestStall) longestStall = stall;
            if (stall <= StallLimit) return;
            Error(7, "waited more than " + StallLimit + " frames");
            stalled = 0;
        }

        private void RestOfFrame(double now)
        {
            for (int s = 0; s < 8; s++)
            {
                bool here = state == 0xD && s < n && q[s][cur[s]].Valid == 1 && warm >= delay - 1;
                kartPads[s] = here ? q[s][cur[s]].Pads : new byte[8];
            }
            if (state == 0xD)
            {
                if (warm < delay - 1) warm++;
                else
                {
                    int want = (frame - delay) & 255;
                    for (int s = 0; s < n; s++)
                    {
                        Node nd = q[s][cur[s]];
                        if (nd.Valid != 1 || nd.Frame != want)
                        {
                            Error(6, "no data for frame " + want + " of seat " + s);
                            return;
                        }
                        nd.Valid = 2;
                        nd.Frame = (nd.Frame + 5) & 255;
                        cur[s] = (cur[s] + 1) % 5;
                    }
                }
            }
            ownCur = (ownCur + 1) % 3;
            Node mine = own[ownCur];
            mine.Frame = frame;
            mine.Valid = 1;
            mine.Pads = new byte[8];
            if (sampling != 0)
            {
                mine.Pads[0] = (byte)random.Next(256);
                mine.Pads[1] = (byte)random.Next(4);
            }
            else if (frame != 0) sampling = 1;
            mine.Check = check;
            Framework();
            appDue = now + 3000;
        }

        private void CalcCheck()
        {
            check = new byte[4];
            if (script != "race" || raceFrame < 60) return;
            uint v = 0x45000000u | (raceHash & 0x3FFFFF);
            check = new byte[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };
        }

        /// <summary>Menus, then loading, then a race, then loading, then the next race ...</summary>
        private void Application(double now)
        {
            if (script == "idle")
            {
                if (state != 0xD) return;
                script = "menu";
                menuFrames = 0;
            }
            else if (script == "menu")
            {
                if (++menuFrames < MenuFrames) return;
                DoSleep();
                script = "to-sleep";
            }
            else if (script == "to-sleep")
            {
                if (state != 0xF) return;
                script = "loading";
                loadUntil = now + LoadSeconds * 1e6;
            }
            else if (script == "loading")
            {
                if (now < loadUntil) return;
                DoAwake();
                script = "waking";
            }
            else if (script == "waking")
            {
                if (state != 0xD) return;
                script = "race";
                raceFrame = 0;
                raceHash = 0x12345678;
                races.Add(new List<uint>());
            }
            else if (script == "race")
            {
                uint h = raceHash;
                for (int s = 0; s < 8; s++) for (int k = 0; k < 8; k++) h = (h ^ kartPads[s][k]) * 16777619u;
                raceHash = h;
                raceFrame++;
                races[races.Count - 1].Add(h);
                if (RaceFramesEach <= 0 || raceFrame < RaceFramesEach || RacesLeft <= 1) return;
                RacesLeft--;
                DoSleep();
                script = "to-sleep";
            }
        }

        public void Dispose()
        {
            RaceClock.Remove(this);
            lock (gate) { killed = true; }
            cable.Received -= OnCable;
            cable.Dispose();
        }
    }

    /// <summary>One thread that gives every race console its 59.94 frames a second.</summary>
    internal static class RaceClock
    {
        private static readonly List<RaceConsole> consoles = new List<RaceConsole>();
        private static readonly Stopwatch watch = Stopwatch.StartNew();
        private static Thread thread;

        public static double NowUs { get { return watch.ElapsedTicks * 1e6 / Stopwatch.Frequency; } }

        public static void Add(RaceConsole c)
        {
            lock (consoles)
            {
                consoles.Add(c);
                if (thread != null) return;
                thread = new Thread(Loop);
                thread.IsBackground = true;
                thread.Name = "rig-race-clock";
                thread.Priority = ThreadPriority.AboveNormal;
                thread.Start();
            }
        }

        public static void Remove(RaceConsole c)
        {
            lock (consoles) { consoles.Remove(c); }
        }

        private static void Loop()
        {
            // The apps under test ask Windows for its 1 ms timer while they run, and there is no console without one.
            while (true)
            {
                RaceConsole[] all;
                lock (consoles) { all = consoles.ToArray(); }
                for (int i = 0; i < all.Length; i++)
                {
                    try { all[i].Step(NowUs); }
                    catch (Exception e) { RigFaults.Record("race console", e); }
                }
                // RIG_HICCUP=60: now and then this PC does nothing for 60 ms (a program starting, a virus scan).
                Thread.Sleep(Hiccup > 0 && ++turns % 1500 == 0 ? Hiccup : 1);
            }
        }

        private static int turns;
        private static readonly int Hiccup = ReadHiccup();

        private static int ReadHiccup()
        {
            int ms;
            return int.TryParse(Environment.GetEnvironmentVariable("RIG_HICCUP"), out ms) ? ms : 0;
        }
    }
}
