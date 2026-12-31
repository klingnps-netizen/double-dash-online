using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// The whole package end to end over real loopback UDP: scripted fake Dolphins on one side,
    /// the in-process bus in place of the overlay.
    /// </summary>
    internal static class StackTests
    {
        private const int WaitMs = 3000;

        public static void Register(TestRunner r)
        {
            r.Add("stack.two_players_boot_to_linked", TwoPlayersBootToLinked);
            r.Add("hub.three_games_on_one_port", ThreeGamesOnOnePort);
            r.Add("hub.routing_and_strangers", HubRoutingAndStrangers);
            r.Add("bus.carrier_rules", BusCarrierRules);
        }

        private static bool IsDhcpReply(byte[] f, int type)
        {
            int t;
            byte[] yiaddr;
            uint xid;
            return Frames.ReadDhcpReply(f, out t, out yiaddr, out xid) && t == type;
        }

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        /// <summary>
        /// Two players' stacks as the product builds them: each has its own port (own loopback
        /// address, as the multi-instance lab uses), its own switch, and they are joined by the bus.
        /// The fake games walk the real game's sequence: attach, ask for an address, wait at the
        /// barrier, get the address, ARP, discovery, a TCP connection, then race data.
        /// </summary>
        private static void TwoPlayersBootToLinked()
        {
            FakeClock clock = new FakeClock(7000);
            MemoryLog log = new MemoryLog();
            LocalFrameBus bus = L2Factory.CreateLocalBus();
            IDolphinPort[] ports = new IDolphinPort[2];
            FrameSwitch[] switches = new FrameSwitch[2];
            FakeDolphin[] games = new FakeDolphin[2];
            // Seats 0 (host) and 3: the seat number, not the index, decides the address.
            int[] seat = { 0, 3 };
            int members = SlotTable.MaskOf(0, 3);
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    DolphinPortOptions o = new DolphinPortOptions();
                    o.BindAddress = "127.0.0." + (11 + i);
                    o.Port = 0;
                    ports[i] = L2Factory.CreateDolphinPort(o, clock, log);
                    ports[i].Start();
                    switches[i] = (FrameSwitch)L2Factory.CreateSwitch(clock, log);
                    switches[i].Attach(ports[i], bus.GetCarrier(seat[i]));
                    switches[i].SetOptions(new SwitchOptions());
                    switches[i].SetSlotTable(new SlotTable(seat[i], members));
                    switches[i].Hold();
                    games[i] = new FakeDolphin(ports[i].LocalEndPoint);
                }
                FakeDolphin host = games[0];
                FakeDolphin guest = games[1];

                // Boot.
                host.Connect(SlotAddress.MacText(0));
                guest.Connect(SlotAddress.MacText(3));
                Check.True(host.WaitText("connected;", 1, WaitMs) && guest.WaitText("connected;", 1, WaitMs), "both games attached");
                Check.True(Wait.Until(delegate { return switches[0].Stage == GameStage.Booted && switches[1].Stage == GameStage.Booted; }, WaitMs), "both booted");

                // Both choose Online Race: DISCOVER. The answer is held.
                host.SendFrame(Frames.DhcpDiscover(0, 0x11110000));
                Check.True(Wait.Until(delegate { return switches[0].Stage == GameStage.AskedForAddress; }, WaitMs), "host is waiting");
                Check.Equal(GameStage.Booted, switches[1].Stage, "guest has not asked yet");
                clock.Advance(2000);
                guest.SendFrame(Frames.DhcpDiscover(3, 0x22220000));
                Check.True(Wait.Until(delegate { return switches[1].Stage == GameStage.AskedForAddress; }, WaitMs), "guest is waiting");
                // The game's impatient ARP for the gateway is answered even now; nothing else comes back.
                host.SendFrame(Frames.ArpRequest(0, Frames.GatewayIp));
                byte[] gatewayReply = host.WaitFrame(delegate(byte[] f) { return f.Length == 60 && Frames.U16(f, 12) == 0x0806; }, WaitMs);
                Check.NotNull(gatewayReply, "gateway ARP answered on this PC");
                Check.BytesEqual(Frames.GatewayMac, Bytes.Slice(gatewayReply, 22, 6), "with the gateway's adapter address");
                System.Threading.Thread.Sleep(150);
                Check.Equal(1L, host.FramesReceived, "host got nothing but that while the barrier holds");
                Check.Equal(0L, guest.FramesReceived, "guest got nothing while the barrier holds");
                Check.Equal(2000L, switches[0].WaitingMs, "host has waited 2 s");

                // The room releases everyone at the same moment.
                switches[0].Release();
                switches[1].Release();
                byte[] offer0 = host.WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 2); }, WaitMs);
                byte[] offer1 = guest.WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 2); }, WaitMs);
                Check.NotNull(offer0, "host got its OFFER");
                Check.NotNull(offer1, "guest got its OFFER");
                Check.BytesEqual(Frames.Ip(0), Bytes.Slice(offer0, 42 + 16, 4), "host is offered 10.77.1.1");
                Check.BytesEqual(Frames.Ip(3), Bytes.Slice(offer1, 42 + 16, 4), "guest is offered 10.77.1.4");
                Check.Equal(0x11110000u, Bytes.ReadU32(offer0, 42 + 4), "host's transaction id");
                Check.Equal(0x22220000u, Bytes.ReadU32(offer1, 42 + 4), "guest's transaction id");
                Check.True(Frames.IpChecksumOk(offer0) && Frames.TransportChecksumOk(offer0), "checksums survive the trip");

                host.SendFrame(Frames.DhcpRequest(0, 0x11110001));
                guest.SendFrame(Frames.DhcpRequest(3, 0x22220001));
                Check.NotNull(host.WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 5); }, WaitMs), "host got its ACK");
                Check.NotNull(guest.WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 5); }, WaitMs), "guest got its ACK");
                Check.True(Wait.Until(delegate { return switches[0].Stage == GameStage.Searching && switches[1].Stage == GameStage.Searching; }, WaitMs), "both searching");

                // ARP: the guest asks who has the host's address (broadcast), the host answers (unicast).
                byte[] arpRequest = Frames.ArpRequest(3, Frames.Ip(0));
                guest.SendFrame(arpRequest);
                byte[] seen = host.WaitFrame(delegate(byte[] f) { return SameBytes(f, arpRequest); }, WaitMs);
                Check.NotNull(seen, "the ARP request crossed, byte for byte");
                byte[] arpReply = Frames.ArpReply(0, 3);
                host.SendFrame(arpReply);
                Check.NotNull(guest.WaitFrame(delegate(byte[] f) { return SameBytes(f, arpReply); }, WaitMs), "the ARP reply crossed, byte for byte");

                // Discovery: SSDP multicast both ways.
                byte[] search = Frames.Ssdp(3, 1900, 180);
                guest.SendFrame(search);
                Check.NotNull(host.WaitFrame(delegate(byte[] f) { return SameBytes(f, search); }, WaitMs), "SSDP search crossed");
                byte[] notify = Frames.Ssdp(0, 1900, 260);
                host.SendFrame(notify);
                Check.NotNull(guest.WaitFrame(delegate(byte[] f) { return SameBytes(f, notify); }, WaitMs), "SSDP announcement crossed");
                Check.Equal(GameStage.Searching, switches[0].Stage, "discovery alone is not a link");

                // The TCP connection to port 1900: the SYN's segment size is clamped once, on the way out.
                byte[] syn = Frames.TcpSyn(3, 0, 49152, 1460, false);
                guest.SendFrame(syn);
                byte[] synSeen = host.WaitFrame(delegate(byte[] f) { return f.Length == syn.Length && f[23] == 6; }, WaitMs);
                Check.NotNull(synSeen, "SYN crossed");
                Check.Equal(1200, Frames.U16(synSeen, 56), "segment size clamped to 1200");
                Check.True(Frames.TransportChecksumOk(synSeen), "TCP checksum still valid");
                byte[] tcp = Frames.TcpData(0, 3, 1900, 49152, 700);
                host.SendFrame(tcp);
                Check.NotNull(guest.WaitFrame(delegate(byte[] f) { return SameBytes(f, tcp); }, WaitMs), "TCP data crossed untouched");

                // Race data both ways.
                byte[] data0 = Frames.GameData(0, 3, 96, 1);
                byte[] data1 = Frames.GameData(3, 0, 96, 2);
                host.SendFrame(data0);
                guest.SendFrame(data1);
                Check.NotNull(guest.WaitFrame(delegate(byte[] f) { return SameBytes(f, data0); }, WaitMs), "host's data reached the guest");
                Check.NotNull(host.WaitFrame(delegate(byte[] f) { return SameBytes(f, data1); }, WaitMs), "guest's data reached the host");
                Check.True(Wait.Until(delegate { return switches[0].Stage == GameStage.Linked && switches[1].Stage == GameStage.Linked; }, WaitMs), "both linked");

                // What must never cross: a too-big frame, DHCP, a frame with somebody else's address.
                long carried = bus.FramesCarried;
                host.SendFrame(Frames.GameData(0, 3, 1400, 3));
                host.SendFrame(Frames.GameData(3, 0, 50, 4));
                host.SendFrame(Frames.DhcpDiscover(0, 0x11110002));
                Check.NotNull(host.WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 2); }, WaitMs), "a later DISCOVER is answered at once, locally");
                System.Threading.Thread.Sleep(100);
                Check.Equal(carried, bus.FramesCarried, "none of the three crossed");
                Check.Equal(0L, guest.FramesReceived - 6, "the guest received exactly: OFFER, ACK, ARP reply, SSDP, TCP data, race data");

                // Exact accounting, layer by layer.
                for (int i = 0; i < 2; i++)
                {
                    SwitchTests.CheckAccounting(switches[i], "player " + i);
                    DolphinPortStats ps = ports[i].GetStats();
                    SwitchStats ss = switches[i].GetStats();
                    Check.Equal(ps.FramesFromGame, switches[i].GetCounters().FromGameTotal, "player " + i + ": every frame the port received reached the switch");
                    Check.Equal(ps.FramesToGame, ss.FromPeerDelivered + ss.DhcpAnswers + ss.GatewayArpAnswers, "player " + i + ": every frame given to the game is accounted for");
                    Check.Equal(ps.FramesToGame, games[i].FramesReceived, "player " + i + ": the game received every one of them");
                    Check.Equal(0L, ps.DatagramsFromNonLoopback, "player " + i + ": nothing from outside");
                }
                SwitchStats h = switches[0].GetStats();
                SwitchStats g = switches[1].GetStats();
                Check.Equal(4L, h.FromGameForwarded, "host forwarded: ARP reply, SSDP, TCP data, race data");
                Check.Equal(4L, g.FromGameForwarded, "guest forwarded: ARP request, SSDP, SYN, race data");
                Check.Equal(4L, h.FromPeerDelivered, "host was given 4");
                Check.Equal(4L, g.FromPeerDelivered, "guest was given 4");
                Check.Equal(3L, h.DhcpAnswers, "host: OFFER, ACK, OFFER");
                Check.Equal(2L, g.DhcpAnswers, "guest: OFFER, ACK");
                Check.Equal(1L, h.GatewayArpAnswers, "host: one gateway ARP");
                Check.Equal(2L, h.FromGameDropped, "host: two drops");
                Check.Equal(1L, h.DroppedByReason[(int)DropReason.TooBig], "too big");
                Check.Equal(1L, h.DroppedByReason[(int)DropReason.WrongSourceMac], "wrong source");
                Check.Equal(0L, g.FromGameDropped + g.FromPeerDropped + h.FromPeerDropped, "no other drops");
                Check.Equal(8L, bus.FramesCarried, "8 frames crossed in all");
                Check.Equal(8L, bus.DuplicateSends, "every send was flagged for duplication (broadcasts always, unicast because dup_send is on)");
                Check.Equal(16L, bus.DatagramsSent, "so the real overlay would have sent 16 datagrams");
                Check.False(host.SawDisconnected || guest.SawDisconnected, "no 'disconnected' was ever sent");
                PortTests.AssertNoAddresses(log);
            }
            finally
            {
                for (int i = 0; i < 2; i++)
                {
                    if (games[i] != null) games[i].Dispose();
                    if (switches[i] != null) switches[i].Dispose();
                    if (ports[i] != null) ports[i].Dispose();
                }
            }
        }

        /// <summary>DESIGN 1.5 way (a): three local Dolphins on one loopback port, hub-style.</summary>
        private static void ThreeGamesOnOnePort()
        {
            FakeClock clock = new FakeClock(1000);
            MemoryLog log = new MemoryLog();
            DolphinPortOptions o = new DolphinPortOptions();
            o.BindAddress = "127.0.0.21";
            o.Port = 0;
            using (LocalHub hub = L2Factory.CreateLocalHub(o, 3, new SwitchOptions(), clock, log))
            {
                hub.Start();
                FakeDolphin[] games = new FakeDolphin[3];
                try
                {
                    for (int i = 0; i < 3; i++)
                    {
                        games[i] = new FakeDolphin(hub.LocalEndPoint);
                        games[i].Connect(SlotAddress.MacText(i));
                        Check.True(games[i].WaitText("connected;dolphin" + SlotAddress.MacText(i) + ";", 1, WaitMs), "game " + i + " attached to its seat");
                    }
                    for (int i = 0; i < 3; i++)
                    {
                        int seat = i;
                        Check.True(Wait.Until(delegate { return hub.GetPort(seat).IsClientAttached; }, WaitMs), "seat " + i + " has its game");
                        Check.BytesEqual(Frames.Mac(i), hub.GetPort(i).LearnedMac, "seat " + i + " learned the right address");
                    }
                    Check.Equal(0, hub.ReadyCount, "nobody has asked yet");

                    hub.Tick();
                    string waiting0 = "message;" + Texts.OsdWaiting(0, 3);
                    for (int i = 0; i < 3; i++) Check.True(games[i].WaitText(waiting0, 1, WaitMs), "game " + i + " shows 0/3");

                    // First game asks: held, and everyone is shown 1/3 (not sooner than 1 s after the last text).
                    games[0].SendFrame(Frames.DhcpDiscover(0, 100));
                    Check.True(Wait.Until(delegate { return hub.ReadyCount == 1; }, WaitMs), "one ready");
                    clock.Advance(500);
                    hub.Tick();
                    System.Threading.Thread.Sleep(50);
                    Check.Equal(0, games[1].CountTexts("message;" + Texts.OsdWaiting(1, 3)), "on-screen text is not changed more often than once a second");
                    clock.Advance(500);
                    hub.Tick();
                    for (int i = 0; i < 3; i++) Check.True(games[i].WaitText("message;" + Texts.OsdWaiting(1, 3), 1, WaitMs), "game " + i + " shows 1/3");
                    Check.Equal(0L, games[0].FramesReceived, "its answer is held");
                    Check.False(hub.Released, "not released");

                    games[1].SendFrame(Frames.DhcpDiscover(1, 101));
                    Check.True(Wait.Until(delegate { return hub.ReadyCount == 2; }, WaitMs), "two ready");
                    clock.Advance(3000);
                    hub.Tick();
                    Check.False(hub.Released, "still waiting for the third");
                    Check.Equal(0L, games[0].FramesReceived + games[1].FramesReceived, "still held");

                    // The last one asks: everybody is released in the same tick.
                    games[2].SendFrame(Frames.DhcpDiscover(2, 102));
                    Check.True(Wait.Until(delegate { return hub.ReadyCount == 3; }, WaitMs), "three ready");
                    hub.Tick();
                    Check.True(hub.Released, "released");
                    for (int i = 0; i < 3; i++)
                    {
                        byte[] offer = games[i].WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 2); }, WaitMs);
                        Check.NotNull(offer, "game " + i + " got its OFFER");
                        Check.BytesEqual(Frames.Ip(i), Bytes.Slice(offer, 42 + 16, 4), "game " + i + " got its own address");
                        Check.Equal((uint)(100 + i), Bytes.ReadU32(offer, 42 + 4), "game " + i + " transaction id");
                        games[i].SendFrame(Frames.DhcpRequest(i, (uint)(200 + i)));
                        Check.NotNull(games[i].WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 5); }, WaitMs), "game " + i + " got its ACK");
                    }
                    Check.True(log.Contains("Every game is ready. Start released."), "logged");

                    // A broadcast reaches the other two, not the sender.
                    byte[] arp = Frames.ArpRequest(0, Frames.Ip(2));
                    games[0].SendFrame(arp);
                    Check.NotNull(games[1].WaitFrame(delegate(byte[] f) { return SameBytes(f, arp); }, WaitMs), "game 1 saw the broadcast");
                    Check.NotNull(games[2].WaitFrame(delegate(byte[] f) { return SameBytes(f, arp); }, WaitMs), "game 2 saw the broadcast");
                    // A unicast reaches only its owner.
                    byte[] data = Frames.GameData(1, 2, 64, 5);
                    games[1].SendFrame(data);
                    Check.NotNull(games[2].WaitFrame(delegate(byte[] f) { return SameBytes(f, data); }, WaitMs), "game 2 got the unicast");
                    byte[] back = Frames.GameData(2, 1, 64, 6);
                    games[2].SendFrame(back);
                    Check.NotNull(games[1].WaitFrame(delegate(byte[] f) { return SameBytes(f, back); }, WaitMs), "game 1 got the answer");
                    Check.True(Wait.Until(delegate { return hub.GetSwitch(1).Stage == GameStage.Linked && hub.GetSwitch(2).Stage == GameStage.Linked; }, WaitMs), "1 and 2 linked");
                    System.Threading.Thread.Sleep(100);
                    Check.Equal(2L, games[0].FramesReceived, "game 0 received only its OFFER and ACK");
                    Check.Equal(4L, games[1].FramesReceived, "game 1: OFFER, ACK, broadcast, unicast");
                    Check.Equal(4L, games[2].FramesReceived, "game 2: OFFER, ACK, broadcast, unicast");
                    Check.Equal(4L, hub.Bus.FramesCarried, "4 frames crossed the bus");
                    Check.Equal(0L, hub.UnroutableDatagrams, "everything found its seat");

                    // Back to the lobby and out again.
                    hub.HoldAll();
                    Check.False(hub.Released, "held again");
                    Check.Equal(0, hub.ReadyCount, "nobody ready in the new hold");
                    games[1].SendFrame(Frames.GameData(1, 2, 64, 7));
                    System.Threading.Thread.Sleep(100);
                    Check.Equal(4L, games[2].FramesReceived, "frames are held again");
                    hub.AutoRelease = false;
                    for (int i = 0; i < 3; i++) games[i].SendFrame(Frames.DhcpDiscover(i, (uint)(300 + i)));
                    Check.True(Wait.Until(delegate { return hub.ReadyCount == 3; }, WaitMs), "all ready again");
                    clock.Advance(2000);
                    hub.Tick();
                    Check.False(hub.Released, "no automatic release when it is switched off");
                    hub.ReleaseAll();
                    for (int i = 0; i < 3; i++)
                    {
                        Check.NotNull(games[i].WaitFrame(delegate(byte[] f) { return IsDhcpReply(f, 2); }, WaitMs), "game " + i + " released by hand");
                    }

                    for (int i = 0; i < 3; i++)
                    {
                        SwitchTests.CheckAccounting((FrameSwitch)hub.GetSwitch(i), "seat " + i);
                        Check.False(games[i].SawDisconnected, "no 'disconnected'");
                    }
                    PortTests.AssertNoAddresses(log);
                }
                finally
                {
                    for (int i = 0; i < 3; i++)
                    {
                        if (games[i] != null) games[i].Dispose();
                    }
                }
            }
        }

        private static void HubRoutingAndStrangers()
        {
            FakeClock clock = new FakeClock(1000);
            MemoryLog log = new MemoryLog();
            DolphinPortOptions o = new DolphinPortOptions();
            o.BindAddress = "127.0.0.22";
            o.Port = 0;
            using (DolphinHub hub = L2Factory.CreateDolphinHub(o, clock, log))
            {
                Check.False(hub.IsRunning, "not running before Start");
                hub.Start();
                Check.True(hub.IsRunning, "running");
                Check.Throws<ArgumentOutOfRangeException>(delegate { hub.GetPort(8); }, "seat 8");
                Check.Throws<ArgumentOutOfRangeException>(delegate { hub.GetPort(-1); }, "seat -1");
                Check.True(object.ReferenceEquals(hub.GetPort(5), hub.GetPort(5)), "one port object per seat");

                List<byte[]>[] got = new List<byte[]>[8];
                for (int i = 0; i < 8; i++)
                {
                    List<byte[]> list = new List<byte[]>();
                    got[i] = list;
                    hub.GetPort(i).FrameFromGame += delegate(byte[] f) { lock (list) { list.Add(f); } };
                }

                using (FakeDolphin stranger = new FakeDolphin(hub.LocalEndPoint))
                using (FakeDolphin seat5 = new FakeDolphin(hub.LocalEndPoint))
                using (FakeDolphin seat7 = new FakeDolphin(hub.LocalEndPoint))
                {
                    // A Dolphin left on its factory adapter address belongs to no seat.
                    stranger.Connect("00:09:bf:12:34:56");
                    stranger.SendFrame(Frames.Udp(Frames.BroadcastMac, new byte[] { 0x00, 0x09, 0xBF, 0x12, 0x34, 0x56 }, Frames.ZeroIp, Frames.LimitedBroadcastIp, 68, 67, new byte[300]));
                    stranger.SendText("keepalive;");
                    stranger.SendText("connect;x;");
                    stranger.SendBytes(new byte[0]);
                    Check.True(Wait.Until(delegate { return hub.UnroutableDatagrams == 5; }, WaitMs), "five datagrams with no seat");
                    System.Threading.Thread.Sleep(50);
                    Check.Equal(0L, stranger.DatagramsReceived, "a stranger is not answered");
                    for (int i = 0; i < 8; i++) Check.False(hub.GetPort(i).IsClientAttached, "seat " + i + " is empty");

                    // By the connect line.
                    seat5.Connect(SlotAddress.MacText(5));
                    Check.True(seat5.WaitText("connected;", 1, WaitMs), "seat 5 answered");
                    Check.True(hub.GetPort(5).IsClientAttached, "seat 5 taken");

                    // By the source address of a frame (a game that was already running).
                    byte[] frame = Frames.GameData(7, 5, 40, 1);
                    seat7.SendFrame(frame);
                    Check.True(Wait.Until(delegate { lock (got[7]) { return got[7].Count == 1; } }, WaitMs), "seat 7 picked up from its traffic");
                    Check.True(hub.GetPort(7).IsClientAttached, "seat 7 taken");
                    Check.BytesEqual(frame, got[7][0], "byte for byte");

                    // Once known, a sender stays in its seat whatever it sends - even a frame
                    // carrying another seat's address (the switch then drops it and warns).
                    byte[] lying = Frames.GameData(2, 5, 40, 2);
                    seat7.SendFrame(lying);
                    Check.True(Wait.Until(delegate { lock (got[7]) { return got[7].Count == 2; } }, WaitMs), "still seat 7");
                    Check.False(hub.GetPort(2).IsClientAttached, "seat 2 was not taken over");
                    lock (got[2]) { Check.Equal(0, got[2].Count, "nothing reached seat 2"); }

                    // Delivery goes to the right game.
                    Check.True(hub.GetPort(5).Deliver(Frames.GameData(7, 5, 10, 3)), "deliver to seat 5");
                    Check.True(hub.GetPort(7).Deliver(Frames.GameData(5, 7, 11, 4)), "deliver to seat 7");
                    Check.False(hub.GetPort(0).Deliver(Frames.GameData(5, 0, 12, 5)), "seat 0 has no game");
                    Check.NotNull(seat5.WaitFrame(delegate(byte[] f) { return f.Length == 52; }, WaitMs), "seat 5 got its frame");
                    Check.NotNull(seat7.WaitFrame(delegate(byte[] f) { return f.Length == 53; }, WaitMs), "seat 7 got its frame");
                    Check.Equal(1L, seat5.FramesReceived, "seat 5 got only its own");
                    Check.Equal(1L, seat7.FramesReceived, "seat 7 got only its own");

                    // One seat's silence does not touch the others.
                    seat5.EchoKeepalive = true;
                    seat7.EchoKeepalive = false;
                    for (int s = 0; s < 16; s++)
                    {
                        clock.Advance(1000);
                        seat5.SendFrame(Frames.GameData(5, 7, 20, s));
                        int n = s + 1;
                        Check.True(Wait.Until(delegate { lock (got[5]) { return got[5].Count == n; } }, WaitMs), "seat 5 frame " + s);
                        for (int i = 0; i < 8; i++) hub.GetPort(i).Tick();
                    }
                    Check.True(hub.GetPort(5).IsClientAttached, "seat 5 is alive");
                    Check.False(hub.GetPort(7).IsClientAttached, "seat 7 went silent and was let go");

                    // Stopping one seat switches only that seat off.
                    hub.GetPort(5).Stop();
                    Check.False(hub.GetPort(5).IsRunning, "seat 5 off");
                    Check.True(hub.IsRunning, "the hub is still on");
                    Check.False(seat5.SawDisconnected || seat7.SawDisconnected || stranger.SawDisconnected, "no 'disconnected'");
                }
                hub.Stop();
                Check.False(hub.IsRunning, "stopped");
                Check.False(hub.GetPort(0).IsRunning, "seats are off with the hub");
                PortTests.AssertNoAddresses(log);
            }
        }

        private static void BusCarrierRules()
        {
            LocalFrameBus bus = L2Factory.CreateLocalBus();
            List<string> seen = new List<string>();
            IFrameCarrier[] carriers = new IFrameCarrier[4];
            for (int i = 0; i < 4; i++)
            {
                int me = i;
                carriers[i] = bus.GetCarrier(i);
                carriers[i].FrameReceived += delegate(int from, byte[] f) { seen.Add(from + ">" + me + ":" + f[0]); };
            }
            Check.True(object.ReferenceEquals(carriers[2], bus.GetCarrier(2)), "one carrier per slot");
            Check.Throws<ArgumentOutOfRangeException>(delegate { bus.GetCarrier(8); }, "slot 8");

            byte[] frame = { 42, 1, 2, 3 };
            carriers[0].SendFrame(SlotTable.MaskOf(0, 1, 3, 6), frame, true);
            Check.Equal(2, seen.Count, "two receivers");
            Check.True(seen.Contains("0>1:42") && seen.Contains("0>3:42"), "slots 1 and 3, never the sender");
            Check.Equal(2L, bus.FramesCarried, "one copy each although the send was flagged duplicate");
            Check.Equal(4L, bus.DatagramsSent, "the real overlay would have sent four datagrams");
            Check.Equal(1L, bus.DuplicateSends, "one duplicate send");
            Check.Equal(1L, bus.ToAbsentSlot, "slot 6 has nobody");

            // Each receiver owns its copy.
            byte[] first = null;
            byte[] second = null;
            bus.GetCarrier(1).FrameReceived += delegate(int from, byte[] f) { first = f; f[0] = 99; };
            bus.GetCarrier(3).FrameReceived += delegate(int from, byte[] f) { second = f; };
            carriers[2].SendFrame(SlotTable.MaskOf(1, 3), frame, false);
            Check.False(object.ReferenceEquals(first, second) || object.ReferenceEquals(first, frame), "separate arrays");
            Check.Equal((byte)42, frame[0], "the sender's array is untouched");
            Check.Equal((byte)42, second[0], "another receiver's copy is untouched");
            Check.Equal(6L, bus.DatagramsSent, "two more datagrams");

            // Lost on the way.
            bus.Deliverable = delegate(int from, int to, byte[] f) { return to != 1; };
            seen.Clear();
            carriers[0].SendFrame(SlotTable.MaskOf(1, 2), frame, false);
            Check.Equal(1, seen.Count, "one arrived");
            Check.Equal("0>2:42", seen[0], "slot 2");
            carriers[0].SendFrame(0, frame, false);
            carriers[0].SendFrame(SlotTable.MaskOf(0), frame, false);
            carriers[0].SendFrame(SlotTable.MaskOf(1), null, false);
            Check.Equal(1, seen.Count, "empty mask, own bit only and a null frame carry nothing");
        }
    }
}
