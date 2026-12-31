using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>Real loopback sockets (127.0.0.1 only), the real environment's local parts, and fuzzing of every parser.</summary>
    internal static class RealTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("udp_loopback_three_nodes", UdpSmoke);
            t.Add("udp_transport_basics", UdpTransportBasics);
            t.Add("real_environment_local_parts", RealEnvironmentLocal);
            t.Add("factory_methods", Factory);
            t.Add("fuzz_stun_control_and_crypto_parsers", FuzzSmallParsers);
            t.Add("fuzz_overlay_datagram_parsers", FuzzOverlay);
            t.Add("fuzz_join_answers", FuzzJoinAnswers);
            t.Add("fuzz_authenticated_garbage", FuzzSealedGarbage);
        }

        private static IPEndPoint Ep(string text)
        {
            return EndPointText.FromWire(text);
        }

        private static bool WaitReal(Func<bool> done, int maxMs)
        {
            DateTime limit = DateTime.UtcNow.AddMilliseconds(maxMs);
            while (DateTime.UtcNow < limit)
            {
                if (done()) return true;
                Thread.Sleep(2);
            }
            return done();
        }

        // ------------------------------------------------------------------ real UDP, loopback only

        private sealed class RealNode
        {
            public string Name;
            public OverlayNode Overlay;
            public readonly object Sync = new object();
            public readonly List<KeyValuePair<int, byte[]>> Frames = new List<KeyValuePair<int, byte[]>>();
            public readonly List<KeyValuePair<int, string>> Controls = new List<KeyValuePair<int, string>>();
            public readonly List<string> Lost = new List<string>();
            public readonly List<JoinResult> Joins = new List<JoinResult>();
            public ThreadPriority FramePriority = ThreadPriority.Lowest;
            public string FrameThreadName;

            public int FrameCount { get { lock (Sync) return Frames.Count; } }
            public int ControlCount { get { lock (Sync) return Controls.Count; } }
            public int JoinCount { get { lock (Sync) return Joins.Count; } }
        }

        private static RealNode OpenReal(string name, INetworkEnvironment env, IClock clock, ILog log, int port)
        {
            RealNode n = new RealNode();
            n.Name = name;
            n.Overlay = new OverlayNode(env, clock, log);
            n.Overlay.FrameReceived += delegate(int slot, byte[] f)
            {
                lock (n.Sync)
                {
                    n.Frames.Add(new KeyValuePair<int, byte[]>(slot, f));
                    n.FramePriority = Thread.CurrentThread.Priority;
                    n.FrameThreadName = Thread.CurrentThread.Name;
                }
            };
            n.Overlay.ControlReceived += delegate(int slot, string json) { lock (n.Sync) n.Controls.Add(new KeyValuePair<int, string>(slot, json)); };
            n.Overlay.PeerLost += delegate(int slot, string why) { lock (n.Sync) n.Lost.Add(slot + ":" + why); };
            n.Overlay.JoinCompleted += delegate(JoinResult r) { lock (n.Sync) n.Joins.Add(r); };
            OverlayOptions options = new OverlayOptions();
            options.BindAddress = "127.0.0.1";
            options.PreferredPort = port;
            options.PortCount = 40;
            n.Overlay.Open(options);
            return n;
        }

        private static void UdpSmoke()
        {
            MemoryLog log = new MemoryLog();
            INetworkEnvironment env = OverlayFactory.CreateRealEnvironment(log);
            SystemClock clock = new SystemClock();
            RealNode host = OpenReal("host", env, clock, log, 48200);
            RealNode a = OpenReal("a", env, clock, log, 48200);
            RealNode b = OpenReal("b", env, clock, log, 48200);
            RealNode[] all = { host, a, b };
            bool stop = false;
            Thread ticker = new Thread(delegate()
            {
                while (!Volatile.Read(ref stop))
                {
                    for (int i = 0; i < all.Length; i++) all[i].Overlay.Tick();
                    Thread.Sleep(2);
                }
            });
            ticker.IsBackground = true;
            try
            {
                for (int i = 0; i < all.Length; i++)
                {
                    IPEndPoint local = all[i].Overlay.LocalEndPoint;
                    Check.True(IPAddress.IsLoopback(local.Address), all[i].Name + " is bound to loopback only");
                    Check.True(local.Port >= 48200 && local.Port < 48240, all[i].Name + " got a port in the range asked for");
                }
                Check.True(host.Overlay.LocalEndPoint.Port != a.Overlay.LocalEndPoint.Port && a.Overlay.LocalEndPoint.Port != b.Overlay.LocalEndPoint.Port,
                    "a busy port makes the next overlay take the next one");
                ticker.Start();

                // A tiny room: the host accepts everyone.
                byte[] secret = new byte[32];
                for (int i = 0; i < 32; i++) secret[i] = (byte)(200 - i);
                HostingInfo info = new HostingInfo();
                info.RoomBits = 0x5A5;
                info.RoomSecret = secret;
                host.Overlay.StartHosting(info);
                int nextSlot = 0;
                int nextEpoch = 1;
                int[] epochs = new int[Proto.MaxPlayers];
                epochs[0] = 1;
                host.Overlay.HelloReceived += delegate(HelloRequest request)
                {
                    int slot = Interlocked.Increment(ref nextSlot);
                    int epoch = Interlocked.Increment(ref nextEpoch);
                    epochs[slot] = epoch;
                    host.Overlay.AcceptHello(request, slot, epoch, "{\"code\":\"\"}");
                };
                JoinTarget target = new JoinTarget();
                target.RoomBits = 0x5A5;
                target.EndPoints = new IPEndPoint[] { host.Overlay.LocalEndPoint };
                a.Overlay.BeginJoin(target, "{\"proto\":1,\"name\":\"a\"}");
                Check.True(WaitReal(delegate { return a.JoinCount == 1; }, 5000), "a's join is answered over real UDP");
                b.Overlay.BeginJoin(target, "{\"proto\":1,\"name\":\"b\"}");
                Check.True(WaitReal(delegate { return b.JoinCount == 1; }, 5000), "b's join is answered");
                Check.Equal(JoinOutcome.Joined, a.Joins[0].Outcome, "a joined");
                Check.Equal(JoinOutcome.Joined, b.Joins[0].Outcome, "b joined");
                int slotA = a.Joins[0].Slot;
                int slotB = b.Joins[0].Slot;
                Check.True(slotA != slotB && slotA >= 1 && slotB >= 1, "two different guest slots");

                // The room tells everyone about everyone.
                PeerInfo hostInfo = new PeerInfo();
                hostInfo.Slot = 0;
                hostInfo.Epoch = 1;
                PeerInfo aInfo = new PeerInfo();
                aInfo.Slot = slotA;
                aInfo.Epoch = epochs[slotA];
                aInfo.EndPoints = new IPEndPoint[] { host.Overlay.GetObservedEndPoint(slotA) };
                PeerInfo bInfo = new PeerInfo();
                bInfo.Slot = slotB;
                bInfo.Epoch = epochs[slotB];
                bInfo.EndPoints = new IPEndPoint[] { host.Overlay.GetObservedEndPoint(slotB) };
                Check.True(aInfo.EndPoints[0].Equals(a.Overlay.LocalEndPoint), "the host observed a's real loopback endpoint");
                host.Overlay.SetPeers(new PeerInfo[] { aInfo, bInfo });
                a.Overlay.SetPeers(new PeerInfo[] { hostInfo, bInfo });
                b.Overlay.SetPeers(new PeerInfo[] { hostInfo, aInfo });
                Check.True(WaitReal(delegate
                {
                    LinkStats ab = a.Overlay.GetLinkStats(slotB);
                    LinkStats ba = b.Overlay.GetLinkStats(slotA);
                    LinkStats ha = host.Overlay.GetLinkStats(slotA);
                    LinkStats hb = host.Overlay.GetLinkStats(slotB);
                    return ab != null && ab.Verified && ba != null && ba.Verified && ha.Verified && hb.Verified
                        && a.Overlay.GetLinkStats(0).Verified && b.Overlay.GetLinkStats(0).Verified;
                }, 5000), "all six link ends verified over real sockets");
                Check.True(a.Overlay.GetLinkStats(slotB).Path != LinkPath.ViaHost, "the two guests are connected straight to each other");

                // Frames: every node to both others.
                const int Count = 300;
                for (uint i = 1; i <= Count; i++)
                {
                    host.Overlay.SendFrame(0xFF, TestBytes.Frame(0, 0, i, 100 + (int)(i % 7) * 150), false);
                    a.Overlay.SendFrame(0xFF, TestBytes.Frame(slotA, 0, i, 1300), false);
                    b.Overlay.SendFrame(0xFF, TestBytes.Frame(slotB, 0, i, 64), i % 2 == 0);
                    if (i % 50 == 0) Thread.Sleep(5);
                }
                Check.True(WaitReal(delegate { return host.FrameCount >= 2 * Count && a.FrameCount >= 2 * Count && b.FrameCount >= 2 * Count; }, 5000),
                    "all frames arrive on loopback (host " + host.FrameCount + ", a " + a.FrameCount + ", b " + b.FrameCount + " of " + (2 * Count) + ")");
                Thread.Sleep(50);
                Check.Equal(2 * Count, host.FrameCount, "host: none twice");
                Check.Equal(2 * Count, a.FrameCount, "a: none twice (b sent every second frame in two copies)");
                Check.Equal(2 * Count, b.FrameCount, "b: none twice");
                lock (a.Sync)
                {
                    uint[] next = new uint[Proto.MaxPlayers];
                    for (int i = 0; i < a.Frames.Count; i++)
                    {
                        int from = a.Frames[i].Key;
                        byte[] f = a.Frames[i].Value;
                        Check.Equal((byte)from, f[14], "the frame says who sent it");
                        uint counter = Bytes.ReadU32(f, 16);
                        Check.Equal(++next[from], counter, "loopback keeps the order");
                        Check.Equal(from == 0 ? 100 + (int)(counter % 7) * 150 : 64, f.Length, "frame length");
                    }
                }
                Check.Equal(ThreadPriority.AboveNormal, a.FramePriority, "frames are handled on the receive thread, which runs above normal priority");
                Check.Equal("ddo-overlay-rx", a.FrameThreadName, "the receive thread");

                // Control, both ways, including a large message.
                string big = "{\"t\":\"room\",\"pad\":\"" + new string('r', 9000) + "\"}";
                Check.True(host.Overlay.SendControl(slotA, big), "host -> a");
                Check.True(host.Overlay.SendControl(slotB, "{\"t\":\"go\"}"), "host -> b");
                Check.True(a.Overlay.SendControl(0, "{\"t\":\"armed\"}"), "a -> host");
                Check.True(WaitReal(delegate { return a.ControlCount == 1 && b.ControlCount == 1 && host.ControlCount == 1; }, 5000), "control arrives");
                Check.Equal(big, a.Controls[0].Value, "the 9 KB message arrives whole");
                Check.Equal(slotA, host.Controls[0].Key, "from a");

                // Round trip on loopback is tiny.
                Check.True(WaitReal(delegate { return a.Overlay.GetLinkStats(slotB).RttMs >= 0; }, 3000), "round trip measured");
                Check.True(a.Overlay.GetLinkStats(slotB).RttMs <= 50, "loopback round trip (" + a.Overlay.GetLinkStats(slotB).RttMs + " ms)");

                // Leaving says BYE.
                b.Overlay.LeaveSession();
                Check.True(WaitReal(delegate { lock (host.Sync) lock (a.Sync) return host.Lost.Contains(slotB + ":bye") && a.Lost.Contains(slotB + ":bye"); }, 3000), "BYE over real UDP");

                OverlayCounters hc = host.Overlay.GetCounters();
                Check.Equal(0L, hc.FailedAuthentication + hc.BadMagicOrSize, "nothing malformed on loopback");
                Check.Equal(0L, hc.RelayedForOthers, "nothing relayed");
                Check.False(log.Contains("handler failed"), "no event handler threw");
                string[] lines = log.Snapshot();
                for (int i = 0; i < lines.Length; i++)
                {
                    Check.True(lines[i].IndexOf("127.0.0", StringComparison.Ordinal) < 0 && lines[i].IndexOf("482", StringComparison.Ordinal) < 0,
                        "no address or port in the log: " + lines[i]);
                }
            }
            finally
            {
                Volatile.Write(ref stop, true);
                if (ticker.IsAlive) ticker.Join(2000);
                int port = host.Overlay.LocalEndPoint != null ? host.Overlay.LocalEndPoint.Port : 0;
                for (int i = 0; i < all.Length; i++) all[i].Overlay.Close();
                if (port != 0)
                {
                    // Close really releases the port.
                    using (UdpTransport again = new UdpTransport(IPAddress.Loopback, port, null)) { }
                }
            }
            Check.False(host.Overlay.IsOpen, "closed");
            Check.IsNull(host.Overlay.LocalEndPoint, "no endpoint when closed");
        }

        private static void UdpTransportBasics()
        {
            int port = 48300;
            UdpTransport one = null;
            for (; port < 48340 && one == null; port++)
            {
                try { one = new UdpTransport(IPAddress.Loopback, port, null); }
                catch (System.Net.Sockets.SocketException) { }
            }
            Check.NotNull(one, "a loopback port is free");
            port = one.LocalEndPoint.Port;
            UdpTransport two = null;
            try
            {
                Check.Throws<System.Net.Sockets.SocketException>(delegate { new UdpTransport(IPAddress.Loopback, port, null).Dispose(); }, "a taken port cannot be bound again");
                for (int p = port + 1; p < port + 40 && two == null; p++)
                {
                    try { two = new UdpTransport(IPAddress.Loopback, p, null); }
                    catch (System.Net.Sockets.SocketException) { }
                }
                Check.NotNull(two, "second port");
                List<byte[]> got = new List<byte[]>();
                IPEndPoint gotFrom = null;
                two.Received += delegate(byte[] d, IPEndPoint from) { lock (got) { got.Add(d); gotFrom = from; } };

                // Nothing is received before Start(), but it is not lost either (the socket buffers it).
                byte[] hello = Encoding.ASCII.GetBytes("xxhelloxx");
                one.Send(hello, 2, 5, two.LocalEndPoint);
                Thread.Sleep(30);
                lock (got) Check.Equal(0, got.Count, "nothing before Start()");
                two.Start();
                two.Start();
                Check.True(WaitReal(delegate { lock (got) return got.Count == 1; }, 2000), "received after Start()");
                Check.Equal("hello", Encoding.ASCII.GetString(got[0]), "offset and count are honoured; the array is exactly the datagram");
                Check.True(gotFrom.Equals(one.LocalEndPoint), "source endpoint");

                // A datagram of the largest size we ever send. An empty one is not passed on (nothing of ours is empty).
                byte[] large = new byte[Proto.MaxDatagramBytes];
                for (int i = 0; i < large.Length; i++) large[i] = (byte)i;
                one.Send(large, 0, 0, two.LocalEndPoint);
                one.Send(large, 0, large.Length, two.LocalEndPoint);
                Check.True(WaitReal(delegate { lock (got) return got.Count == 2; }, 2000), "1400 bytes arrive");
                Check.BytesEqual(large, got[1], "1400 bytes intact (and the empty datagram before it was skipped)");

                // Sending to a port nobody listens on must not break the socket (Windows reports that as an error on the next receive).
                one.Start();
                for (int i = 0; i < 20; i++) one.Send(hello, 0, hello.Length, new IPEndPoint(IPAddress.Loopback, 48399));
                Thread.Sleep(50);
                one.Send(hello, 0, hello.Length, two.LocalEndPoint);
                Check.True(WaitReal(delegate { lock (got) return got.Count == 3; }, 2000), "the socket still works after sending to a dead port");
                two.Send(hello, 0, hello.Length, one.LocalEndPoint);
                // Bad arguments are ignored, not thrown.
                one.Send(null, 0, 1, two.LocalEndPoint);
                one.Send(hello, 5, 50, two.LocalEndPoint);
                one.Send(hello, 0, 1, null);
                // A handler that throws does not kill the receive thread.
                bool thrown = false;
                two.Received += delegate(byte[] d, IPEndPoint from) { if (!thrown) { thrown = true; throw new InvalidOperationException("test"); } };
                one.Send(hello, 0, 1, two.LocalEndPoint);
                one.Send(hello, 0, 2, two.LocalEndPoint);
                Check.True(WaitReal(delegate { lock (got) return got.Count == 5; }, 2000), "receiving continues after a handler threw");
                Check.Equal(0L, one.SendDrops, "nothing was dropped at the send buffer");
            }
            finally
            {
                one.Dispose();
                if (two != null) two.Dispose();
            }
            one.Send(new byte[1], 0, 1, new IPEndPoint(IPAddress.Loopback, port));   // after Dispose: ignored
            one.Dispose();
        }

        private static void RealEnvironmentLocal()
        {
            // Only the parts that stay on this PC: adapters and loopback sockets. No name lookups, no router calls.
            MemoryLog log = new MemoryLog();
            RealEnvironment env = new RealEnvironment(log);
            IPAddress[] lan = env.GetLanAddresses();
            for (int i = 0; i < lan.Length; i++)
            {
                byte[] b = lan[i].GetAddressBytes();
                Check.Equal(4, b.Length, "IPv4 only");
                Check.False(IPAddress.IsLoopback(lan[i]), "no loopback address");
                Check.False(b[0] == 169 && b[1] == 254, "no 169.254 address");
            }
            IPAddress[] broadcast = env.GetBroadcastAddresses();
            Check.True(broadcast.Length >= 1, "at least one broadcast address (255.255.255.255 if no adapter is up)");
            Check.NotNull(env.CreateStun(), "a STUN client");
            Check.NotNull(env.PortMapper, "a port mapper object (not called in tests)");

            ITransport first = null;
            ITransport second = null;
            try
            {
                first = env.OpenTransport("127.0.0.1", 48400, 20);
                int port = first.LocalEndPoint.Port;
                Check.True(port >= 48400 && port < 48420, "first free port in the range");
                second = env.OpenTransport("127.0.0.1", port, 2);
                Check.Equal(port + 1, second.LocalEndPoint.Port, "a busy port: the next one is taken");
                Check.Throws<IOException>(delegate { env.OpenTransport("127.0.0.1", port, 2).Dispose(); }, "no free port in the range");
                try
                {
                    env.OpenTransport("127.0.0.1", port, 1).Dispose();
                    Check.Fail("expected an IOException");
                }
                catch (IOException e)
                {
                    Check.True(e.Message.IndexOf("127.", StringComparison.Ordinal) < 0 && e.Message.IndexOf(port.ToString(), StringComparison.Ordinal) < 0,
                        "the error text has no address or port in it");
                }
            }
            finally
            {
                if (first != null) first.Dispose();
                if (second != null) second.Dispose();
            }

            // An overlay on the real environment opens, reports its port and closes; Open on a full range throws IOException.
            OverlayNode node = new OverlayNode(env, new SystemClock(), log);
            OverlayOptions options = new OverlayOptions();
            options.BindAddress = "127.0.0.1";
            options.PreferredPort = 48420;
            options.PortCount = 20;
            node.Open(options);
            Check.True(node.IsOpen, "open");
            int taken = node.LocalEndPoint.Port;
            node.Open(options);
            Check.Equal(taken, node.LocalEndPoint.Port, "Open twice does nothing");
            OverlayNode blocked = new OverlayNode(env, new SystemClock(), log);
            OverlayOptions one = new OverlayOptions();
            one.BindAddress = "127.0.0.1";
            one.PreferredPort = taken;
            one.PortCount = 1;
            Check.Throws<IOException>(delegate { blocked.Open(one); }, "IOException when no port is free");
            Check.False(blocked.IsOpen, "not open");
            node.Tick();
            node.Dispose();
            node.Dispose();
            node.Tick();
            Check.False(node.IsOpen, "closed");
            // and it can be opened again
            node.Open(options);
            Check.True(node.IsOpen, "reopened");
            node.Close();
        }

        private static void Factory()
        {
            FakeClock clock = new FakeClock();
            IImpairedNetwork net = OverlayFactory.CreateImpairedNetwork(clock, 5);
            INetworkEnvironment e1 = OverlayFactory.CreateTestEnvironment(net, IPAddress.Parse("10.0.0.1"), null, null);
            INetworkEnvironment e2 = OverlayFactory.CreateTestEnvironment(net, IPAddress.Parse("10.0.0.2"), null, null);
            using (IOverlay hostOverlay = OverlayFactory.CreateOverlay(e1, clock, null))
            using (IOverlay guestOverlay = OverlayFactory.CreateOverlay(e2, clock, NullLog.Instance))
            {
                hostOverlay.Open(new OverlayOptions());
                guestOverlay.Open(null);
                HostingInfo info = new HostingInfo();
                info.RoomBits = 77;
                info.RoomSecret = new byte[32];
                hostOverlay.StartHosting(info);
                hostOverlay.HelloReceived += delegate(HelloRequest r) { hostOverlay.AcceptHello(r, 1, 2, "{}"); };
                JoinResult result = null;
                guestOverlay.JoinCompleted += delegate(JoinResult r) { result = r; };
                JoinTarget target = new JoinTarget();
                target.RoomBits = 77;
                target.EndPoints = new IPEndPoint[] { hostOverlay.LocalEndPoint };
                guestOverlay.BeginJoin(target, "{}");
                for (int i = 0; i < 50 && result == null; i++)
                {
                    clock.Advance(1);
                    net.Tick();
                    hostOverlay.Tick();
                    guestOverlay.Tick();
                }
                Check.NotNull(result, "joined through objects made by the factory");
                Check.Equal(JoinOutcome.Joined, result.Outcome, "joined");
                // IFrameCarrier, the part the game side uses
                IFrameCarrier carrier = guestOverlay;
                int got = 0;
                hostOverlay.FrameReceived += delegate(int slot, byte[] f) { got++; };
                carrier.SendFrame(1, new byte[60], false);
                clock.Advance(1);
                net.Tick();
                Check.Equal(1, got, "a frame through IFrameCarrier");
            }
            Check.NotNull(OverlayFactory.CreateRealEnvironment(null), "real environment object (nothing is contacted by creating it)");
            Check.Throws<ArgumentNullException>(delegate { OverlayFactory.CreateOverlay(null, clock, null); }, "environment is required");
        }

        // ------------------------------------------------------------------ fuzz

        private static byte[] RandomBytes(Random r, int length)
        {
            byte[] b = new byte[length];
            r.NextBytes(b);
            return b;
        }

        private static byte[] Mutate(Random r, byte[] source)
        {
            byte[] d;
            switch (r.Next(6))
            {
                case 0:     // flip a few bits
                    d = (byte[])source.Clone();
                    for (int i = r.Next(1, 4); i > 0 && d.Length > 0; i--) d[r.Next(d.Length)] ^= (byte)(1 << r.Next(8));
                    return d;
                case 1:     // cut short
                    return Bytes.Slice(source, 0, r.Next(source.Length + 1));
                case 2:     // extend with noise
                    d = new byte[source.Length + r.Next(1, 64)];
                    r.NextBytes(d);
                    Buffer.BlockCopy(source, 0, d, 0, source.Length);
                    return d;
                case 3:     // overwrite one byte with an extreme value
                    d = (byte[])source.Clone();
                    if (d.Length > 0) d[r.Next(d.Length)] = (byte)(r.Next(2) == 0 ? 0xFF : 0x00);
                    return d;
                case 4:     // keep the first bytes, noise after
                    d = RandomBytes(r, source.Length);
                    Buffer.BlockCopy(source, 0, d, 0, Math.Min(source.Length, r.Next(1, 24)));
                    return d;
                default:    // overwrite a 2-byte field (lengths live in those)
                    d = (byte[])source.Clone();
                    if (d.Length >= 2)
                    {
                        int at = r.Next(d.Length - 1);
                        d[at] = (byte)r.Next(256);
                        d[at + 1] = (byte)r.Next(256);
                    }
                    return d;
            }
        }

        private static void FuzzSmallParsers()
        {
            Random r = new Random(2468);
            int type;
            byte[] id;
            IPEndPoint mapped;
            byte[] stunSample = Bytes.FromHex("0101003c2112a442b7e7a701bc34d686fa87dfae8022000b7465737420766563746f7220002000080001a147e112a643"
                + "000800142b91f599fd9e90c38c7489f92af9ba53f06be7d780280004c07d4c96");
            byte[] stunOld = Bytes.FromHex("0101000c2112a442000102030405060708090a0b0001000800011f90c6336407");
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, 1);
            ITransport t = net.CreateEndpoint(Ep("10.0.0.1:1"));
            StunClient client = new StunClient(clock);
            client.Begin(t, new IPEndPoint[] { Ep("10.0.0.2:3478"), Ep("10.0.0.3:3478") });
            int parsed = 0;
            for (int i = 0; i < 60000; i++)
            {
                byte[] d;
                int kind = r.Next(4);
                if (kind == 0) d = RandomBytes(r, r.Next(0, 120));
                else if (kind == 1) d = Mutate(r, stunSample);
                else if (kind == 2) d = Mutate(r, stunOld);
                else
                {
                    // a correct header with random attributes behind it
                    int body = r.Next(0, 16) * 4;
                    d = RandomBytes(r, 20 + body);
                    d[0] = 1; d[1] = 1;
                    Bytes.WriteU16(d, 2, body);
                    d[4] = 0x21; d[5] = 0x12; d[6] = 0xA4; d[7] = 0x42;
                }
                StunMessage.LooksLikeStun(d);
                if (StunMessage.TryParse(d, out type, out id, out mapped))
                {
                    parsed++;
                    Check.Equal(12, id.Length, "transaction id length");
                }
                client.HandleDatagram(d, Ep("10.0.0.2:3478"));
                client.Tick();
            }
            Check.True(parsed > 1000, "the fuzzer did produce parseable messages (" + parsed + ")");
            Check.Equal(0, client.Result.Answers, "no made-up message was taken for an answer (the transaction id is 96 random bits)");

            // control channel
            ControlChannel channel = new ControlChannel();
            ControlChannel peer = new ControlChannel();
            List<string> delivered = new List<string>();
            List<byte[]> wire = new List<byte[]>();
            for (int i = 0; i < 40; i++) channel.Enqueue("{\"n\":" + i + "}");
            channel.CollectDue(0, wire);
            for (int i = 0; i < 60000; i++)
            {
                byte[] d;
                int kind = r.Next(4);
                if (kind == 0) d = RandomBytes(r, r.Next(0, 40));
                else if (kind == 1) d = Mutate(r, wire[r.Next(wire.Count)]);
                else if (kind == 2)
                {
                    d = RandomBytes(r, 5 + r.Next(1, 30));
                    Bytes.WriteU32(d, 0, (uint)r.Next(0, 200));
                    d[4] = (byte)r.Next(4);
                }
                else
                {
                    d = new byte[8];
                    Bytes.WriteU32(d, 0, (uint)r.Next(0, 80));
                    Bytes.WriteU32(d, 4, (uint)r.Next());
                }
                byte[] ack = peer.OnControl(d, delivered);
                if (ack != null) Check.Equal(8, ack.Length, "ack length");
                channel.OnAck(d);
                channel.CollectDue(i, wire);
                if (wire.Count > 200) wire.RemoveRange(0, 100);
                channel.HasGivenUp(i);
            }
            for (int i = 0; i < delivered.Count; i++) Check.NotNull(delivered[i], "delivered text is never null");

            // session cipher and replay window
            using (PairCipher cipher = new PairCipher(OverlayCrypto.DerivePairKeys(new byte[32], 1, 2, 3, 4)))
            {
                byte[] good = cipher.Seal(Wire.TypeFrame, 1, 2, 3, 0, 9, new byte[40], 0, 40);
                for (int i = 0; i < 30000; i++)
                {
                    byte[] d = r.Next(2) == 0 ? RandomBytes(r, r.Next(0, 200)) : Mutate(r, good);
                    bool same = d.Length == good.Length && Bytes.Same(d, 0, good, 0, good.Length);
                    Check.Equal(same, cipher.VerifyTag(d), "only the untouched datagram verifies");
                    if (!same) Check.IsNull(cipher.Open(d), "and only it opens");
                }
            }
            ReplayWindow window = new ReplayWindow();
            for (int i = 0; i < 100000; i++)
            {
                ulong s = ((ulong)(uint)r.Next() << 32 | (uint)r.Next()) >> r.Next(64);
                if (window.IsFresh(s)) window.Mark(s);
                Check.False(window.IsFresh(s), "a marked number is never fresh again");
            }
        }

        private static void FuzzOverlay()
        {
            Sim sim = new Sim(40);
            // The host and the seeker share a home network (private addresses): a home-network query
            // is only answered there (CONTRACTS.md 6.5), and the test wants a real answer to fuzz with.
            SimNode host = sim.AddNode("host", "192.168.7.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            SimNode idle = sim.AddNode("idle", "198.51.100.4");
            SimNode joiner = sim.AddNode("joiner", "198.51.100.5");
            SimNode seeker = sim.AddNode("seeker", "192.168.7.9");      // on the host's home network, for the room search
            MiniRoom room = new MiniRoom(sim, host);
            host.Overlay.SetLanAnnouncement("{\"name\":\"Ann\",\"bits\":2748}");

            // Collect one real datagram of every kind as raw material.
            Dictionary<string, byte[]> samples = new Dictionary<string, byte[]>();
            Action<byte[], IPEndPoint, IPEndPoint> tap = delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                string key;
                if (d.Length >= 2 && d[0] == Wire.SessionMagic) key = "session" + d[1].ToString("x2");
                else if (d.Length >= 4) key = Encoding.ASCII.GetString(d, 0, 4);
                else return;
                if (!samples.ContainsKey(key)) samples[key] = (byte[])d.Clone();
            };
            sim.Net.DatagramDelivered += tap;
            room.Join(a);
            room.Join(b);
            sim.RunUntil(room.AllPairsVerified, 3000);
            JoinTarget wrong = room.Target(host.Overlay.LocalEndPoint);
            wrong.RoomBits = 1;
            idle.Overlay.BeginJoin(wrong, "{}");
            seeker.Overlay.BeginLanSearch();
            a.Overlay.SendFrame(0xFF, TestBytes.Frame(1, 0, 1, 300), false);
            host.Overlay.SendControl(1, "{\"t\":\"room\"}");
            sim.Run(1200);
            sim.Net.DatagramDelivered -= tap;
            string[] expected = { "DDOH", "DDOR", "DDOJ", "DDOQ", "DDOA", "session10", "session11", "session12", "session13", "session14" };
            for (int i = 0; i < expected.Length; i++) Check.True(samples.ContainsKey(expected[i]), "captured a real " + expected[i] + " datagram");
            List<byte[]> pool = new List<byte[]>(samples.Values);
            pool.Add(StunMessage.BuildBindingRequest(new byte[12]));
            pool.Add(StunMessage.BuildBindingSuccess(new byte[12], Ep("1.2.3.4:5"), true));

            // The joiner is in the middle of a join that nobody answers, so its REFUSE/JOINED parsers are live.
            joiner.Overlay.BeginJoin(room.Target(Ep("203.0.113.200:47820")), "{\"proto\":1,\"name\":\"joiner\"}");
            sim.Run(5);

            Check.Equal(1, seeker.LanRooms.Count, "the room was found on the home network");
            seeker.Overlay.BeginLanSearch();        // a search is open while the noise arrives
            SimNode[] targets = { host, a, b, idle, joiner, seeker };
            IPEndPoint[] sources =
            {
                a.Overlay.LocalEndPoint, b.Overlay.LocalEndPoint, host.Overlay.LocalEndPoint,
                Ep("198.51.100.77:1234"), Ep("192.168.1.5:47820"), Ep("203.0.113.200:47820"), Ep("0.0.0.0:0"), Ep("255.255.255.255:65535")
            };
            Random r = new Random(1357);
            int controlsBefore = a.Controls.Count + b.Controls.Count + host.Controls.Count;
            int framesBefore = a.Frames.Count + b.Frames.Count + host.Frames.Count;
            string[] magics = { "DDOH", "DDOR", "DDOJ", "DDOQ", "DDOA" };
            const int Rounds = 120000;
            for (int i = 0; i < Rounds; i++)
            {
                byte[] d;
                int kind = r.Next(10);
                if (kind < 5) d = Mutate(r, pool[r.Next(pool.Count)]);
                else if (kind < 7)
                {
                    d = RandomBytes(r, r.Next(0, 300));
                    if (d.Length > 0) d[0] = Wire.SessionMagic;
                    if (d.Length > 3 && r.Next(2) == 0) { d[1] = (byte)(0x10 + r.Next(7)); d[2] = (byte)r.Next(9); d[3] = (byte)r.Next(9); }
                }
                else if (kind < 9)
                {
                    d = RandomBytes(r, r.Next(4, 200));
                    Encoding.ASCII.GetBytes(magics[r.Next(magics.Length)], 0, 4, d, 0);
                    if (d.Length > 6 && r.Next(3) != 0) Bytes.WriteU16(d, 4, Proto.ProtocolVersion);
                }
                else d = RandomBytes(r, r.Next(0, 1500));
                targets[r.Next(targets.Length)].Overlay.HandleDatagram(d, sources[r.Next(sources.Length)]);
                if (i % 40 == 0) sim.Run(1);
            }
            // null and absurd arguments
            host.Overlay.HandleDatagram(null, sources[0]);
            host.Overlay.HandleDatagram(new byte[10], null);
            host.Overlay.HandleDatagram(new byte[0], sources[0]);
            host.Overlay.HandleDatagram(new byte[70000], sources[0]);
            sim.Run(200);

            // Nothing got in, nobody was thrown out, and the room still works.
            Check.Equal(controlsBefore, a.Controls.Count + b.Controls.Count + host.Controls.Count, "no control message came out of noise");
            Check.Equal(framesBefore, a.Frames.Count + b.Frames.Count + host.Frames.Count, "no frame came out of noise");
            Check.Equal(0, host.Lost.Count + a.Lost.Count + b.Lost.Count, "nobody was declared lost");
            Check.Equal(3, room.MemberCount, "no stranger was let in (a HELLO without the right tag never reaches the room logic)");
            Check.Equal(-1, idle.Overlay.MySlot, "a node outside the room stays outside");
            Check.Equal(-1, joiner.Overlay.MySlot, "the joiner was not tricked into a room");
            Check.True(seeker.LanRooms.Count <= 2, "noise did not turn into rooms on the home network (" + seeker.LanRooms.Count + ")");
            Check.True(sim.RunUntil(room.AllPairsVerified, 12000), "every link is (still or again) verified");
            a.Overlay.SendFrame(0xFF, TestBytes.Frame(1, 0, 2, 500), false);
            b.Overlay.SendFrame(0xFF, TestBytes.Frame(2, 0, 2, 500), false);
            Check.True(host.Overlay.SendControl(1, "{\"t\":\"after\"}"), "control still accepted");
            Check.True(a.Overlay.SendControl(0, "{\"t\":\"after-a\"}"), "guest control still accepted");
            sim.Run(300);
            Check.Equal(framesBefore + 4, a.Frames.Count + b.Frames.Count + host.Frames.Count, "frames still flow");
            Check.Equal("{\"t\":\"after\"}", a.Controls[a.Controls.Count - 1].Value, "control still flows");
            Check.Equal("{\"t\":\"after-a\"}", host.Controls[host.Controls.Count - 1].Value, "both ways");
            long dropped = 0;
            for (int i = 0; i < targets.Length; i++)
            {
                OverlayCounters c = targets[i].Overlay.GetCounters();
                dropped += c.BadMagicOrSize + c.FailedAuthentication + c.UnknownSenderOrEpoch + c.Replayed + c.RelayRefused + c.HellosIgnored
                    + targets[i].Overlay.StrayHandshakes;
            }
            Check.True(dropped > Rounds / 2, "the noise was counted as dropped (" + dropped + ")");
            // A real guest can still join afterwards (the fuzz sources got themselves banned, real addresses did not).
            SimNode late = sim.AddNode("late", "198.51.100.6");
            Check.Equal(3, room.Join(late), "a new guest still gets in");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void FuzzJoinAnswers()
        {
            Random r = new Random(8642);
            int refused = 0;
            int ignored = 0;
            for (int round = 0; round < 300; round++)
            {
                Sim sim = new Sim(50 + round);
                SimNode g = sim.AddNode("g", "198.51.100.2");
                ITransport fakeHost = sim.Net.CreateEndpoint(Ep("203.0.113.1:47820"));
                byte[] hello = null;
                fakeHost.Received += delegate(byte[] d, IPEndPoint from) { if (hello == null && Wire.HasMagic(d, Wire.MagicHello)) hello = d; };
                fakeHost.Start();
                JoinTarget target = new JoinTarget();
                target.RoomBits = 0x321;
                target.EndPoints = new IPEndPoint[] { fakeHost.LocalEndPoint };
                g.Overlay.BeginJoin(target, "{\"proto\":1}");
                sim.Run(3);
                Check.NotNull(hello, "HELLO sent");
                Check.Equal(Proto.ProtocolVersion, Bytes.ReadU16(hello, 4), "HELLO carries the protocol version");
                byte[] tag = OverlayCrypto.Tag(OverlayCrypto.DeriveJoinKeys(0x321).MacKey, hello, 0, hello.Length - 16);
                Check.True(Bytes.Same(tag, 0, hello, hello.Length - 16, 16), "HELLO is tagged with the join key of the room bits");

                // Answers that carry the right nonce (an attacker on the path, or a broken host).
                for (int i = 0; i < 40 && g.Joins.Count == 0; i++)
                {
                    byte[] d;
                    int kind = r.Next(4);
                    if (kind == 0)
                    {
                        // JOINED with the right nonce and a made-up body: the tag cannot be right
                        d = RandomBytes(r, 22 + r.Next(0, 200));
                        Encoding.ASCII.GetBytes("DDOJ", 0, 4, d, 0);
                        Bytes.WriteU16(d, 4, Proto.ProtocolVersion);
                        Buffer.BlockCopy(hello, 6, d, 6, 8);
                    }
                    else
                    {
                        // REFUSE with the right nonce and broken length fields
                        d = RandomBytes(r, 15 + r.Next(0, 60));
                        Encoding.ASCII.GetBytes("DDOR", 0, 4, d, 0);
                        Bytes.WriteU16(d, 4, r.Next(3) == 0 ? r.Next(65536) : Proto.ProtocolVersion);
                        Buffer.BlockCopy(hello, 6, d, 6, 8);
                        if (kind == 2 && d.Length > 20)
                        {
                            // well-formed: code + text exactly fill the datagram
                            int codeLength = r.Next(1, Math.Min(12, d.Length - 17));
                            d[14] = (byte)codeLength;
                            for (int k = 0; k < codeLength; k++) d[15 + k] = (byte)('a' + r.Next(26));
                            Bytes.WriteU16(d, 15 + codeLength, d.Length - 17 - codeLength);
                        }
                    }
                    g.Overlay.HandleDatagram(d, r.Next(4) == 0 ? Ep("198.51.100.200:9") : fakeHost.LocalEndPoint);
                }
                sim.Run(2);
                if (g.Joins.Count > 0)
                {
                    Check.Equal(JoinOutcome.Refused, g.Joins[0].Outcome, "the only thing an answer without the join key can do is refuse");
                    Check.NotNull(g.Joins[0].RefuseCode, "with some code");
                    refused++;
                }
                else ignored++;
                Check.Equal(-1, g.Overlay.MySlot, "never joined by a forged answer");
                Check.Equal(0, g.Overlay.GetAllLinkStats().Length, "no peers");
                sim.CheckNoHandlerFaults();
                sim.CloseAll();
            }
            Check.True(refused > 20, "well-formed refusals were understood (" + refused + ")");
            Check.True(refused + ignored == 300, "all rounds ran");
        }

        private static void FuzzSealedGarbage()
        {
            // A member that has the keys but sends nonsense: nothing may throw, and the others are not affected.
            Sim sim = new Sim(60);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "verified");
            int epochA = a.LastJoin.Epoch;
            int epochB = b.LastJoin.Epoch;
            IPEndPoint aEp = a.Overlay.LocalEndPoint;
            Random r = new Random(9753);
            ulong seq = 1UL << 40;
            long malformedHost = host.Overlay.MalformedPayloads;
            long malformedB = b.Overlay.MalformedPayloads;
            using (PairCipher toHost = new PairCipher(OverlayCrypto.DerivePairKeys(room.Secret, 1, 0, epochA, 1)))
            using (PairCipher toB = new PairCipher(OverlayCrypto.DerivePairKeys(room.Secret, 1, 2, epochA, epochB)))
            {
                byte[] types = { Wire.TypeFrame, Wire.TypePing, Wire.TypePong, Wire.TypeControl, Wire.TypeAck, 0x16, 0x00, 0xFF, 0x7F };
                for (int i = 0; i < 40000; i++)
                {
                    byte type = types[r.Next(types.Length)];
                    int length;
                    int shape = r.Next(5);
                    if (shape == 0) length = 0;
                    else if (shape == 1) length = r.Next(1, 16);
                    else if (shape == 2) length = 12;
                    else if (shape == 3) length = r.Next(16, 1340);
                    else length = 8;
                    byte[] payload = RandomBytes(r, length);
                    if (type == Wire.TypeControl && length >= 5 && r.Next(2) == 0)
                    {
                        Bytes.WriteU32(payload, 0, (uint)r.Next(0, 100));
                        payload[4] = (byte)r.Next(4);
                    }
                    bool forHost = r.Next(2) == 0;
                    seq++;
                    byte[] d = (forHost ? toHost : toB).Seal(type, 1, forHost ? 0 : 2, epochA, r.Next(3) == 0 ? r.Next(65536) : 0, seq, payload, 0, payload.Length);
                    if (d.Length > Proto.MaxDatagramBytes) continue;
                    (forHost ? host : b).Overlay.HandleDatagram(d, aEp);
                    if (i % 50 == 0) sim.Run(1);
                }
            }
            sim.Run(100);
            Check.True(host.Overlay.MalformedPayloads > malformedHost + 1000, "the host counted the malformed payloads (" + (host.Overlay.MalformedPayloads - malformedHost) + ")");
            Check.True(b.Overlay.MalformedPayloads > malformedB + 1000, "b counted them too");
            Check.Equal(0L, host.Overlay.GetCounters().FailedAuthentication + b.Overlay.GetCounters().FailedAuthentication, "they were all authentic");
            for (int i = 0; i < host.Frames.Count; i++) Check.True(host.Frames[i].Value.Length >= Proto.MinGameFrameBytes && host.Frames[i].Value.Length <= Proto.MaxGameFrameBytes, "only frames of legal size are handed on");
            for (int i = 0; i < host.Controls.Count; i++) Check.True(Encoding.UTF8.GetByteCount(host.Controls[i].Value) <= Proto.ControlMaxMessageBytes * 3, "control text stays bounded");
            // The pair that was not abused works as before.
            int framesAtB = b.Frames.Count;
            int controlsAtB = b.Controls.Count;
            host.Overlay.SendFrame(1 << 2, TestBytes.Frame(0, 2, 1, 200), false);
            Check.True(host.Overlay.SendControl(2, "{\"t\":\"still-fine\"}"), "host -> b control");
            Check.True(b.Overlay.SendControl(0, "{\"t\":\"still-fine-b\"}"), "b -> host control");
            sim.Run(300);
            Check.Equal(framesAtB + 1, b.Frames.Count, "host -> b frames work");
            Check.Equal(controlsAtB + 1, b.Controls.Count, "host -> b control works");
            Check.Equal("{\"t\":\"still-fine-b\"}", host.Controls[host.Controls.Count - 1].Value, "b -> host control works");
            Check.False(host.Lost.Contains("2:silent") || host.Lost.Contains("2:control"), "b was not harmed");
            // An authentic BYE ends that member, as it should.
            using (PairCipher toHost = new PairCipher(OverlayCrypto.DerivePairKeys(room.Secret, 1, 0, epochA, 1)))
            {
                byte[] bye = toHost.Seal(Wire.TypeBye, 1, 0, epochA, 0, seq + 10, RandomBytes(r, 33), 0, 33);
                host.Overlay.HandleDatagram(bye, aEp);
            }
            sim.Run(5);
            Check.True(host.Lost.Contains("1:bye"), "a BYE with any payload is still a BYE");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }
    }
}
