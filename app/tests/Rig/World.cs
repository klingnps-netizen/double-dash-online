using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace Ddo.Tests
{
    public enum RigMode
    {
        /// <summary>Fake clock, 1 ms steps, the rig's impaired network, in-memory game cables. Exact and repeatable.</summary>
        Sim = 0,
        /// <summary>Real clock, real UDP sockets on 127.x.y.z for the overlay AND the game cable.</summary>
        Sockets = 1,
        /// <summary>Real clock, impaired in-memory network between players, real UDP game cable.</summary>
        LiveImpaired = 2
    }

    public sealed class WorldOptions
    {
        public RigMode Mode = RigMode.Sim;
        public int Seed = 1;
        /// <summary>Null = PackageRegistry.Current.</summary>
        public IPackageFactory Factory;
        /// <summary>Optional: a different set of packages per player (mixed runs).</summary>
        public Func<int, IPackageFactory> FactoryFor;
        /// <summary>Every player's overlay shares one address and differs only by port (several copies of the app on one PC).</summary>
        public bool OnePc;
        /// <summary>Simulated only: every player is on one home network (192.168.77.x) with no usable internet address.</summary>
        public bool HomeNetwork;
        public bool EchoLogs;
    }

    /// <summary>Somebody on the network who is not a player: sends raw datagrams, records what comes back.</summary>
    public sealed class RigOutsider : IDisposable
    {
        private readonly ITransport transport;
        private readonly List<byte[]> received = new List<byte[]>();

        internal RigOutsider(ITransport transport)
        {
            this.transport = transport;
            transport.Received += delegate(byte[] d, IPEndPoint from) { lock (received) { if (received.Count < 10000) received.Add(d); } };
            transport.Start();
        }

        public IPEndPoint LocalEndPoint { get { return transport.LocalEndPoint; } }
        public void Send(byte[] datagram, IPEndPoint to) { transport.Send(datagram, 0, datagram.Length, to); }
        public byte[][] Received { get { lock (received) { return received.ToArray(); } } }
        public void Dispose() { transport.Dispose(); }
    }

    /// <summary>
    /// Everything one scenario runs in: the clock, the network between players, the players' stacks
    /// and their fake consoles. Simulated worlds advance only when the scenario steps them; live
    /// worlds run on a pump thread in real time.
    /// </summary>
    public sealed class RigWorld : IDisposable
    {
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint milliseconds);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint milliseconds);

        private static int worldCounter;

        private readonly object gate = new object();
        private readonly List<RigStack> stacks = new List<RigStack>();
        private readonly List<FakeDolphin> games = new List<FakeDolphin>();
        private readonly List<RigOutsider> outsiders = new List<RigOutsider>();
        private readonly FakeClock fakeClock;
        private readonly Stopwatch watch = Stopwatch.StartNew();
        private readonly RigImpairedNetwork network;
        private readonly int loopbackOffset;
        private readonly long refusedAtStart;
        private Thread pump;
        private volatile bool stopping;
        private bool timerRaised;
        private long simSteps;

        public readonly WorldOptions Options;
        public readonly IClock Clock;

        public RigWorld(WorldOptions options)
        {
            Options = options ?? new WorldOptions();
            if (Options.Factory == null) Options.Factory = PackageRegistry.Current;
            loopbackOffset = NextLoopbackOffset();
            refusedAtStart = LoopbackGuard.RefusedSends;
            if (Options.Mode == RigMode.Sim)
            {
                fakeClock = new FakeClock(1000);
                Clock = fakeClock;
            }
            else
            {
                Clock = new SystemClock();
            }
            if (Options.Mode != RigMode.Sockets) network = new RigImpairedNetwork(Clock, Options.Seed);
            if (Options.Mode != RigMode.Sim)
            {
                try
                {
                    timeBeginPeriod(1);
                    timerRaised = true;
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                pump = new Thread(PumpLoop);
                pump.IsBackground = true;
                pump.Name = "rig-pump";
                pump.Priority = ThreadPriority.AboveNormal;
                pump.Start();
            }
        }

        /// <summary>The third octet of the loopback addresses of one world, different for every world of this program (see LoopbackBlock).</summary>
        public static int NextLoopbackOffset()
        {
            return 1 + Interlocked.Increment(ref worldCounter) % 250;
        }

        // ---- basics ---------------------------------------------------------------------------------

        public bool IsSim { get { return Options.Mode == RigMode.Sim; } }
        /// <summary>The network between players, or null when the players use real loopback sockets.</summary>
        public RigImpairedNetwork Network { get { return network; } }
        public long SimSteps { get { return simSteps; } }
        /// <summary>Attempts to send to an address that is not this PC since this world began (real-socket modes). Must be 0.</summary>
        public long RefusedOutsideSends { get { return LoopbackGuard.RefusedSends - refusedAtStart; } }

        /// <summary>The time base of every fake console: microseconds.</summary>
        public long NowUs()
        {
            if (fakeClock != null) return fakeClock.NowMs * 1000;
            return watch.ElapsedTicks * 1000000L / Stopwatch.Frequency;
        }

        public RigStack[] Stacks { get { lock (gate) { return stacks.ToArray(); } } }

        /// <summary>Players that are in a room right now and have not been killed.</summary>
        public RigStack[] InRoom
        {
            get
            {
                List<RigStack> list = new List<RigStack>();
                RigStack[] all = Stacks;
                for (int i = 0; i < all.Length; i++) if (all[i].IsAlive && all[i].InRoom) list.Add(all[i]);
                return list.ToArray();
            }
        }

        public RigStack AddPlayer(string name)
        {
            int index;
            lock (gate) { index = stacks.Count; }
            IPackageFactory factory = Options.FactoryFor != null ? Options.FactoryFor(index) : Options.Factory;
            IPAddress gameAddress = RigAddress.Loopback(index, loopbackOffset);
            IPAddress address;
            if (Options.Mode == RigMode.Sockets) address = RigAddress.Loopback(Options.OnePc ? 0 : index, loopbackOffset);
            else if (Options.HomeNetwork) address = RigAddress.SimHome(index);
            else address = RigAddress.SimInternet(Options.OnePc ? 0 : index);
            RigStack s = new RigStack(this, index, name ?? ("P" + (index + 1)), factory, address, gameAddress);
            if (Options.HomeNetwork && Options.Mode != RigMode.Sockets)
            {
                // a house with no way in from the internet: the connection test gets no answer
                s.Env.LanAddresses = new IPAddress[] { address };
                s.Env.BroadcastAddresses = new IPAddress[] { new IPAddress(new byte[] { 192, 168, 77, 255 }) };
                s.Env.Stun.Silent = true;
            }
            lock (gate) { stacks.Add(s); }
            return s;
        }

        internal void NoteGame(FakeDolphin game)
        {
            lock (gate) { games.Add(game); }
        }

        /// <summary>Every fake console this world has started, including the ones already switched off.</summary>
        public FakeDolphin[] Games { get { lock (gate) { return games.ToArray(); } } }

        /// <summary>A non-player with its own address (simulated: 198.51.100.x; sockets: 127.x.y.200+).</summary>
        public RigOutsider AddOutsider(int number)
        {
            ITransport t;
            if (network != null) t = network.CreateEndpoint(new IPEndPoint(new IPAddress(new byte[] { 198, 51, 100, (byte)(10 + number) }), 40000 + number));
            else t = new UdpLoopbackTransport(new IPEndPoint(RigAddress.LoopbackAt(loopbackOffset, 200 + number), 0));
            RigOutsider o = new RigOutsider(t);
            lock (gate) { outsiders.Add(o); }
            return o;
        }

        // ---- time -----------------------------------------------------------------------------------

        private void StepOnce()
        {
            RigStack[] all;
            lock (gate) { all = stacks.ToArray(); }
            fakeClock.Advance(1);
            simSteps++;
            network.Tick();
            for (int i = 0; i < all.Length; i++) all[i].Tick();
            for (int i = 0; i < all.Length; i++)
            {
                FakeDolphin d = all[i].Game;
                if (d != null) d.Tick();
            }
            for (int i = 0; i < all.Length; i++) all[i].PumpCable();
        }

        /// <summary>Lets time pass: simulated worlds take that many 1 ms steps, live worlds sleep.</summary>
        public void Step(int milliseconds)
        {
            if (fakeClock != null)
            {
                for (int i = 0; i < milliseconds; i++) StepOnce();
            }
            else
            {
                Thread.Sleep(milliseconds);
            }
        }

        /// <summary>Lets time pass until the condition holds. False if it did not within the timeout.</summary>
        public bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            if (fakeClock != null)
            {
                for (int i = 0; i < timeoutMs; i++)
                {
                    if (condition()) return true;
                    StepOnce();
                }
                return condition();
            }
            long deadline = watch.ElapsedMilliseconds + timeoutMs;
            while (watch.ElapsedMilliseconds < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(2);
            }
            return condition();
        }

        private void PumpLoop()
        {
            long lastStacks = -1000;
            while (!stopping)
            {
                RigStack[] all;
                FakeDolphin[] consoles;
                lock (gate)
                {
                    all = stacks.ToArray();
                    consoles = games.ToArray();
                }
                try
                {
                    if (network != null) network.Tick();
                    for (int i = 0; i < consoles.Length; i++) consoles[i].Tick();
                    long now = watch.ElapsedMilliseconds;
                    if (now - lastStacks >= 4)
                    {
                        lastStacks = now;
                        for (int i = 0; i < all.Length; i++) all[i].Tick();
                    }
                }
                catch (Exception e)
                {
                    RigFaults.Record("pump thread", e);
                }
                Thread.Sleep(1);
            }
        }

        // ---- room helpers ---------------------------------------------------------------------------

        public RigStack HostStack
        {
            get
            {
                RigStack[] all = Stacks;
                for (int i = 0; i < all.Length; i++) if (all[i].IsAlive && all[i].IsHost) return all[i];
                return null;
            }
        }

        /// <summary>Types the code or pastes the invite and waits for the answer. Null if nothing came back in time.</summary>
        public JoinFinished Join(RigStack guest, string codeOrInvite, int timeoutMs)
        {
            string problem;
            if (!guest.BeginJoin(codeOrInvite, out problem))
            {
                JoinFinished bad = new JoinFinished();
                bad.Joined = false;
                bad.Code = "text";
                bad.Text = problem;
                return bad;
            }
            WaitUntil(delegate { return guest.LastJoin != null; }, timeoutMs);
            return guest.LastJoin;
        }

        /// <summary>True when every player in the room holds the host's newest picture of it and every pair is connected.</summary>
        public bool RoomSettled(RigStack host, int expectedMembers)
        {
            RoomSnapshot hs = host.Snapshot;
            if (hs == null || hs.Members.Length != expectedMembers || !hs.AllPairsVerified()) return false;
            RigStack[] members = InRoom;
            if (members.Length != expectedMembers) return false;
            for (int i = 0; i < members.Length; i++)
            {
                RoomSnapshot s = members[i].Snapshot;
                if (s == null || s.Members.Length != expectedMembers || s.Phase != hs.Phase || s.Match != hs.Match) return false;
                if (s.MemberMask != hs.MemberMask) return false;
            }
            return true;
        }

        /// <summary>
        /// The first player creates a room, the others join (odd players type the code, even ones paste
        /// the invite when both exist), and everyone waits until all pairs are connected.
        /// Returns null on success, otherwise what went wrong.
        /// </summary>
        public string BuildRoom(int players, RoomSettings settings, bool joinAllAtOnce)
        {
            RigStack host = AddPlayer("Host");
            RoomCreated created = host.CreateRoom(settings);
            if (created == null) return "Create returned nothing";
            List<RigStack> guests = new List<RigStack>();
            for (int i = 1; i < players; i++)
            {
                RigStack g = AddPlayer("Guest" + i);
                guests.Add(g);
                string text = (created.Code != null && (i % 2 == 1 || created.Invite == null)) ? created.Code : created.Invite;
                string problem;
                if (!g.BeginJoin(text, out problem)) return "player " + (i + 1) + " could not use the code: " + problem;
                if (!joinAllAtOnce)
                {
                    RigStack waitFor = g;
                    if (!WaitUntil(delegate { return waitFor.LastJoin != null; }, 15000)) return "player " + (i + 1) + ": join never finished";
                    if (!g.LastJoin.Joined) return "player " + (i + 1) + " was refused: " + g.LastJoin.Code + " / " + g.LastJoin.Text;
                }
            }
            if (joinAllAtOnce)
            {
                bool done = WaitUntil(delegate
                {
                    for (int i = 0; i < guests.Count; i++) if (guests[i].LastJoin == null) return false;
                    return true;
                }, 20000);
                if (!done) return "some joins never finished";
                for (int i = 0; i < guests.Count; i++)
                {
                    if (!guests[i].LastJoin.Joined) return "player " + (i + 2) + " was refused: " + guests[i].LastJoin.Code + " / " + guests[i].LastJoin.Text;
                }
            }
            if (!WaitUntil(delegate { return RoomSettled(host, players); }, 30000)) return "the room never settled: " + DescribeRoom(host);
            return null;
        }

        /// <summary>A short, address-free description of the room for failure messages.</summary>
        public string DescribeRoom(RigStack host)
        {
            RoomSnapshot s = host == null ? null : host.Snapshot;
            if (s == null) return "no room";
            string text = "members=" + s.Members.Length + " phase=" + s.Phase + " match=" + s.Match + " rev=" + s.Revision + " why=" + (s.WhyNotStart ?? "-") + " stages=";
            for (int i = 0; i < s.Members.Length; i++) text += s.Members[i].Slot + ":" + GameStageText.ToWire(s.Members[i].Stage) + " ";
            return text;
        }

        /// <summary>
        /// Everyone chooses Online Race (optionally one after the other), the host presses Start, the
        /// barrier opens, the consoles find each other, and the race data starts.
        /// Returns null on success, otherwise what went wrong.
        /// </summary>
        public string StartRace(int staggerMs)
        {
            RigStack host = HostStack;
            if (host == null) return "no host";
            RigStack[] members = InRoom;
            for (int i = 0; i < members.Length; i++)
            {
                FakeDolphin d = members[i].Game;
                if (d == null) return "player " + (members[i].Index + 1) + " has no console";
                if (d.State == FakeGameState.Booted) d.EnterOnlineRace();
                if (staggerMs > 0) Step(staggerMs);
            }
            RoomSnapshot before = host.Snapshot;
            BarrierMode mode = before == null ? BarrierMode.HoldDhcp : before.Settings.Barrier;
            int goBefore = host.GoCount;
            if (!WaitUntil(delegate { return host.Host.WhyNotStart() == null; }, 20000)) return "the host could not start: " + host.Host.WhyNotStart() + " | " + DescribeRoom(host);
            host.Host.Start();
            if (!WaitUntil(delegate
            {
                RigStack[] now = InRoom;
                for (int i = 0; i < now.Length; i++) if (now[i].GoCount == 0 || now[i].LastGoMatch != host.Snapshot.Match) return false;
                return host.GoCount > goBefore;
            }, 10000)) return "not everyone was released: " + DescribeRoom(host);
            if (mode == BarrierMode.Off)
            {
                // nothing was held, so nothing more to wait for here
            }
            if (!WaitUntil(delegate
            {
                RigStack[] now = InRoom;
                for (int i = 0; i < now.Length; i++) if (!now[i].Game.HasAddress) return false;
                return true;
            }, 10000)) return "a console never got its address: " + DescribeRoom(host);
            int n = members.Length;
            if (!WaitUntil(delegate
            {
                RigStack[] now = InRoom;
                for (int i = 0; i < now.Length; i++) if (now[i].Game.TwoWayPeerCount < n - 1) return false;
                return true;
            }, 20000)) return "the consoles did not all find each other: " + DescribeLinks();
            members = InRoom;
            for (int i = 0; i < members.Length; i++) members[i].Game.BeginRace();
            return null;
        }

        public string DescribeLinks()
        {
            string text = "";
            RigStack[] members = InRoom;
            for (int i = 0; i < members.Length; i++)
            {
                FakeDolphin d = members[i].Game;
                text += "P" + (members[i].Index + 1) + ":" + (d == null ? "none" : d.State + "/linked=" + d.LinkedPeerCount + "/twoway=" + d.TwoWayPeerCount + "/early=" + d.EarlyFrames) + " ";
            }
            return text;
        }

        /// <summary>Stops every console from starting new traffic and lets what is in flight arrive.</summary>
        public void QuietAndDrain(int drainMs)
        {
            RigStack[] all = Stacks;
            for (int i = 0; i < all.Length; i++)
            {
                FakeDolphin d = all[i].Game;
                if (d != null) d.Quiet = true;
            }
            Step(drainMs);
        }

        public void Unquiet()
        {
            RigStack[] all = Stacks;
            for (int i = 0; i < all.Length; i++)
            {
                FakeDolphin d = all[i].Game;
                if (d != null) d.Quiet = false;
            }
        }

        /// <summary>The race stream between every ordered pair of the given players, as the receiving console measured it.</summary>
        public RunTotals CollectRace(RigStack[] members)
        {
            RunTotals totals = new RunTotals();
            for (int a = 0; a < members.Length; a++)
            {
                for (int b = 0; b < members.Length; b++)
                {
                    if (a == b) continue;
                    FakeDolphin from = members[a].Game;
                    FakeDolphin to = members[b].Game;
                    if (from == null || to == null) continue;
                    FakePeer sentSide = from.Peer(to.Slot);
                    FakePeer gotSide = to.Peer(from.Slot);
                    PairResult p = new PairResult();
                    p.From = from.Slot;
                    p.To = to.Slot;
                    p.Sent = sentSide == null ? 0 : sentSide.RaceSent;
                    if (gotSide != null && gotSide.RaceStreamSeen == from.RaceStream)
                    {
                        p.Unique = gotSide.RaceData.Unique;
                        p.Duplicates = gotSide.RaceData.Duplicates;
                        p.Reordered = gotSide.RaceData.Reordered;
                        p.LongestGapUs = gotSide.RaceData.LongestGapUs;
                        p.Delay = gotSide.RaceData.Delay;
                    }
                    else
                    {
                        p.Delay = new DelaySeries(1);
                    }
                    totals.Add(p);
                }
            }
            return totals;
        }

        public void Dispose()
        {
            stopping = true;
            if (pump != null) pump.Join(2000);
            RigStack[] all;
            RigOutsider[] others;
            lock (gate)
            {
                all = stacks.ToArray();
                others = outsiders.ToArray();
            }
            for (int i = 0; i < all.Length; i++) all[i].Dispose();
            for (int i = 0; i < others.Length; i++) others[i].Dispose();
            if (timerRaised)
            {
                timeEndPeriod(1);
                timerRaised = false;
            }
        }
    }
}
