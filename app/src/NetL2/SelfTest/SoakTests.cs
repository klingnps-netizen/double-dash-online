using System;
using System.Diagnostics;
using System.Threading;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// Eight games through eight switches for a minute, with every frame accounted for.
    ///
    /// "eight_games_60s" runs on a fake clock (60.4 s of game time in a few seconds of real time)
    /// with in-memory games, and checks every counter of every switch against a ledger the test
    /// keeps by its own rules. "eight_ports_real_udp" runs the same eight stacks over real loopback
    /// sockets with a ticking thread, for 3 s (60 s with -long), and checks that not one frame is
    /// lost, repeated, reordered or changed between any two layers.
    /// </summary>
    internal static class SoakTests
    {
        /// <summary>Set by Program from the -long argument.</summary>
        public static bool Long;

        private const int N = 8;

        public static void Register(TestRunner r)
        {
            r.Add("soak.eight_games_60s_exact_accounting", EightGamesSixtySeconds);
            r.Add("soak.eight_ports_real_udp", EightPortsRealUdp);
        }

        // =====================================================================================
        //  Simulated minute
        // =====================================================================================

        private enum Kind { Unicast, Broadcast, GatewayArp, Dhcp, Junk }

        private sealed class World
        {
            public readonly FakeClock Clock = new FakeClock(0);
            public readonly MemoryLog Log = new MemoryLog();
            public readonly LocalFrameBus Bus = new LocalFrameBus();
            public readonly FakePort[] Ports = new FakePort[N];
            public readonly FrameSwitch[] Switches = new FrameSwitch[N];
            public readonly int[][] Warnings = new int[N][];

            // The ledger: what the test expects, by the rules of CONTRACTS.md, not by asking the switch.
            public readonly bool[] Member = new bool[N];
            public readonly bool[] Holding = new bool[N];
            public readonly bool[] Pending = new bool[N];
            public readonly long[] Total = new long[N];
            public readonly long[] Forwarded = new long[N];
            public readonly long[] DhcpRequests = new long[N];
            public readonly long[] DhcpAnswers = new long[N];
            public readonly long[] GatewayArp = new long[N];
            public readonly long[][] Dropped = new long[N][];
            public readonly long[][] Attempts = new long[N][];
            public long ExpectedDatagrams;
            public long ExpectedSends;

            // What actually happened on the bus and at the games.
            public readonly long[][] BusAttempts = new long[N][];
            public readonly long[][] Lost = new long[N][];
            public readonly long[][] Received = new long[N][];
            public readonly long[] LocalAnswers = new long[N];
            public readonly long[][] LastSeq = new long[N][];
            public readonly uint[] NextSeq = new uint[N];
            public string FirstError;
            private readonly Random weather = new Random(20261230);

            public World()
            {
                for (int i = 0; i < N; i++)
                {
                    Dropped[i] = new long[16];
                    Attempts[i] = new long[N];
                    BusAttempts[i] = new long[N];
                    Lost[i] = new long[N];
                    Received[i] = new long[N];
                    LastSeq[i] = new long[N];
                    Warnings[i] = new int[8];
                    for (int k = 0; k < N; k++) LastSeq[i][k] = -1;
                }
                Bus.Deliverable = delegate(int from, int to, byte[] frame)
                {
                    BusAttempts[from][to]++;
                    if (weather.Next(100) < 2)
                    {
                        Lost[from][to]++;
                        return false;
                    }
                    return true;
                };
                for (int i = 0; i < N; i++)
                {
                    int me = i;
                    Ports[i] = new FakePort();
                    Ports[i].KeepDelivered = false;
                    Ports[i].OnDeliver = delegate(byte[] f) { GameReceives(me, f); };
                    Switches[i] = (FrameSwitch)L2Factory.CreateSwitch(Clock, Log);
                    Switches[i].Warning += delegate(SwitchWarning w) { Warnings[me][(int)w.Kind]++; };
                    Switches[i].Attach(Ports[i], Bus.GetCarrier(i));
                    Switches[i].SetOptions(new SwitchOptions());
                    Member[i] = true;
                }
                ApplyTables();
                for (int i = 0; i < N; i++) Hold(i);
            }

            private void Error(string what)
            {
                if (FirstError == null) FirstError = what;
            }

            /// <summary>What a game checks about every frame it is given.</summary>
            private void GameReceives(int me, byte[] f)
            {
                if (f == null || f.Length < 14 || f.Length > Proto.MaxGameFrameBytes)
                {
                    Error("game " + me + " was given a frame of a wrong size");
                    return;
                }
                if (SlotAddress.IsGatewayMac(f, 6))
                {
                    LocalAnswers[me]++;
                    return;
                }
                int from = SlotAddress.SlotOfMac(f, 6);
                if (from < 0 || from == me || !Member[from])
                {
                    Error("game " + me + " was given a frame from somebody who is not another member");
                    return;
                }
                bool forMe = SlotAddress.SlotOfMac(f, 0) == me;
                if (!forMe && !SlotAddress.IsBroadcastMac(f, 0) && !SlotAddress.IsSsdpMac(f, 0))
                {
                    Error("game " + me + " was given a frame addressed to somebody else");
                    return;
                }
                Received[from][me]++;
                if (forMe && f.Length == 42 + 64 && f[23] == 17 && Frames.U16(f, 36) == 26512)
                {
                    long seq = Bytes.ReadU32(f, 42);
                    if (seq <= LastSeq[from][me]) Error("game " + me + ": race data from " + from + " repeated or out of order");
                    LastSeq[from][me] = seq;
                    for (int i = 4; i < 64; i++)
                    {
                        if (f[42 + i] != (byte)(seq * 31 + i))
                        {
                            Error("game " + me + ": race data from " + from + " was changed on the way");
                            break;
                        }
                    }
                }
            }

            public int MemberMask()
            {
                int mask = 0;
                for (int i = 0; i < N; i++)
                {
                    if (Member[i]) mask |= 1 << i;
                }
                return mask;
            }

            public void ApplyTables()
            {
                int mask = MemberMask();
                for (int i = 0; i < N; i++)
                {
                    Switches[i].SetSlotTable(Member[i] ? new SlotTable(i, mask) : null);
                }
            }

            public void Hold(int s)
            {
                Switches[s].Hold();
                Holding[s] = true;
            }

            public void Release(int s)
            {
                Switches[s].Release();
                Holding[s] = false;
                if (Member[s] && Pending[s]) DhcpAnswers[s]++;
                Pending[s] = false;
            }

            public void Leave(int s)
            {
                Member[s] = false;
                Pending[s] = false;
                ApplyTables();
            }

            public void Join(int s)
            {
                Member[s] = true;
                ApplyTables();
                Hold(s);
            }

            /// <summary>The game in seat s sends a frame; the ledger is updated by the contract's rules first.</summary>
            public void Send(int s, byte[] frame, Kind kind, int target, DropReason junkReason)
            {
                Total[s]++;
                if (!Member[s])
                {
                    Dropped[s][(int)DropReason.Held]++;
                }
                else if (kind == Kind.Junk)
                {
                    Dropped[s][(int)junkReason]++;
                }
                else if (kind == Kind.GatewayArp)
                {
                    GatewayArp[s]++;
                }
                else if (kind == Kind.Dhcp)
                {
                    DhcpRequests[s]++;
                    if (Holding[s]) Pending[s] = true;
                    else DhcpAnswers[s]++;
                }
                else if (kind == Kind.Unicast)
                {
                    if (!Member[target]) Dropped[s][(int)DropReason.WrongDestination]++;
                    else if (Holding[s]) Dropped[s][(int)DropReason.Held]++;
                    else
                    {
                        Forwarded[s]++;
                        Attempts[s][target]++;
                        ExpectedDatagrams += 2;
                        ExpectedSends++;
                    }
                }
                else
                {
                    if (Holding[s]) Dropped[s][(int)DropReason.Held]++;
                    else
                    {
                        Forwarded[s]++;
                        ExpectedSends++;
                        for (int r = 0; r < N; r++)
                        {
                            if (r == s || !Member[r]) continue;
                            Attempts[s][r]++;
                            ExpectedDatagrams += 2;
                        }
                    }
                }
                Ports[s].GameSends(frame);
            }

            public byte[] RaceData(int s, int r)
            {
                uint seq = NextSeq[s]++;
                byte[] data = new byte[64];
                Bytes.WriteU32(data, 0, seq);
                for (int i = 4; i < 64; i++) data[i] = (byte)(seq * 31 + i);
                return Frames.Udp(Frames.Mac(r), Frames.Mac(s), Frames.Ip(s), Frames.Ip(r), 26512, 26512, data);
            }

            public int LowestOtherMember(int s)
            {
                for (int i = 0; i < N; i++)
                {
                    if (i != s && Member[i]) return i;
                }
                return -1;
            }
        }

        private static void EightGamesSixtySeconds()
        {
            World w = new World();
            const int bootMs = 400;
            const int runMs = 60000;
            Stopwatch real = Stopwatch.StartNew();

            for (int t = 0; t < bootMs + runMs; t++)
            {
                if (t == 0)
                {
                    for (int s = 0; s < N; s++) w.Ports[s].AttachGame();
                }
                if (t == 300)
                {
                    for (int s = 0; s < N; s++) w.Release(s);
                }
                int u = t - bootMs;
                if (u == 20000) w.Leave(7);
                if (u == 30000)
                {
                    // Back to the lobby between two races.
                    for (int s = 0; s < N; s++)
                    {
                        if (w.Member[s]) w.Hold(s);
                    }
                }
                if (u == 31000)
                {
                    for (int s = 0; s < N; s++)
                    {
                        if (w.Member[s]) w.Release(s);
                    }
                }
                if (u == 40000) w.Join(7);
                if (u == 40100) w.Release(7);

                for (int s = 0; s < N; s++)
                {
                    if (t == 10 + s) w.Send(s, Frames.DhcpDiscover(s, (uint)(0x1000 + s)), Kind.Dhcp, -1, DropReason.None);
                    if (t == 310 + s) w.Send(s, Frames.DhcpRequest(s, (uint)(0x2000 + s)), Kind.Dhcp, -1, DropReason.None);
                    if (u < 0) continue;

                    if (u == 30500 + s) w.Send(s, Frames.DhcpDiscover(s, (uint)(0x3000 + s)), Kind.Dhcp, -1, DropReason.None);
                    if (u == 40010 && s == 7) w.Send(s, Frames.DhcpDiscover(s, 0x4007), Kind.Dhcp, -1, DropReason.None);

                    // Race data to every other console, about 59 times a second.
                    if (u % 17 == s)
                    {
                        for (int r = 0; r < N; r++)
                        {
                            if (r != s) w.Send(s, w.RaceData(s, r), Kind.Unicast, r, DropReason.None);
                        }
                    }
                    int inSecond = u % 1000;
                    if (inSecond == 100 + s * 10)
                    {
                        int other = w.LowestOtherMember(s);
                        w.Send(s, Frames.ArpRequest(s, Frames.Ip(other)), Kind.Broadcast, -1, DropReason.None);
                    }
                    if (inSecond == 200 + s * 10) w.Send(s, Frames.Ssdp(s, 1900, 200), Kind.Broadcast, -1, DropReason.None);
                    if (u % 2000 == 300 + s * 10) w.Send(s, Frames.ArpRequest(s, Frames.GatewayIp), Kind.GatewayArp, -1, DropReason.None);
                    if (u % 5000 == 400 + s * 10) w.Send(s, Frames.DhcpRequest(s, (uint)(0x5000 + u)), Kind.Dhcp, -1, DropReason.None);

                    // Everything a console might send that must never leave the PC.
                    int junk = u % 3000 - (500 + s * 10);
                    int next = (s + 1) % N;
                    if (junk == 0) w.Send(s, Frames.GameData(s, next, 1400, u), Kind.Junk, -1, DropReason.TooBig);
                    if (junk == 1) w.Send(s, Frames.Eth(Frames.Mac(next), Frames.Mac(s), 0x86DD, new byte[60]), Kind.Junk, -1, DropReason.EtherType);
                    if (junk == 2) w.Send(s, Frames.Igmp(s), Kind.Junk, -1, DropReason.Igmp);
                    if (junk == 3) w.Send(s, Frames.GameData(next, s, 40, u), Kind.Junk, -1, DropReason.WrongSourceMac);
                    if (junk == 4) w.Send(s, new byte[10], Kind.Junk, -1, DropReason.TooShort);
                    if (junk == 5)
                    {
                        byte[] fragment = Frames.GameData(s, next, 40, u);
                        fragment[20] = 0x20;
                        w.Send(s, fragment, Kind.Junk, -1, DropReason.IpFragment);
                    }
                    if (junk == 6) w.Send(s, Frames.Icmp(s, next), Kind.Junk, -1, DropReason.Protocol);
                }

                w.Clock.Advance(1);
                for (int s = 0; s < N; s++) w.Switches[s].Tick();
            }

            Check.IsNull(w.FirstError, "what the games saw");

            long totalFromGames = 0;
            long totalCarried = 0;
            long totalLost = 0;
            long totalDropped = 0;
            for (int s = 0; s < N; s++)
            {
                string who = "seat " + s;
                SwitchStats st = w.Switches[s].GetStats();
                SwitchCounters c = w.Switches[s].GetCounters();
                SwitchTests.CheckAccounting(w.Switches[s], who);

                Check.Equal(w.Total[s], c.FromGameTotal, who + ": frames from the game");
                Check.Equal(w.Forwarded[s], st.FromGameForwarded, who + ": forwarded");
                Check.Equal(w.DhcpRequests[s], c.DhcpRequests, who + ": address requests");
                Check.Equal(w.DhcpAnswers[s], st.DhcpAnswers, who + ": address answers");
                Check.Equal(w.GatewayArp[s], st.GatewayArpAnswers, who + ": gateway ARP answers");
                long dropped = 0;
                for (int reason = 0; reason < 16; reason++)
                {
                    Check.Equal(w.Dropped[s][reason], st.DroppedByReason[reason], who + ": drops for reason " + (DropReason)reason);
                    dropped += w.Dropped[s][reason];
                }
                Check.Equal(dropped, st.FromGameDropped, who + ": dropped from the game");
                Check.Equal(0L, st.FromPeerDropped, who + ": nothing from a peer was dropped");
                Check.Equal(w.Dropped[s][(int)DropReason.TooBig], st.TooBig, who + ": too big");
                Check.Equal(1442, st.LargestFrameFromGame, who + ": largest frame seen");

                long expectedFromPeers = 0;
                for (int from = 0; from < N; from++)
                {
                    Check.Equal(w.Attempts[from][s], w.BusAttempts[from][s], "bus: sends from seat " + from + " to seat " + s);
                    long arrived = w.Attempts[from][s] - w.Lost[from][s];
                    Check.Equal(arrived, w.Received[from][s], who + ": frames received from seat " + from);
                    expectedFromPeers += arrived;
                    totalLost += w.Lost[from][s];
                }
                Check.Equal(expectedFromPeers, c.FromPeerTotal, who + ": frames from peers");
                Check.Equal(expectedFromPeers, st.FromPeerDelivered, who + ": delivered to the game");
                Check.Equal(w.DhcpAnswers[s] + w.GatewayArp[s], w.LocalAnswers[s], who + ": local answers the game received");
                Check.Equal(expectedFromPeers + w.DhcpAnswers[s] + w.GatewayArp[s], w.Ports[s].DeliveredCount, who + ": everything given to the game");

                Check.Equal(GameStage.Racing, w.Switches[s].Stage, who + ": racing at the end");
                Check.True(st.GameDataPerSecond >= Proto.RacingRatePerSecond, who + ": race data rate (was " + st.GameDataPerSecond + ")");
                int sessions = s == 7 ? 2 : 1;
                Check.Equal(sessions, w.Warnings[s][(int)SwitchWarningKind.FrameTooBig], who + ": 'too big' warned once per room");
                Check.Equal(sessions, w.Warnings[s][(int)SwitchWarningKind.WrongGameAddress], who + ": 'wrong address' warned once per room");
                Check.Equal(0, w.Warnings[s][(int)SwitchWarningKind.BarrierExpired], who + ": the barrier never ran out");
                Check.Equal(0, w.Warnings[s][(int)SwitchWarningKind.GameSelfAssigned], who + ": no self-assigned address");
                Check.Equal(0L, c.HandlerFaults, who + ": no handler faults");
                for (int other = 0; other < N; other++)
                {
                    Check.True(st.LastFrameFromSlotMs[other] >= w.Clock.NowMs - 200, who + ": heard seat " + other + " in the last 200 ms");
                }

                totalFromGames += w.Total[s];
                totalCarried += expectedFromPeers;
                totalDropped += dropped;
            }

            Check.Equal(totalCarried, w.Bus.FramesCarried, "bus: frames carried");
            Check.Equal(w.ExpectedDatagrams, w.Bus.DatagramsSent, "bus: datagrams the overlay would have sent");
            Check.Equal(w.ExpectedSends, w.Bus.DuplicateSends, "bus: every send asked for a duplicate (dup_send on)");
            Check.Equal(0L, w.Bus.ToAbsentSlot, "bus: nothing was sent to an empty seat");
            Check.True(totalLost > 1000, "the weather really lost frames (" + totalLost + ")");
            Check.Equal(0L, FrameFilter.CaughtExceptions, "the filter's safety net was never needed");
            Check.Equal(0L, DhcpAnswerer.CaughtExceptions, "the DHCP answerer's safety net was never needed");

            Console.WriteLine("  soak (fake clock): 8 games, " + (bootMs + runMs) + " ms of game time in " + real.ElapsedMilliseconds
                + " ms; " + totalFromGames + " frames from the games, " + totalCarried + " delivered to other games, "
                + totalLost + " lost on the way (2% weather), " + totalDropped + " dropped by rule; every counter exact.");
        }

        // =====================================================================================
        //  Real loopback sockets
        // =====================================================================================

        private sealed class Seat
        {
            public IDolphinPort Port;
            public FrameSwitch Switch;
            public FakeDolphin Game;
            public long[] ReceivedFrom = new long[N];
            public long[] LastSeq = new long[N];
            public long Local;
            public long BroadcastsSeen;
            public string Error;
        }

        private static void EightPortsRealUdp()
        {
            int seconds = Long ? 60 : 3;
            SystemClock clock = new SystemClock();
            MemoryLog log = new MemoryLog();
            LocalFrameBus bus = L2Factory.CreateLocalBus();
            Seat[] seats = new Seat[N];
            int members = (1 << N) - 1;
            bool ticking = true;
            Thread ticker = null;
            try
            {
                for (int i = 0; i < N; i++)
                {
                    Seat seat = new Seat();
                    seats[i] = seat;
                    for (int k = 0; k < N; k++) seat.LastSeq[k] = -1;
                    DolphinPortOptions o = new DolphinPortOptions();
                    o.BindAddress = "127.0.0." + (31 + i);
                    o.Port = 0;
                    seat.Port = L2Factory.CreateDolphinPort(o, clock, log);
                    seat.Port.Start();
                    seat.Switch = (FrameSwitch)L2Factory.CreateSwitch(clock, log);
                    seat.Switch.Attach(seat.Port, bus.GetCarrier(i));
                    seat.Switch.SetOptions(new SwitchOptions());
                    seat.Switch.SetSlotTable(new SlotTable(i, members));
                    seat.Switch.Hold();
                    seat.Game = new FakeDolphin(seat.Port.LocalEndPoint);
                    seat.Game.KeepFrames = false;
                    int me = i;
                    seat.Game.OnFrame = delegate(byte[] f) { RealGameReceives(seats[me], me, f); };
                }

                // The app's 5 ms timer.
                ticker = new Thread(delegate()
                {
                    while (Volatile.Read(ref ticking))
                    {
                        for (int i = 0; i < N; i++)
                        {
                            seats[i].Port.Tick();
                            seats[i].Switch.Tick();
                        }
                        Thread.Sleep(5);
                    }
                });
                ticker.IsBackground = true;
                ticker.Start();

                // Boot: attach, ask, wait at the barrier, all released together, confirm.
                for (int i = 0; i < N; i++) seats[i].Game.Connect(SlotAddress.MacText(i));
                for (int i = 0; i < N; i++) Check.True(seats[i].Game.WaitText("connected;", 1, 3000), "game " + i + " attached");
                for (int i = 0; i < N; i++) seats[i].Game.SendFrame(Frames.DhcpDiscover(i, (uint)(0x100 + i)));
                Check.True(Wait.Until(delegate
                {
                    for (int i = 0; i < N; i++)
                    {
                        if (seats[i].Switch.Stage != GameStage.AskedForAddress) return false;
                    }
                    return true;
                }, 3000), "all eight are waiting at the barrier");
                Thread.Sleep(100);
                for (int i = 0; i < N; i++) Check.Equal(0L, seats[i].Game.FramesReceived, "game " + i + " is held");
                for (int i = 0; i < N; i++) seats[i].Switch.Release();
                for (int i = 0; i < N; i++)
                {
                    Seat seat = seats[i];
                    Check.True(Wait.Until(delegate { return Interlocked.Read(ref seat.Local) == 1; }, 3000), "game " + i + " got its OFFER");
                    seat.Game.SendFrame(Frames.DhcpRequest(i, (uint)(0x200 + i)));
                    Check.True(Wait.Until(delegate { return Interlocked.Read(ref seat.Local) == 2; }, 3000), "game " + i + " got its ACK");
                }

                // Race: every game sends to every other game 60 times a second, plus a broadcast a second.
                long[][] sent = new long[N][];
                for (int i = 0; i < N; i++) sent[i] = new long[N];
                long broadcasts = 0;
                long rounds = 0;
                Stopwatch watch = Stopwatch.StartNew();
                long durationMs = seconds * 1000L;
                while (watch.ElapsedMilliseconds < durationMs)
                {
                    long due = rounds * 1000 / 60;
                    while (watch.ElapsedMilliseconds < due) Thread.Sleep(1);
                    for (int s = 0; s < N; s++)
                    {
                        for (int r = 0; r < N; r++)
                        {
                            if (r == s) continue;
                            long seq = sent[s][r]++;
                            byte[] data = new byte[80];
                            Bytes.WriteU32(data, 0, (uint)seq);
                            for (int k = 4; k < data.Length; k++) data[k] = (byte)(seq * 13 + k + s);
                            seats[s].Game.SendFrame(Frames.Udp(Frames.Mac(r), Frames.Mac(s), Frames.Ip(s), Frames.Ip(r), 26512, 26512, data));
                        }
                        if (rounds % 60 == s)
                        {
                            seats[s].Game.SendFrame(Frames.Ssdp(s, 1900, 120));
                            broadcasts++;
                        }
                    }
                    rounds++;
                }

                // Everything sent must arrive: wait until the last frame is through.
                long expectedPerGame = rounds * (N - 1);
                bool allArrived = Wait.Until(delegate
                {
                    for (int r = 0; r < N; r++)
                    {
                        for (int s = 0; s < N; s++)
                        {
                            if (s != r && Interlocked.Read(ref seats[r].ReceivedFrom[s]) < sent[s][r]) return false;
                        }
                    }
                    return true;
                }, 10000);
                Thread.Sleep(200);

                long totalFrames = 0;
                for (int i = 0; i < N; i++)
                {
                    string who = "seat " + i;
                    Seat seat = seats[i];
                    Check.IsNull(seat.Error, who + ": what the game saw");
                    SwitchStats st = seat.Switch.GetStats();
                    SwitchCounters c = seat.Switch.GetCounters();
                    DolphinPortStats ps = seat.Port.GetStats();
                    SwitchTests.CheckAccounting(seat.Switch, who);

                    long sentByGame = 2 + expectedPerGame;
                    long ownBroadcasts = 0;
                    for (long round = 0; round < rounds; round++)
                    {
                        if (round % 60 == i) ownBroadcasts++;
                    }
                    sentByGame += ownBroadcasts;
                    Check.Equal(sentByGame, ps.FramesFromGame, who + ": the port received every frame its game sent");
                    Check.Equal(sentByGame, c.FromGameTotal, who + ": and passed every one to the switch");
                    Check.Equal(expectedPerGame + ownBroadcasts, st.FromGameForwarded, who + ": forwarded");
                    Check.Equal(0L, st.FromGameDropped + st.FromPeerDropped, who + ": nothing dropped");
                    Check.Equal(2L, st.DhcpAnswers, who + ": OFFER and ACK");

                    long fromPeers = 0;
                    for (int s = 0; s < N; s++)
                    {
                        if (s == i) continue;
                        Check.Equal(sent[s][i], Interlocked.Read(ref seat.ReceivedFrom[s]), who + ": race data received from seat " + s);
                        fromPeers += sent[s][i];
                    }
                    long othersBroadcasts = broadcasts - ownBroadcasts;
                    Check.Equal(othersBroadcasts, Interlocked.Read(ref seat.BroadcastsSeen), who + ": broadcasts received");
                    Check.Equal(fromPeers + othersBroadcasts, st.FromPeerDelivered, who + ": delivered by the switch");
                    Check.Equal(fromPeers + othersBroadcasts + 2, ps.FramesToGame, who + ": given to the game by the port");
                    Check.Equal(ps.FramesToGame, seat.Game.FramesReceived, who + ": received by the game");
                    Check.Equal(0L, ps.DatagramsFromNonLoopback + ps.FramesTooBig + ps.UnknownDatagrams, who + ": no strays");
                    Check.False(seat.Game.SawDisconnected, who + ": no 'disconnected'");
                    Check.True(seat.Port.IsClientAttached, who + ": still attached");
                    GameStage stage = seat.Switch.Stage;
                    Check.True(stage == GameStage.Racing || stage == GameStage.Linked, who + ": linked or racing (was " + stage + ")");
                    if (Long) Check.Equal(0L, c.HandlerFaults, who + ": no handler faults");
                    totalFrames += sentByGame;
                }
                Check.True(allArrived, "every frame arrived within 10 s of the last send");
                Check.Equal(rounds * N * (N - 1) + broadcasts * (N - 1), bus.FramesCarried, "bus: frames carried");
                Check.Equal(0L, bus.ToAbsentSlot, "bus: nothing to an empty seat");
                if (Long)
                {
                    // Twelve keepalives each over the minute, every one echoed.
                    for (int i = 0; i < N; i++) Check.True(seats[i].Game.CountTexts("keepalive") >= 10, "seat " + i + ": keepalives were sent");
                }
                PortTests.AssertNoAddresses(log);
                Console.WriteLine("  soak (real loopback UDP): 8 ports, " + seconds + " s, " + rounds + " rounds, " + totalFrames
                    + " frames from the games, " + bus.FramesCarried + " carried; none lost, repeated, reordered or changed.");
            }
            finally
            {
                Volatile.Write(ref ticking, false);
                if (ticker != null) ticker.Join(1000);
                for (int i = 0; i < N; i++)
                {
                    if (seats[i] == null) continue;
                    if (seats[i].Game != null) seats[i].Game.Dispose();
                    if (seats[i].Switch != null) seats[i].Switch.Dispose();
                    if (seats[i].Port != null) seats[i].Port.Dispose();
                }
            }
        }

        private static void RealGameReceives(Seat seat, int me, byte[] f)
        {
            if (f.Length < 14)
            {
                seat.Error = "a frame shorter than a header";
                return;
            }
            if (SlotAddress.IsGatewayMac(f, 6))
            {
                Interlocked.Increment(ref seat.Local);
                return;
            }
            int from = SlotAddress.SlotOfMac(f, 6);
            if (from < 0 || from == me)
            {
                seat.Error = "a frame from somebody who is not another member";
                return;
            }
            if (SlotAddress.IsSsdpMac(f, 0))
            {
                Interlocked.Increment(ref seat.BroadcastsSeen);
                return;
            }
            if (SlotAddress.SlotOfMac(f, 0) != me || f.Length != 42 + 80)
            {
                seat.Error = "a frame addressed to somebody else, or of the wrong size";
                return;
            }
            long seq = Bytes.ReadU32(f, 42);
            if (seq != seat.LastSeq[from] + 1) seat.Error = "race data from seat " + from + " lost, repeated or out of order";
            seat.LastSeq[from] = seq;
            for (int k = 4; k < 80; k++)
            {
                if (f[42 + k] != (byte)(seq * 13 + k + from))
                {
                    seat.Error = "race data from seat " + from + " was changed on the way";
                    break;
                }
            }
            Interlocked.Increment(ref seat.ReceivedFrom[from]);
        }
    }
}
