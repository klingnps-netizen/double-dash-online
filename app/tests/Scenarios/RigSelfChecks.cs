using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Tests
{
    /// <summary>
    /// An overlay that passes everything through to another one. The rig derives deliberately
    /// broken overlays from it to prove that its scenarios notice.
    /// </summary>
    public class OverlayWrapper : IOverlay
    {
        protected readonly IOverlay Inner;

        public OverlayWrapper(IOverlay inner)
        {
            Inner = inner;
            inner.FrameReceived += OnInnerFrame;
        }

        public event PeerFrameHandler FrameReceived;
        public event Action<ConnectionReport> ConnectionTestCompleted { add { Inner.ConnectionTestCompleted += value; } remove { Inner.ConnectionTestCompleted -= value; } }
        public event Action<LanRoom> LanRoomFound { add { Inner.LanRoomFound += value; } remove { Inner.LanRoomFound -= value; } }
        public event Action<HelloRequest> HelloReceived { add { Inner.HelloReceived += value; } remove { Inner.HelloReceived -= value; } }
        public event Action<JoinResult> JoinCompleted { add { Inner.JoinCompleted += value; } remove { Inner.JoinCompleted -= value; } }
        public event ControlHandler ControlReceived { add { Inner.ControlReceived += value; } remove { Inner.ControlReceived -= value; } }
        public event Action<int, string> PeerLost { add { Inner.PeerLost += value; } remove { Inner.PeerLost -= value; } }
        public event Action<int, LinkPath> PathChanged { add { Inner.PathChanged += value; } remove { Inner.PathChanged -= value; } }

        protected virtual void OnInnerFrame(int fromSlot, byte[] frame)
        {
            Raise(fromSlot, frame);
        }

        protected void Raise(int fromSlot, byte[] frame)
        {
            PeerFrameHandler h = FrameReceived;
            if (h != null) h(fromSlot, frame);
        }

        public virtual void SendFrame(int targetMask, byte[] frame, bool duplicate) { Inner.SendFrame(targetMask, frame, duplicate); }
        public virtual void Open(OverlayOptions options) { Inner.Open(options); }
        public void Close() { Inner.Close(); }
        public bool IsOpen { get { return Inner.IsOpen; } }
        public IPEndPoint LocalEndPoint { get { return Inner.LocalEndPoint; } }
        public void BeginConnectionTest() { Inner.BeginConnectionTest(); }
        public ConnectionReport LastConnectionReport { get { return Inner.LastConnectionReport; } }
        public void ReleasePortMapping() { Inner.ReleasePortMapping(); }
        public void SetLanAnnouncement(string jsonOrNull) { Inner.SetLanAnnouncement(jsonOrNull); }
        public void BeginLanSearch() { Inner.BeginLanSearch(); }
        public void StartHosting(HostingInfo info) { Inner.StartHosting(info); }
        public void AcceptHello(HelloRequest request, int slot, int epoch, string joinedJson) { Inner.AcceptHello(request, slot, epoch, joinedJson); }
        public void RefuseHello(HelloRequest request, string refuseCode, string text) { Inner.RefuseHello(request, refuseCode, text); }
        public void BeginJoin(JoinTarget target, string helloJson) { Inner.BeginJoin(target, helloJson); }
        public void CancelJoin() { Inner.CancelJoin(); }
        public int MySlot { get { return Inner.MySlot; } }
        public void SetPeers(PeerInfo[] peers) { Inner.SetPeers(peers); }
        public void SetMatch(int match) { Inner.SetMatch(match); }
        public int Match { get { return Inner.Match; } }
        public void LeaveSession() { Inner.LeaveSession(); }
        public void SetLobby(bool inLobby) { Inner.SetLobby(inLobby); }
        public bool SendControl(int toSlot, string json) { return Inner.SendControl(toSlot, json); }
        public LinkStats GetLinkStats(int slot) { return Inner.GetLinkStats(slot); }
        public LinkStats[] GetAllLinkStats() { return Inner.GetAllLinkStats(); }
        public IPEndPoint GetObservedEndPoint(int slot) { return Inner.GetObservedEndPoint(slot); }
        public OverlayCounters GetCounters() { return Inner.GetCounters(); }
        public void Tick() { Inner.Tick(); }
        public void Dispose() { Inner.Dispose(); }
    }

    public enum Fault
    {
        None = 0,
        /// <summary>The filter lets frames for addresses outside the room through.</summary>
        LeakyFilter = 1,
        /// <summary>The overlay silently loses one game frame in 400.</summary>
        LosesFrames = 2,
        /// <summary>The overlay hands one game frame in 300 to the switch twice.</summary>
        RepeatsFrames = 3,
        /// <summary>The overlay writes its own address into the log.</summary>
        LogsAddress = 4,
        /// <summary>The filter forgets to clamp the TCP MSS.</summary>
        NoMssClamp = 5
    }

    /// <summary>The reference fakes with one deliberate fault, for the rig's self-test of its own checks.</summary>
    public sealed class FaultyPackages : IPackageFactory
    {
        private sealed class BadFilter : IFrameFilter
        {
            private readonly IFrameFilter inner;
            private readonly Fault fault;

            public BadFilter(IFrameFilter inner, Fault fault)
            {
                this.inner = inner;
                this.fault = fault;
            }

            public FrameDecision Classify(FrameDirection direction, int peerSlot, byte[] frame, SlotTable table, FilterOptions options)
            {
                FrameDecision d = inner.Classify(direction, peerSlot, frame, table, options);
                if (fault == Fault.LeakyFilter && d.Action == FrameAction.Drop && d.Reason == DropReason.WrongDestination && table != null)
                {
                    d.Action = FrameAction.Forward;
                    d.Reason = DropReason.None;
                    d.TargetMask = table.OthersMask;
                    d.Frame = frame;
                }
                if (fault == Fault.NoMssClamp && d.Action == FrameAction.Forward) d.Frame = frame;
                return d;
            }
        }

        private sealed class BadOverlay : OverlayWrapper
        {
            private readonly Fault fault;
            private readonly ILog log;
            private int sent;
            private int received;

            public BadOverlay(IOverlay inner, Fault fault, ILog log) : base(inner)
            {
                this.fault = fault;
                this.log = log;
            }

            public override void Open(OverlayOptions options)
            {
                base.Open(options);
                if (fault == Fault.LogsAddress) log.App("overlay", "Listening on " + Inner.LocalEndPoint + ".");
            }

            public override void SendFrame(int targetMask, byte[] frame, bool duplicate)
            {
                if (fault == Fault.LosesFrames && ++sent % 400 == 0) return;
                base.SendFrame(targetMask, frame, duplicate);
            }

            protected override void OnInnerFrame(int fromSlot, byte[] frame)
            {
                Raise(fromSlot, frame);
                if (fault == Fault.RepeatsFrames && ++received % 300 == 0) Raise(fromSlot, frame);
            }
        }

        private readonly IPackageFactory inner;
        private readonly Fault fault;

        public FaultyPackages(IPackageFactory inner, Fault fault)
        {
            this.inner = inner;
            this.fault = fault;
        }

        public string Name { get { return inner.Name + " with a deliberate fault: " + fault; } }
        public bool IsReference { get { return true; } }
        public IDolphinPort CreateDolphinPort(DolphinPortOptions options, IClock clock, ILog log) { return inner.CreateDolphinPort(options, clock, log); }
        public IFrameFilter CreateFilter() { return new BadFilter(inner.CreateFilter(), fault); }
        public IDhcpAnswerer CreateDhcpAnswerer() { return inner.CreateDhcpAnswerer(); }

        public IFrameSwitch CreateSwitch(IClock clock, ILog log)
        {
            if (fault == Fault.LeakyFilter || fault == Fault.NoMssClamp) return new Reference.RefFrameSwitch(clock, log, CreateFilter(), inner.CreateDhcpAnswerer());
            return inner.CreateSwitch(clock, log);
        }

        public IOverlay CreateOverlay(INetworkEnvironment environment, IClock clock, ILog log) { return new BadOverlay(inner.CreateOverlay(environment, clock, log), fault, log); }
        public IImpairedNetwork CreateImpairedNetwork(IClock clock, int seed) { return inner.CreateImpairedNetwork(clock, seed); }
        public IRoomHost CreateHost(IOverlay overlay, IClock clock, ILog log) { return inner.CreateHost(overlay, clock, log); }
        public IRoomClient CreateClient(IOverlay overlay, IClock clock, ILog log) { return inner.CreateClient(overlay, clock, log); }
    }

    /// <summary>
    /// Tests of the rig itself: its frame builder, its meters, its simulated network, and - the part
    /// that matters most - proof that its scenarios fail when a package is broken on purpose.
    /// </summary>
    public static class RigSelfChecks
    {
        public static void Register(TestRunner t, RigOptions o)
        {
            t.Add("self_frame_builder_and_parser", Frames);
            t.Add("self_stream_meter", Meter);
            t.Add("self_delay_percentiles", Percentiles);
            t.Add("self_simulated_network", delegate { Network(o.Seed); });
            t.Add("self_gate_freeze_and_kill", Gate);
            t.Add("self_memory_cable", Cable);
            t.Add("self_pair_cipher_matches_contract", Cipher);
            t.Add("self_programs_share_no_address", Blocks);
            if (PackageRegistry.Reference != null)
            {
                t.Add("self_detects_leaky_filter", delegate { Detects(o, Fault.LeakyFilter); });
                t.Add("self_detects_lost_frames", delegate { Detects(o, Fault.LosesFrames); });
                t.Add("self_detects_repeated_frames", delegate { Detects(o, Fault.RepeatsFrames); });
                t.Add("self_detects_address_in_log", delegate { Detects(o, Fault.LogsAddress); });
                t.Add("self_detects_missing_mss_clamp", delegate { Detects(o, Fault.NoMssClamp); });
            }
            IImpairedNetwork theirs = PackageRegistry.Current.CreateImpairedNetwork(new FakeClock(), 1);
            if (theirs != null) t.Add("package_impaired_network", delegate { PackageNetwork(o.Seed); });
        }

        private static void Frames()
        {
            byte[] a = SlotAddress.Mac(1), b = SlotAddress.Mac(2), ia = SlotAddress.Ip(1), ib = SlotAddress.Ip(2);
            byte[] udp = FrameKit.UdpFrame(b, a, ia, ib, 26512, 26512, new byte[] { 1, 2, 3, 4, 5 });
            FrameView v = FrameView.Parse(udp);
            Check.True(v.IsIpv4 && v.IsUdp && v.IpHeaderChecksumOk && v.L4ChecksumOk, "UDP frame parses with good checksums");
            Check.Equal(26512, v.DstPort, "UDP destination port");
            Check.Equal(5, v.UdpDataLength, "UDP data length");
            Check.Equal(47, udp.Length, "14 + 20 + 8 + 5 bytes");
            Check.Equal(60, FrameKit.Pad60(udp).Length, "padding to the Ethernet minimum");
            udp[v.UdpDataOffset] ^= 0x40;
            Check.False(FrameView.Parse(udp).L4ChecksumOk, "a damaged UDP payload fails its checksum");
            byte[] syn = FrameKit.TcpFrame(b, a, ia, ib, 50000, 1900, 77, 0, FrameKit.TcpSyn, FrameKit.MssOption(1460), null);
            v = FrameView.Parse(syn);
            Check.True(v.IsTcp && v.L4ChecksumOk && v.TcpMss == 1460 && v.TcpSeq == 77, "TCP SYN parses with its MSS");
            byte[] data = FrameKit.TcpFrame(b, a, ia, ib, 50000, 1900, 78, 5, FrameKit.TcpAck, null, new byte[1200]);
            v = FrameView.Parse(data);
            Check.True(v.L4ChecksumOk && v.TcpDataLength == 1200 && v.TcpMss == -1 && data.Length == 1254, "TCP data segment of 1200 bytes is a 1254-byte frame");
            byte[] arp = FrameKit.Arp(SlotAddress.BroadcastMac(), a, 1, a, ia, new byte[6], ib);
            v = FrameView.Parse(arp);
            Check.True(v.IsArp && v.ArpOperation == 1 && arp.Length >= 42, "ARP request");
            byte[] dhcp = FrameKit.DhcpRequest(a, 99, 1, null, null, false);
            v = FrameView.Parse(dhcp);
            Check.True(v.IsUdp && v.SrcPort == 68 && v.DstPort == 67 && v.L4ChecksumOk && v.UdpDataLength >= 300, "DHCP DISCOVER");
            Check.False(FrameView.Parse(new byte[5]).IsIpv4, "a runt parses as nothing");
            Check.False(FrameView.Parse(null).IsIpv4, "null parses as nothing");
        }

        private static void Meter()
        {
            StreamMeter m = new StreamMeter();
            long[] seq = new long[] { 1, 2, 3, 5, 4, 4, 10 };
            for (int i = 0; i < seq.Length; i++) m.OnArrival(seq[i], 1000 * i, 1000 * i + 2500);
            Check.Equal(6L, m.Unique, "unique");
            Check.Equal(1L, m.Duplicates, "duplicates");
            Check.Equal(1L, m.Reordered, "reordered");
            Check.Equal(10L, m.HighestSequence, "highest");
            Check.Equal(4L, m.MissingBelowHighest, "missing below the highest");
            Check.Equal(2500L, m.Delay.PercentileUs(50), "delay");
            StreamMeter gap = new StreamMeter();
            gap.OnArrival(1, 0, 1000);
            gap.OnArrival(2, 0, 18000);
            gap.OnArrival(3, 0, 1018000);
            Check.Equal(1000000L, gap.LongestGapUs, "longest gap");
            StreamMeter old = new StreamMeter();
            old.OnArrival(10000, 0, 1);
            old.OnArrival(1, 0, 2);
            Check.Equal(1L, old.TooOld, "a sequence far behind the window is counted, not guessed");
        }

        private static void Percentiles()
        {
            DelaySeries d = new DelaySeries();
            for (int i = 100; i >= 1; i--) d.Add(i);
            Check.Equal(50L, d.PercentileUs(50), "p50");
            Check.Equal(95L, d.PercentileUs(95), "p95");
            Check.Equal(99L, d.PercentileUs(99), "p99");
            Check.Equal(100L, d.MaxUs, "max");
            Check.Equal(1L, d.MinUs, "min");
            Check.Equal(100L, d.Count, "count");
            Check.Equal(0L, new DelaySeries().PercentileUs(95), "empty series");
        }

        private static long[] RunNetwork(int seed, LinkImpairment link, int count, out List<long> delays)
        {
            FakeClock clock = new FakeClock();
            RigImpairedNetwork n = new RigImpairedNetwork(clock, seed);
            n.SetDefault(link);
            ITransport a = n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(0), 47820));
            ITransport b = n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(1), 47820));
            List<long> got = new List<long>();
            FakeClock c = clock;
            b.Received += delegate(byte[] d, IPEndPoint from) { got.Add(c.NowMs - (long)Bytes.ReadU64(d, 0)); };
            a.Start();
            b.Start();
            for (int i = 0; i < count; i++)
            {
                byte[] d = new byte[8];
                Bytes.WriteU64(d, 0, (ulong)clock.NowMs);
                a.Send(d, 0, 8, b.LocalEndPoint);
                clock.Advance(1);
                n.Tick();
            }
            for (int i = 0; i < 500; i++)
            {
                clock.Advance(1);
                n.Tick();
            }
            delays = got;
            return new long[] { n.SentCount, n.LostCount, n.DeliveredCount, n.DuplicatedCount, n.PendingCount };
        }

        private static void Network(int seed)
        {
            List<long> delays;
            long[] clean = RunNetwork(seed, new LinkImpairment(), 2000, out delays);
            Check.Equal(2000L, clean[2], "a clean network delivers everything");
            for (int i = 0; i < delays.Count; i++) Check.Equal(1L, delays[i], "a clean network delivers on the next tick");

            LinkImpairment slow = new LinkImpairment();
            slow.DelayMs = 40;
            slow.JitterMs = 10;
            RunNetwork(seed, slow, 5000, out delays);
            long min = long.MaxValue, max = 0;
            for (int i = 0; i < delays.Count; i++) { min = Math.Min(min, delays[i]); max = Math.Max(max, delays[i]); }
            Check.Equal(5000, delays.Count, "delay loses nothing");
            Check.True(min >= 40 && max <= 51 && max >= 49, "40 ms +/- 10 ms gives 40..51 ms, got " + min + ".." + max);

            LinkImpairment lossy = new LinkImpairment();
            lossy.LossPercent = 10;
            long[] one = RunNetwork(seed, lossy, 20000, out delays);
            long[] same = RunNetwork(seed, lossy, 20000, out delays);
            long[] other = RunNetwork(seed + 1, lossy, 20000, out delays);
            Check.True(one[1] > 1800 && one[1] < 2200, "10% loss of 20000 is about 2000, got " + one[1]);
            Check.Equal(one[1], same[1], "the same seed loses the same datagrams");
            Check.NotEqual(one[1], other[1], "another seed loses others");
            Check.Equal(one[0], one[1] + one[2], "sent = lost + delivered");

            LinkImpairment twice = new LinkImpairment();
            twice.DuplicatePercent = 100;
            long[] dup = RunNetwork(seed, twice, 100, out delays);
            Check.Equal(200L, dup[2], "100% duplication delivers every datagram twice");

            FakeClock clock = new FakeClock();
            RigImpairedNetwork n = new RigImpairedNetwork(clock, seed);
            ITransport a = n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(0), 47820));
            ITransport b = n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(1), 47820));
            int got = 0;
            b.Received += delegate { got++; };
            a.Start();
            b.Start();
            a.Send(new byte[4], 0, 4, b.LocalEndPoint);
            Check.Equal(0, got, "nothing is delivered inside Send");
            clock.Advance(1);
            n.Tick();
            Check.Equal(1, got, "delivered on the next tick");
            n.Tick();
            Check.Equal(1, got, "and only once");
            n.SetBlocked(RigAddress.SimInternet(0), RigAddress.SimInternet(1), true);
            a.Send(new byte[4], 0, 4, b.LocalEndPoint);
            clock.Advance(1);
            n.Tick();
            Check.Equal(1, got, "a blocked pair delivers nothing");
            Check.Equal(1L, n.BlockedCount, "and counts it");
            a.Send(new byte[4], 0, 4, new IPEndPoint(new IPAddress(new byte[] { 192, 168, 1, 1 }), 53));
            Check.Equal(1L, n.ForeignCount, "a datagram for an address nobody ever had is counted as foreign");
            Check.Throws<InvalidOperationException>(delegate { n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(0), 47820)); }, "an address can be taken once");
        }

        private static void PackageNetwork(int seed)
        {
            FakeClock clock = new FakeClock();
            IImpairedNetwork n = PackageRegistry.Current.CreateImpairedNetwork(clock, seed);
            ITransport a = n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(0), 47820));
            ITransport b = n.CreateEndpoint(new IPEndPoint(RigAddress.SimInternet(1), 47820));
            int got = 0;
            b.Received += delegate { got++; };
            a.Start();
            b.Start();
            LinkImpairment link = new LinkImpairment();
            link.DelayMs = 30;
            n.SetDefault(link);
            a.Send(new byte[4], 0, 4, b.LocalEndPoint);
            for (int i = 0; i < 29; i++) { clock.Advance(1); n.Tick(); }
            Check.Equal(0, got, "not delivered before the delay has passed");
            for (int i = 0; i < 3; i++) { clock.Advance(1); n.Tick(); }
            Check.Equal(1, got, "delivered once the delay has passed");
            link = new LinkImpairment();
            link.LossPercent = 10;
            n.SetDefault(link);
            for (int i = 0; i < 20000; i++)
            {
                a.Send(new byte[4], 0, 4, b.LocalEndPoint);
                clock.Advance(1);
                n.Tick();
            }
            clock.Advance(5);
            n.Tick();
            Check.True(got > 17700 && got < 18300, "10% loss of 20000 leaves about 18000, got " + (got - 1));
            n.SetDefault(new LinkImpairment());
            n.SetBlocked(RigAddress.SimInternet(0), RigAddress.SimInternet(1), true);
            int before = got;
            a.Send(new byte[4], 0, 4, b.LocalEndPoint);
            clock.Advance(2);
            n.Tick();
            Check.Equal(before, got, "a blocked pair delivers nothing");
        }

        private static void Gate()
        {
            FakeClock clock = new FakeClock();
            RigImpairedNetwork n = new RigImpairedNetwork(clock, 1);
            RigEnvironment envA = new RigEnvironment(n, RigAddress.SimInternet(0), clock);
            RigEnvironment envB = new RigEnvironment(n, RigAddress.SimInternet(1), clock);
            ITransport a = envA.OpenTransport("0.0.0.0", 47820, 10);
            ITransport b = envB.OpenTransport("0.0.0.0", 47820, 10);
            int got = 0;
            b.Received += delegate { got++; };
            a.Start();
            b.Start();
            envB.Gate.Freeze();
            for (int i = 0; i < 600; i++) a.Send(new byte[4], 0, 4, b.LocalEndPoint);
            clock.Advance(1);
            n.Tick();
            Check.Equal(0, got, "a frozen player receives nothing");
            b.Send(new byte[4], 0, 4, a.LocalEndPoint);
            Check.Equal(600L, n.SentCount, "a frozen player sends nothing");
            envB.Gate.Thaw();
            Check.Equal(512, got, "waking hands over what fitted in the socket buffer");
            Check.Equal(88L, envB.Gate.DroppedWhileFrozen, "and the rest was lost");
            envB.Gate.Kill();
            a.Send(new byte[4], 0, 4, b.LocalEndPoint);
            clock.Advance(1);
            n.Tick();
            Check.Equal(512, got, "a dead player receives nothing");
            ITransport second = envA.OpenTransport("0.0.0.0", 47820, 10);
            Check.Equal(47821, second.LocalEndPoint.Port, "a second socket on one address takes the next port");
            Check.Throws<System.IO.IOException>(delegate { envA.OpenTransport("0.0.0.0", 47820, 2); }, "no free port is an IOException");
            FakeStun stun = envA.Stun;
            stun.Begin(a, envA.ResolveStunServers());
            Check.Equal(StunState.Running, stun.Result.State, "the scripted STUN takes a moment");
            clock.Advance(50);
            stun.Tick();
            Check.Equal(StunState.Done, stun.Result.State, "then answers");
            Check.True(stun.Result.Mapped.Length == 2 && stun.Result.Mapped[0].Equals(a.LocalEndPoint), "with the socket's own address by default");
            Check.Equal(600L + 1, n.SentCount, "and sends nothing itself");
        }

        private static void Cable()
        {
            MemoryCable cable = new MemoryCable(new IPEndPoint(IPAddress.Loopback, 34523), new IPEndPoint(IPAddress.Loopback, 50000));
            int atApp = 0, atGame = 0;
            ITransport app = cable.AppSide, game = cable.GameSide;
            app.Received += delegate(byte[] d, IPEndPoint from) { atApp++; if (d[0] < 3) app.Send(new byte[] { (byte)(d[0] + 1) }, 0, 1, from); };
            game.Received += delegate(byte[] d, IPEndPoint from) { atGame++; game.Send(new byte[] { d[0] }, 0, 1, from); };
            app.Start();
            game.Start();
            game.Send(new byte[] { 0 }, 0, 1, app.LocalEndPoint);
            Check.Equal(0, atApp, "nothing moves before Pump");
            int moved = cable.Pump();
            Check.Equal(4, atApp, "the exchange runs until it is quiet");
            Check.Equal(3, atGame, "both ends took part");
            Check.Equal(7, moved, "Pump reports what it moved");
        }

        /// <summary>Two test programs that begin with the same guess still get addresses of their own; a program that has ended gives its block back.</summary>
        private static void Blocks()
        {
            int second;
            using (LoopbackBlock one = new LoopbackBlock(150))
            using (LoopbackBlock two = new LoopbackBlock(150))
            {
                second = two.Octet;
                Check.True(one.Octet != second, "the same guess, but " + one.Octet + " and " + second);
                Check.True(one.Octet != LoopbackBlock.OfThisProgram && second != LoopbackBlock.OfThisProgram, "nor this program's own block");
            }
            using (LoopbackBlock three = new LoopbackBlock(second - LoopbackBlock.First)) Check.Equal(second, three.Octet, "free again");
            string address = RigAddress.Loopback(3, 77).ToString();
            Check.Equal("127." + LoopbackBlock.OfThisProgram + ".77.13", address, "player 4 of world 77");
            Check.True(IPAddress.IsLoopback(IPAddress.Parse(address)), "and it is a loopback address");
        }

        private static void Cipher()
        {
            Random random = new Random(5);
            byte[] secret = new byte[32];
            random.NextBytes(secret);
            KeyPair keys = OverlayCrypto.DerivePairKeys(secret, 1, 2, 7, 9);
            using (Reference.PairCipher cipher = new Reference.PairCipher(keys))
            {
                int[] sizes = new int[] { 0, 1, 15, 16, 17, 60, 255, 1254, 1300 };
                for (int i = 0; i < sizes.Length; i++)
                {
                    byte[] payload = new byte[sizes[i]];
                    random.NextBytes(payload);
                    byte[] header = new byte[Wire.HeaderBytes];
                    Wire.WriteHeader(header, Wire.TypeFrame, 1, 2, 7, 3, (ulong)(1000 + i));
                    byte[] theirs = OverlayCrypto.SealSession(keys, header, payload, 0, payload.Length);
                    byte[] mine = cipher.Seal(header, payload, 0, payload.Length);
                    Check.BytesEqual(theirs, mine, "sealed datagram of " + sizes[i] + " bytes");
                    Check.True(cipher.Check(theirs), "tag accepted");
                    Check.BytesEqual(payload, cipher.Decrypt(theirs), "decrypted payload of " + sizes[i] + " bytes");
                    Check.BytesEqual(payload, OverlayCrypto.OpenSession(keys, mine), "the contract's own opener agrees");
                    if (theirs.Length > 0)
                    {
                        theirs[theirs.Length / 2] ^= 1;
                        Check.False(cipher.Check(theirs), "a damaged datagram is refused");
                    }
                }
            }
        }

        /// <summary>Runs real scenarios against reference fakes with one fault put in, and demands that the right check fails.</summary>
        private static void Detects(RigOptions o, Fault fault)
        {
            IPackageFactory before = PackageRegistry.Current;
            RigOptions quick = new RigOptions();
            quick.Seed = o.Seed;
            quick.Players = 4;
            quick.SoakSeconds = 4;
            quick.NoSockets = true;
            try
            {
                PackageRegistry.Register(new FaultyPackages(PackageRegistry.Reference, fault));
                switch (fault)
                {
                    case Fault.LeakyFilter:
                        {
                            Scn unit = new Scn("probe", quick, true);
                            AttackScenarios.FilterSet(unit);
                            Check.True(unit.HasFailed("from_game_all_dropped") && unit.HasFailed("from_peer_all_dropped"), "the filter attack set must catch a leaky filter; failed checks: " + string.Join(",", unit.FailedChecks));
                            Scn game = new Scn("probe", quick, true);
                            try { AttackScenarios.FromGame(game); } catch (CheckFailedException) { }
                            Check.True(game.HasFailed("every_attack_frame_counted_as_dropped") && game.HasFailed("none_reached_another_console") && game.HasFailed("marked_frames_seen_by_any_console"),
                                "the misbehaving-console scenario must catch a leaky filter; failed checks: " + string.Join(",", game.FailedChecks));
                            Scn peer = new Scn("probe", quick, true);
                            try { AttackScenarios.FromPeer(peer); } catch (CheckFailedException) { }
                            Check.True(peer.HasFailed("none_reached_the_console"), "the tampered-member scenario must catch a leaky filter; failed checks: " + string.Join(",", peer.FailedChecks));
                            break;
                        }
                    case Fault.LosesFrames:
                        {
                            Scn soak = new Scn("probe", quick, true);
                            try { NetworkScenarios.Soak(soak); } catch (CheckFailedException) { }
                            Check.True(soak.HasFailed("every_frame_arrived_once"), "the soak must catch lost frames; failed checks: " + string.Join(",", soak.FailedChecks));
                            Check.False(soak.HasFailed("duplicates_reaching_a_console"), "and must not blame duplicates for it");
                            break;
                        }
                    case Fault.RepeatsFrames:
                        {
                            Scn soak = new Scn("probe", quick, true);
                            try { NetworkScenarios.Soak(soak); } catch (CheckFailedException) { }
                            Check.True(soak.HasFailed("duplicates_reaching_a_console") && soak.HasFailed("switch_to_port_exact") == false && soak.HasFailed("port_to_console_exact") == false,
                                "the soak must catch repeated frames as duplicates; failed checks: " + string.Join(",", soak.FailedChecks));
                            break;
                        }
                    case Fault.LogsAddress:
                        {
                            Scn soak = new Scn("probe", quick, true);
                            try { NetworkScenarios.Soak(soak); } catch (CheckFailedException) { }
                            Check.True(soak.HasFailed("logs_hold_no_address_or_code"), "an address in the log must be caught; failed checks: " + string.Join(",", soak.FailedChecks));
                            Check.Equal(1, soak.Failed, "and nothing else may fail because of it");
                            break;
                        }
                    case Fault.NoMssClamp:
                        {
                            Scn unit = new Scn("probe", quick, true);
                            AttackScenarios.FilterSet(unit);
                            Check.True(unit.HasFailed("tcp_mss_clamped_from_game") && unit.HasFailed("tcp_mss_clamped_from_peer"), "the filter set must catch a missing MSS clamp; failed checks: " + string.Join(",", unit.FailedChecks));
                            Scn soak = new Scn("probe", quick, true);
                            try { NetworkScenarios.Soak(soak); } catch (CheckFailedException) { }
                            // without the clamp the consoles' 1460-byte TCP segments are over the frame limit, so the
                            // description download never finishes and the consoles never link: the race cannot start
                            Check.True(soak.HasFailed("tcp_download_worked_and_mss_clamped") || soak.HasFailed("race_started"), "the soak must catch a missing MSS clamp; failed checks: " + string.Join(",", soak.FailedChecks));
                            break;
                        }
                    default:
                        break;
                }
            }
            finally
            {
                PackageRegistry.Register(before);
                RigFaults.Take();
            }
        }
    }
}
