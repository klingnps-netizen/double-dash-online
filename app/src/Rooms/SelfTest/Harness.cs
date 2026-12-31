using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>Everything one room object raised, in order.</summary>
    internal sealed class Recorder
    {
        public readonly List<RoomSnapshot> Snapshots = new List<RoomSnapshot>();
        public readonly List<RoomNotice> Notices = new List<RoomNotice>();
        public readonly List<int> Gos = new List<int>();
        public readonly List<RoomClosedInfo> Closes = new List<RoomClosedInfo>();
        public readonly List<JoinFinished> Joins = new List<JoinFinished>();

        public int EventCount { get { return Snapshots.Count + Notices.Count + Gos.Count + Closes.Count + Joins.Count; } }

        public void Attach(IRoomSession session, FakeOverlay overlay, string tag)
        {
            session.SnapshotChanged += delegate(RoomSnapshot s)
            {
                lock (Snapshots) { Snapshots.Add(s); }
                lock (overlay.Calls) { overlay.Calls.Add("event " + tag + " snapshot " + s.Revision); }
            };
            session.Notice += delegate(RoomNotice n) { lock (Notices) { Notices.Add(n); } };
            session.Go += delegate(int m)
            {
                lock (Gos) { Gos.Add(m); }
                lock (overlay.Calls) { overlay.Calls.Add("event " + tag + " go " + m); }
            };
            session.Closed += delegate(RoomClosedInfo c) { lock (Closes) { Closes.Add(c); } };
        }

        public RoomNotice FindNotice(string kind, int slot)
        {
            lock (Notices)
            {
                for (int i = Notices.Count - 1; i >= 0; i--)
                {
                    if (Notices[i].Kind == kind && (slot < -1 || Notices[i].Slot == slot)) return Notices[i];
                }
            }
            return null;
        }

        public int CountNotices(string kind)
        {
            int n = 0;
            lock (Notices)
            {
                for (int i = 0; i < Notices.Count; i++) if (Notices[i].Kind == kind) n++;
            }
            return n;
        }

        public JoinFinished LastJoin { get { return Joins.Count == 0 ? null : Joins[Joins.Count - 1]; } }
        public RoomClosedInfo LastClose { get { return Closes.Count == 0 ? null : Closes[Closes.Count - 1]; } }
    }

    /// <summary>One app: an overlay with both room objects on it, exactly as the integrator wires them.</summary>
    internal sealed class Player
    {
        public string Name;
        public FakeOverlay Overlay;
        public IRoomHost Host;
        public IRoomClient Client;
        public readonly MemoryLog Log = new MemoryLog();
        public readonly Recorder H = new Recorder();
        public readonly Recorder C = new Recorder();
        public bool Vanished;

        public IRoomSession Session { get { return Host.InRoom ? (IRoomSession)Host : (IRoomSession)Client; } }
        public RoomSnapshot Snap { get { return Session.Snapshot; } }
        public bool InRoom { get { return Host.InRoom || Client.InRoom; } }
    }

    internal sealed class World
    {
        public readonly FakeClock Clock = new FakeClock();
        public readonly FakeNet Net;
        public readonly List<Player> Players = new List<Player>();
        public int StepMs = 1;

        public World(int seed)
        {
            Net = new FakeNet(Clock, seed);
        }

        public static BuildFingerprint Build()
        {
            BuildFingerprint b = new BuildFingerprint();
            b.PatchVersion = "1.0.0";
            b.DolSha1 = "0123456789abcdef0123456789abcdef01234567";
            b.DolphinSha1 = "aaaaaaaaaabbbbbbbbbbccccccccccdddddddddd";
            b.DolphinVersion = "2612";
            return b;
        }

        public Player Add(string name)
        {
            return Add(name, -1);
        }

        public Player Add(string name, int lanGroup)
        {
            return Wire(name, Net.CreateNode(lanGroup));
        }

        /// <summary>The same player's app, started again at the same addresses (the old one is dead).</summary>
        public Player Restart(Player old)
        {
            old.Vanished = true;
            Players.Remove(old);
            return Wire(old.Name, Net.Restart(old.Overlay));
        }

        private Player Wire(string name, FakeOverlay overlay)
        {
            Player p = new Player();
            p.Name = name;
            p.Overlay = overlay;
            overlay.Open(new OverlayOptions());
            p.Host = RoomFactory.CreateHost(overlay, Clock, p.Log);
            p.Client = RoomFactory.CreateClient(overlay, Clock, p.Log);
            p.H.Attach(p.Host, overlay, "host");
            p.C.Attach(p.Client, overlay, "client");
            p.Client.JoinCompleted += delegate(JoinFinished f) { lock (p.C.Joins) { p.C.Joins.Add(f); } };
            Players.Add(p);
            return p;
        }

        public void Run(int ms)
        {
            for (int t = 0; t < ms; t += StepMs) Step();
        }

        public bool Until(Func<bool> condition, int maxMs)
        {
            for (int t = 0; t < maxMs; t += StepMs)
            {
                if (condition()) return true;
                Step();
            }
            return condition();
        }

        private void Step()
        {
            Clock.Advance(StepMs);
            Net.Tick();
            for (int i = 0; i < Players.Count; i++)
            {
                Player p = Players[i];
                if (p.Vanished) continue;
                p.Host.Tick();
                p.Client.Tick();
            }
        }

        public RoomCreated Create(Player host)
        {
            return Create(host, new RoomSettings());
        }

        public RoomCreated Create(Player host, RoomSettings settings)
        {
            CreateRoomRequest r = new CreateRoomRequest();
            r.PlayerName = host.Name;
            r.Build = Build();
            r.PublicEndPoint = host.Overlay.PublicEndPoint;
            r.LanEndPoints = new IPEndPoint[] { host.Overlay.LanEndPoint };
            r.Settings = settings;
            return host.Host.Create(r);
        }

        public void Join(Player p, string codeOrInvite)
        {
            Join(p, codeOrInvite, Build());
        }

        public void Join(Player p, string codeOrInvite, BuildFingerprint build)
        {
            JoinTarget target;
            string problem;
            if (!JoinCodes.TryParse(codeOrInvite, out target, out problem)) Check.Fail("the test's code did not parse: " + problem);
            Join(p, target, build);
        }

        public void Join(Player p, JoinTarget target, BuildFingerprint build)
        {
            JoinRequest r = new JoinRequest();
            r.Target = target;
            r.PlayerName = p.Name;
            r.Build = build;
            r.LanEndPoints = new IPEndPoint[] { p.Overlay.LanEndPoint };
            p.Client.Join(r);
        }

        /// <summary>Joins and waits for the answer. Returns the result (never null; fails the test on no result).</summary>
        public JoinFinished JoinAndWait(Player p, string codeOrInvite)
        {
            return JoinAndWait(p, codeOrInvite, Build());
        }

        public JoinFinished JoinAndWait(Player p, string codeOrInvite, BuildFingerprint build)
        {
            int before = p.C.Joins.Count;
            Join(p, codeOrInvite, build);
            Check.True(Until(delegate { return p.C.Joins.Count > before; }, 20000), p.Name + " got an answer to its join");
            return p.C.LastJoin;
        }

        public void ReportAll(GameStage stage)
        {
            for (int i = 0; i < Players.Count; i++)
            {
                Player p = Players[i];
                if (!p.Vanished && p.InRoom) p.Session.ReportLocalStage(stage, stage == GameStage.AskedForAddress ? 1500 : 0);
            }
        }

        /// <summary>
        /// Every game that is still there reaches the link screen, and everybody knows it. That all snapshots agree is
        /// not enough: they do as long as the guests' reports are still on their way to the host.
        /// </summary>
        public void LinkAll(string what)
        {
            ReportAll(GameStage.Linked);
            Check.True(Until(delegate { return EveryoneIs(GameStage.Linked) && Converged(); }, 30000), "everyone is linked, and everyone knows it" + what);
        }

        private bool EveryoneIs(GameStage stage)
        {
            Player host = HostPlayer;
            RoomSnapshot s = host == null ? null : host.Host.Snapshot;
            if (s == null) return false;
            for (int i = 0; i < s.Members.Length; i++) if (s.Members[i].Stage != stage) return false;
            return true;
        }

        public Player HostPlayer
        {
            get
            {
                for (int i = 0; i < Players.Count; i++) if (Players[i].Host.InRoom) return Players[i];
                return null;
            }
        }

        public int LiveGuestsInRoom
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Players.Count; i++) if (!Players[i].Vanished && Players[i].Client.InRoom) n++;
                return n;
            }
        }

        /// <summary>Every guest that is in the room holds exactly the host's latest snapshot, and the host lists exactly those guests.</summary>
        public bool Converged()
        {
            Player host = HostPlayer;
            if (host == null) return false;
            RoomSnapshot hs = host.Host.Snapshot;
            if (hs == null) return false;
            if (hs.Members.Length != 1 + LiveGuestsInRoom) return false;
            string want = Json.Write(hs.ToJson());
            for (int i = 0; i < Players.Count; i++)
            {
                Player p = Players[i];
                if (p.Vanished || !p.Client.InRoom) continue;
                RoomSnapshot s = p.Client.Snapshot;
                if (s == null || s.Revision != hs.Revision) return false;
                if (Json.Write(s.ToJson()) != want) return false;
            }
            return true;
        }

        public void WaitConverged(string what)
        {
            Check.True(Until(Converged, 30000), "everyone has the host's snapshot: " + what);
        }

        /// <summary>Host plus guests, everyone joined by invite, converged and every pair verified.</summary>
        public static World Room(int seed, out RoomCreated created, params string[] names)
        {
            World w = new World(seed);
            Player host = w.Add(names[0]);
            created = w.Create(host);
            for (int i = 1; i < names.Length; i++)
            {
                Player g = w.Add(names[i]);
                JoinFinished f = w.JoinAndWait(g, created.Invite);
                Check.True(f.Joined, names[i] + " joined (" + f.Code + ")");
            }
            w.WaitConverged("after joining");
            Check.True(w.Until(delegate { return w.Converged() && w.HostPlayer.Snap.AllPairsVerified(); }, 20000), "every pair verified");
            return w;
        }

        /// <summary>Everyone's game reaches "waiting"; then the host starts. Returns when everyone got Go.</summary>
        public void StartMatch()
        {
            Player host = HostPlayer;
            ReportAll(GameStage.AskedForAddress);
            Check.True(Until(delegate { return host.Host.WhyNotStart() == null; }, 20000), "start allowed, but: " + host.Host.WhyNotStart());
            int match = host.Snap.Match + 1;
            host.Host.Start();
            Check.Equal(RoomPhase.Linking, host.Snap.Phase, "phase after Start");
            Check.True(Until(delegate
            {
                for (int i = 0; i < Players.Count; i++)
                {
                    Player p = Players[i];
                    if (p.Vanished || !p.InRoom) continue;
                    Recorder r = p.Host.InRoom ? p.H : p.C;
                    if (!r.Gos.Contains(match)) return false;
                }
                return true;
            }, 20000), "everyone got go for match " + match);
        }
    }

    /// <summary>A guest driven by hand, straight on the overlay, for things a real room client would never send.</summary>
    internal sealed class ManualGuest
    {
        public readonly FakeOverlay Overlay;
        public readonly List<JsonObject> Received = new List<JsonObject>();
        public readonly List<JoinResult> Results = new List<JoinResult>();
        public readonly List<string> Lost = new List<string>();
        private readonly World world;

        public ManualGuest(World world)
        {
            this.world = world;
            Overlay = world.Net.CreateNode(-1);
            Overlay.Open(new OverlayOptions());
            Overlay.JoinCompleted += delegate(JoinResult r) { Results.Add(r); };
            Overlay.ControlReceived += delegate(int slot, string json)
            {
                JsonObject o;
                if (Json.TryParseObject(json, out o)) Received.Add(o);
            };
            Overlay.PeerLost += delegate(int slot, string reason) { Lost.Add(slot + ":" + reason); };
        }

        public static string Hello(string name)
        {
            BuildFingerprint b = World.Build();
            return Json.Write(new JsonObject().Set("proto", b.Protocol).Set("app", b.AppVersion).Set("name", name)
                .Set("build", b.BuildToJson()).Set("dolphin", b.DolphinToJson()).Set("lan", new JsonArray()));
        }

        public JoinResult Join(string invite, string helloJson)
        {
            JoinTarget target;
            Check.True(Invite.TryDecode(invite, out target), "invite decodes");
            int before = Results.Count;
            Overlay.BeginJoin(target, helloJson);
            Check.True(world.Until(delegate { return Results.Count > before; }, 20000), "manual join answered");
            JoinResult r = Results[Results.Count - 1];
            if (r.Outcome == JoinOutcome.Joined)
            {
                PeerInfo host = new PeerInfo();
                host.Slot = 0;
                host.Epoch = r.HostEpoch;
                Overlay.SetPeers(new PeerInfo[] { host });
            }
            return r;
        }

        public int Slot { get { return Overlay.MySlot; } }

        public long LatestRev
        {
            get
            {
                long rev = 0;
                for (int i = 0; i < Received.Count; i++)
                {
                    if (Received[i].GetString("t", "") == "room") rev = Math.Max(rev, Received[i].GetLong("rev", 0));
                }
                return rev;
            }
        }

        public JsonObject Last(string type)
        {
            for (int i = Received.Count - 1; i >= 0; i--)
            {
                if (Received[i].GetString("t", "") == type) return Received[i];
            }
            return null;
        }

        public int Count(string type)
        {
            int n = 0;
            for (int i = 0; i < Received.Count; i++) if (Received[i].GetString("t", "") == type) n++;
            return n;
        }

        public void Send(string json)
        {
            Overlay.SendControl(0, json);
        }

        /// <summary>A stats message saying "direct" to each of the given slots.</summary>
        public void SendStats(long seen, string stage, params int[] directTo)
        {
            JsonArray links = new JsonArray();
            for (int i = 0; i < directTo.Length; i++)
            {
                links.Add(new JsonObject().Set("to", directTo[i]).Set("path", "direct").Set("rtt", 20).Set("jitter", 1).Set("loss", 0));
            }
            Send(Json.Write(new JsonObject().Set("t", "stats").Set("seen", seen).Set("stage", stage)
                .Set("wait_ms", 100).Set("speed", -1).Set("links", links)));
        }
    }
}
