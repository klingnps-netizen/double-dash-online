using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading;
using Ddo.App;

namespace Ddo.Tests.Integration
{
    /// <summary>One player's network with a plug that can be pulled: nothing goes out or comes in, and nobody is told.</summary>
    internal sealed class PluggedNetwork : INetworkEnvironment
    {
        private sealed class PluggedTransport : ITransport
        {
            private readonly ITransport inner;
            private readonly PluggedNetwork net;

            public PluggedTransport(ITransport inner, PluggedNetwork net)
            {
                this.inner = inner;
                this.net = net;
                inner.Received += In;
            }

            public event DatagramHandler Received;
            public IPEndPoint LocalEndPoint { get { return inner.LocalEndPoint; } }
            public void Start() { inner.Start(); }

            public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
            {
                if (!net.Pulled) inner.Send(datagram, offset, count, to);
            }

            private void In(byte[] datagram, IPEndPoint from)
            {
                DatagramHandler h = Received;
                if (h != null && !net.Pulled) h(datagram, from);
            }

            public void Dispose()
            {
                inner.Received -= In;
                inner.Dispose();
            }
        }

        private readonly LoopbackEnvironment inner;
        public volatile bool Pulled;

        public PluggedNetwork(LoopbackEnvironment inner) { this.inner = inner; }
        public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount) { return new PluggedTransport(inner.OpenTransport(bindAddress, preferredPort, portCount), this); }
        public IPEndPoint[] ResolveStunServers() { return inner.ResolveStunServers(); }
        public IPAddress[] GetLanAddresses() { return inner.GetLanAddresses(); }
        public IPAddress[] GetBroadcastAddresses() { return inner.GetBroadcastAddresses(); }
        public IStun CreateStun() { return inner.CreateStun(); }
        public IPortMapper PortMapper { get { return inner.PortMapper; } }
    }

    /// <summary>
    /// Two to eight copies of the app in one room, each with its own race console, 20 ms (and a little
    /// jitter and loss) apart. Ann hosts. The checks are kept and reported later, so several parties can
    /// run at the same time.
    /// </summary>
    internal sealed class RaceParty : IDisposable
    {
        /// <summary>The room was not in the state the test starts from; the rest of this party's test makes no sense.</summary>
        internal sealed class Stuck : Exception
        {
            public Stuck(string what) : base(what) { }
        }

        private sealed class Result
        {
            public string Name;
            public bool Ok;
            public string Detail;
        }

        public const int Ann = 0, Ben = 1, Cy = 2, Dee = 3, Eve = 4, Fay = 5, Gus = 6, Hal = 7;
        private static readonly string[] names = new string[] { "Ann", "Ben", "Cy", "Dee", "Eve", "Fay", "Gus", "Hal" };

        private readonly string label;
        private readonly List<Result> results = new List<Result>();
        private readonly List<string> notes = new List<string>();
        private readonly Stopwatch watch = Stopwatch.StartNew();
        public readonly int Count;
        public readonly AppSeat<RaceConsole>[] Seats;
        public readonly PluggedNetwork[] Nets;
        public readonly string HostAddress;
        /// <summary>Settings for each console, before it starts: who, which console.</summary>
        public Action<int, RaceConsole> Configure;

        public RaceParty(string label, int players)
        {
            this.label = label;
            Count = players;
            Seats = new AppSeat<RaceConsole>[players];
            Nets = new PluggedNetwork[players];
            // Addresses of our own: parties and test programs run at the same time.
            int world = RigWorld.NextLoopbackOffset();
            HostAddress = RigAddress.Loopback(0, world).ToString();
            LinkImpairment lag = new LinkImpairment();
            lag.DelayMs = 20;
            lag.JitterMs = 4;
            lag.LossPercent = 1;
            for (int i = 0; i < players; i++)
            {
                int who = i;
                Seats[i] = new AppSeat<RaceConsole>(names[i], RigAddress.Loopback(i, world).ToString(), i == 0 ? new string[] { "--test-public", "203.0.113.9" } : null,
                    delegate(ITransport cable, IPEndPoint app, GameLaunch launch, Func<long> nowUs)
                    {
                        RaceConsole c = new RaceConsole(cable, app, launch.Slot, launch.InputDelayFrames);
                        if (Configure != null) Configure(who, c);
                        return c;
                    },
                    lag.Clone(),
                    delegate(LoopbackEnvironment e)
                    {
                        Nets[who] = new PluggedNetwork(e);
                        return Nets[who];
                    });
            }
        }

        // ---- looking ---------------------------------------------------------------------------------------

        public AppSeat<RaceConsole> Host { get { return Seats[0]; } }
        public RaceConsole Game(int i) { return Seats[i].Engine.Game; }
        public string Name(int i) { return names[i]; }
        public GameStage Stage(int i) { return Seats[i].Status.Stage; }

        public RoomPhase Phase(int i)
        {
            RoomSnapshot r = Seats[i].Status.Room;
            return r == null ? RoomPhase.Lobby : r.Phase;
        }

        public bool AllInPhase(RoomPhase p, params int[] except)
        {
            for (int i = 0; i < Count; i++)
            {
                if (Array.IndexOf(except, i) >= 0) continue;
                if (Seats[i].Status.Room == null || Seats[i].Status.Room.Phase != p) return false;
            }
            return true;
        }

        public int Frames(int i)
        {
            RaceConsole g = Game(i);
            return g == null ? 0 : g.RaceFrames;
        }

        public string Launches()
        {
            StringBuilder sb = new StringBuilder("games started:");
            for (int i = 0; i < Count; i++) sb.Append(' ').Append(names[i]).Append(' ').Append(Seats[i].Engine.Launches);
            return sb.ToString();
        }

        public bool AllLaunched(int times, params int[] except)
        {
            for (int i = 0; i < Count; i++)
            {
                if (Array.IndexOf(except, i) < 0 && Seats[i].Engine.Launches != times) return false;
            }
            return true;
        }

        public string Now()
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < Count; i++)
            {
                AppStatus a = Seats[i].Status;
                RaceConsole g = Game(i);
                sb.Append(i > 0 ? "; " : "").Append(names[i]).Append(' ').Append(a.Room == null ? "no room" : a.Room.Phase.ToString()).Append('/').Append(a.Stage).Append('/').Append(a.Game)
                    .Append(" [").Append(g == null ? "no game" : g.Describe()).Append(']');
            }
            return sb.ToString();
        }

        // ---- checks -----------------------------------------------------------------------------------------

        public bool Check(string what, bool ok, string detail)
        {
            Result r = new Result();
            r.Name = what;
            r.Ok = ok;
            r.Detail = detail;
            results.Add(r);
            if (!ok) notes.Add("at " + Num.F2(watch.ElapsedMilliseconds / 1000.0) + " s, '" + what + "' failed: " + Now());
            return ok;
        }

        public void Need(bool ok, string what)
        {
            if (!ok) throw new Stuck(what);
        }

        public static bool Wait(Func<bool> done, int ms) { return AppTest.Wait(done, ms); }

        /// <summary>
        /// The race goes on for these players: over so many seconds, after giving it time to settle a drop,
        /// each of their consoles computes at least nine tenths of the frames it should.
        /// </summary>
        public bool RacesOn(string what, double settleSeconds, double seconds, params int[] who)
        {
            Thread.Sleep((int)(settleSeconds * 1000));
            StringBuilder sb = new StringBuilder();
            // A PC that is busy with something else for a moment holds everybody up: then look once more.
            for (int look = 0; look < 2; look++)
            {
                int[] before = new int[who.Length];
                for (int i = 0; i < who.Length; i++) before[i] = Frames(who[i]);
                Stopwatch w = Stopwatch.StartNew();
                Thread.Sleep((int)(seconds * 1000));
                double want = w.Elapsed.TotalSeconds * 59.94 * 0.9;
                bool fast = true, broken = false;
                sb.Append(look == 0 ? "frames in " : "; once more, in ").Append(Num.F2(w.Elapsed.TotalSeconds)).Append(" s:");
                for (int i = 0; i < who.Length; i++)
                {
                    int done = Frames(who[i]) - before[i];
                    RaceConsole g = Game(who[i]);
                    if (done < want) fast = false;
                    if (g == null || g.FirstError != null) broken = true;
                    sb.Append(' ').Append(names[who[i]]).Append(' ').Append(done);
                }
                if (broken) break;
                if (fast) return Check(what, true, sb.ToString());
            }
            return Check(what, false, sb.ToString());
        }

        /// <summary>These players' consoles computed the same race, frame by frame.</summary>
        public bool SameRace(string what, int race, params int[] who)
        {
            uint[] first = Game(who[0]) == null ? new uint[0] : Game(who[0]).RaceLog(race);
            int common = first.Length;
            for (int i = 1; i < who.Length; i++)
            {
                uint[] other = Game(who[i]) == null ? new uint[0] : Game(who[i]).RaceLog(race);
                common = Math.Min(common, other.Length);
                for (int f = 0; f < Math.Min(first.Length, other.Length); f++)
                {
                    if (first[f] != other[f]) return Check(what, false, names[who[0]] + " and " + names[who[i]] + " differ from frame " + f);
                }
            }
            return Check(what, common > 30, common + " frames alike");
        }

        // ---- the usual way into a race ------------------------------------------------------------------------

        public void Room()
        {
            Host.App.CreateRoom(names[0]);
            Need(Wait(delegate { return Host.Status.Phase == AppPhase.InRoom && Host.Status.Room != null; }, 8000), "creating the room");
            for (int i = 1; i < Count; i++)
            {
                int who = i;
                Seats[i].App.JoinRoom(Host.Status.Invite, names[i]);
                Need(Wait(delegate { return Seats[who].Status.Phase == AppPhase.InRoom && Seats[who].Members == who + 1; }, 12000), names[i] + " joining");
            }
            Need(Wait(delegate
            {
                RoomSnapshot r = Host.Status.Room;
                return r != null && r.Members.Length == Count && r.AllPairsVerified();
            }, 12000), "everybody connected with everybody");
        }

        public void WaitForTitle(params int[] who)
        {
            for (int i = 0; i < who.Length; i++)
            {
                int k = who[i];
                Need(Wait(delegate { return Game(k) != null && Game(k).At == RaceConsole.Where.Title && Stage(k) == GameStage.Booted; }, 9000), names[k] + "'s game at its title screen");
            }
        }

        public void ChooseOnlineRace(params int[] who)
        {
            WaitForTitle(who);
            for (int i = 0; i < who.Length; i++) Game(who[i]).EnterOnlineRace();
        }

        /// <summary>The host presses START RACE in the app as soon as it is allowed.</summary>
        public void StartMatch()
        {
            Need(Wait(delegate { return Host.Status.WhyNotStart == null && Phase(0) == RoomPhase.Lobby && Host.Status.Room.WhyNotStart == null; }, 9000), "START RACE allowed (" + Host.Status.WhyNotStart + ")");
            Host.App.StartMatch();
        }

        public void Linked(params int[] who)
        {
            Need(Wait(delegate
            {
                for (int i = 0; i < who.Length; i++) if (Game(who[i]) == null || Game(who[i]).LinkedCount != who.Length - 1) return false;
                return true;
            }, 12000), "the games linked");
        }

        public int[] Everybody()
        {
            int[] all = new int[Count];
            for (int i = 0; i < Count; i++) all[i] = i;
            return all;
        }

        public int[] AllBut(params int[] except)
        {
            List<int> rest = new List<int>();
            for (int i = 0; i < Count; i++) if (Array.IndexOf(except, i) < 0) rest.Add(i);
            return rest.ToArray();
        }

        /// <summary>From the title screens to "N systems connected".</summary>
        public void LinkAll()
        {
            ChooseOnlineRace(Everybody());
            StartMatch();
            Linked(Everybody());
        }

        public void InRace(int race, params int[] who)
        {
            Need(Wait(delegate
            {
                for (int i = 0; i < who.Length; i++) if (Game(who[i]) == null || Game(who[i]).RacesStarted < race || Game(who[i]).RaceFrames < 60) return false;
                return true;
            }, 15000), "race " + race + " running");
        }

        public void Race(int starter)
        {
            LinkAll();
            Thread.Sleep(300);
            Need(Game(starter).PressStart(), "START accepted");
            InRace(1, Everybody());
        }

        /// <summary>Back in the lobby everybody, the ones whose game had closed or hung too, gets a fresh game.</summary>
        public void EverybodyIsReadyForTheNextMatch(string what, int launchesBefore)
        {
            EverybodyIsReadyForTheNextMatchIn(what, launchesBefore, 6000);
        }

        public void EverybodyIsReadyForTheNextMatchIn(string what, int launchesBefore, int ms)
        {
            bool ok = Wait(delegate
            {
                for (int i = 0; i < Count; i++)
                {
                    RaceConsole g = Game(i);
                    if (Phase(i) != RoomPhase.Lobby || Seats[i].Engine.Launches < launchesBefore + 1 || g == null || g.At != RaceConsole.Where.Title || Stage(i) != GameStage.Booted) return false;
                }
                return true;
            }, ms);
            Check(what, ok, Launches() + "; " + Now());
        }

        public void ClearMessages()
        {
            for (int i = 0; i < Count; i++) Seats[i].ClearMessages();
        }

        // ---- running -------------------------------------------------------------------------------------------------

        internal void Run(Action<RaceParty> body)
        {
            try
            {
                body(this);
            }
            catch (Stuck e)
            {
                Check("got_as_far_as_the_test", false, "stopped at: " + e.Message);
            }
            catch (Exception e)
            {
                Check("got_as_far_as_the_test", false, e.GetType().Name + ": " + e.Message);
            }
        }

        internal void Report(Scn s)
        {
            bool failed = false;
            for (int i = 0; i < results.Count; i++)
            {
                s.Check(label + (label.Length > 0 ? "." : "") + results[i].Name, results[i].Ok, results[i].Detail);
                if (!results[i].Ok) failed = true;
            }
            if (!failed) return;
            for (int i = 0; i < notes.Count; i++) s.Info(label + " " + notes[i]);
            for (int i = 0; i < Count; i++)
            {
                string[] story = Seats[i].Story;
                for (int k = 0; k < story.Length; k++) s.Info(label + " " + names[i] + "'s window at " + story[k]);
            }
        }

        public void Dispose()
        {
            for (int i = Count - 1; i >= 0; i--) if (Seats[i] != null) Seats[i].Dispose();
        }
    }

    /// <summary>One party with its test. Several of them run at the same time, to keep the wall clock short.</summary>
    internal sealed class RaceTrial
    {
        public readonly string Label;
        public readonly int Players;
        public readonly Action<RaceParty> Body;

        public RaceTrial(string label, int players, Action<RaceParty> body)
        {
            Label = label;
            Players = players;
            Body = body;
        }

        public static void RunTogether(Scn s, params RaceTrial[] trials)
        {
            RaceParty[] parties = new RaceParty[trials.Length];
            Thread[] threads = new Thread[trials.Length];
            try
            {
                for (int i = 0; i < trials.Length; i++) parties[i] = new RaceParty(trials[i].Label, trials[i].Players);
                for (int i = 0; i < trials.Length; i++)
                {
                    int k = i;
                    threads[i] = new Thread(delegate() { parties[k].Run(trials[k].Body); });
                    threads[i].IsBackground = true;
                    threads[i].Start();
                }
                for (int i = 0; i < trials.Length; i++) threads[i].Join();
                for (int i = 0; i < trials.Length; i++) parties[i].Report(s);
            }
            finally
            {
                for (int i = 0; i < trials.Length; i++) if (parties[i] != null) parties[i].Dispose();
            }
        }
    }
}
