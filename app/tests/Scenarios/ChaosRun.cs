using System;
using System.Collections.Generic;

namespace Ddo.Tests
{
    /// <summary>
    /// Randomised join / leave / start / stop / freeze / kill, seeded so a failure can be replayed.
    /// After every step a set of invariants is checked; every 25 steps the room is left alone until
    /// it settles, the players' pictures of it are compared, and a short race is run and counted.
    /// </summary>
    public sealed class ChaosRun
    {
        private const int Pool = 10;
        private static readonly string[] OpNames = new string[]
        {
            "create", "join", "leave", "start", "back_to_lobby", "short_freeze", "long_freeze", "kill_guest",
            "host_leaves", "kill_host", "cancel_join", "console_menu", "begin_race", "nothing"
        };

        private readonly Scn s;
        private readonly Random random;
        private readonly List<string> violations = new List<string>();
        private readonly List<string> secrets = new List<string>();
        private readonly int[] ops = new int[OpNames.Length];
        private readonly Dictionary<RigStack, long> thawAt = new Dictionary<RigStack, long>();
        private readonly Dictionary<string, int> joinAnswers = new Dictionary<string, int>();
        private readonly HashSet<RigStack> joinSeen = new HashSet<RigStack>();
        private RigWorld w;
        private string code;
        private int iteration;
        private int roomsCreated;
        private int racesCounted;
        private int settles;
        private int maxMembers;
        private int names;
        private long invariantChecks;

        public ChaosRun(Scn s)
        {
            this.s = s;
            random = new Random(s.Options.Seed);
        }

        private void Violation(string what)
        {
            if (violations.Count < 50) violations.Add("step " + iteration + ": " + what);
        }

        private RigStack NewPlayer()
        {
            names++;
            return w.AddPlayer("C" + names);
        }

        private List<RigStack> Alive()
        {
            List<RigStack> list = new List<RigStack>();
            RigStack[] all = w.Stacks;
            for (int i = 0; i < all.Length; i++) if (all[i].IsAlive) list.Add(all[i]);
            return list;
        }

        private List<RigStack> Idle()
        {
            List<RigStack> list = new List<RigStack>();
            List<RigStack> alive = Alive();
            for (int i = 0; i < alive.Count; i++)
            {
                if (!alive[i].InRoom && !alive[i].Client.IsJoining && !alive[i].IsFrozen) list.Add(alive[i]);
            }
            return list;
        }

        private List<RigStack> Guests()
        {
            List<RigStack> list = new List<RigStack>();
            List<RigStack> alive = Alive();
            for (int i = 0; i < alive.Count; i++) if (alive[i].InRoom && !alive[i].IsHost) list.Add(alive[i]);
            return list;
        }

        private RigStack Pick(List<RigStack> list)
        {
            return list.Count == 0 ? null : list[random.Next(list.Count)];
        }

        private void NoteJoins()
        {
            RigStack[] all = w.Stacks;
            for (int i = 0; i < all.Length; i++)
            {
                JoinFinished j = all[i].LastJoin;
                if (j == null)
                {
                    joinSeen.Remove(all[i]);
                    continue;
                }
                if (!joinSeen.Add(all[i])) continue;
                string key = j.Joined ? "joined" : (j.Code ?? "?");
                int n;
                joinAnswers.TryGetValue(key, out n);
                joinAnswers[key] = n + 1;
            }
        }

        private void Thaw(bool everyone)
        {
            if (thawAt.Count == 0) return;
            long now = w.Clock.NowMs;
            List<RigStack> due = new List<RigStack>();
            foreach (KeyValuePair<RigStack, long> kv in thawAt) if (everyone || kv.Value <= now) due.Add(kv.Key);
            for (int i = 0; i < due.Count; i++)
            {
                thawAt.Remove(due[i]);
                if (due[i].IsAlive && due[i].IsFrozen) due[i].Thaw();
            }
        }

        private void Do(int op)
        {
            ops[op]++;
            RigStack host = w.HostStack;
            RoomSnapshot snap = host == null ? null : host.Snapshot;
            switch (op)
            {
                case 0: // create
                    {
                        RigStack p = Pick(Idle());
                        if (host != null || p == null) { ops[op]--; return; }
                        RoomSettings settings = new RoomSettings();
                        settings.DuplicateSend = random.Next(2) == 0;
                        int mode = random.Next(10);
                        settings.Barrier = mode < 7 ? BarrierMode.HoldDhcp : (mode < 9 ? BarrierMode.HoldFrames : BarrierMode.Off);
                        RoomCreated c = p.CreateRoom(settings);
                        code = c.Code;
                        secrets.Add(c.Code);
                        secrets.Add(c.Invite);
                        roomsCreated++;
                        return;
                    }
                case 1: // join
                    {
                        RigStack p = Pick(Idle());
                        if (code == null || p == null) { ops[op]--; return; }
                        string problem;
                        joinSeen.Remove(p);
                        if (!p.BeginJoin(code, out problem)) Violation("the room's own code was not accepted as text: " + problem);
                        return;
                    }
                case 2: // leave
                    {
                        RigStack p = Pick(Guests());
                        if (p == null || p.IsFrozen) { ops[op]--; return; }
                        p.Leave();
                        return;
                    }
                case 3: // start
                    {
                        if (host == null || snap == null || snap.Phase != RoomPhase.Lobby || host.IsFrozen) { ops[op]--; return; }
                        RigStack[] m = w.InRoom;
                        for (int i = 0; i < m.Length; i++)
                        {
                            FakeDolphin d = m[i].Game;
                            if (d != null && d.State == FakeGameState.Booted && !m[i].IsFrozen) d.EnterOnlineRace();
                        }
                        w.Step(1200);
                        if (host.Host.WhyNotStart() == null) host.Host.Start();
                        else ops[op]--;
                        return;
                    }
                case 4: // back to lobby
                    {
                        if (host == null || snap == null || snap.Phase == RoomPhase.Lobby || host.IsFrozen) { ops[op]--; return; }
                        host.Host.ReturnToLobby();
                        RigStack[] m = w.InRoom;
                        for (int i = 0; i < m.Length; i++)
                        {
                            FakeDolphin d = m[i].Game;
                            if (d != null && !m[i].IsFrozen) d.LeaveOnlineRace();
                        }
                        return;
                    }
                case 5: // short freeze
                case 6: // long freeze: long enough to be dropped
                    {
                        RigStack[] m = w.InRoom;
                        if (m.Length == 0) { ops[op]--; return; }
                        RigStack p = m[random.Next(m.Length)];
                        if (p.IsFrozen || thawAt.Count >= 2) { ops[op]--; return; }
                        p.Freeze();
                        thawAt[p] = w.Clock.NowMs + (op == 5 ? 200 + random.Next(1500) : 9000 + random.Next(4000));
                        return;
                    }
                case 7: // a guest's PC dies
                    {
                        RigStack p = Pick(Guests());
                        if (p == null) { ops[op]--; return; }
                        thawAt.Remove(p);
                        p.Kill();
                        NewPlayer();
                        return;
                    }
                case 8: // the host closes the room
                    {
                        if (host == null || host.IsFrozen) { ops[op]--; return; }
                        host.Leave();
                        code = null;
                        return;
                    }
                case 9: // the host's PC dies
                    {
                        if (host == null) { ops[op]--; return; }
                        thawAt.Remove(host);
                        host.Kill();
                        code = null;
                        NewPlayer();
                        return;
                    }
                case 10: // cancel a join that is still running
                    {
                        List<RigStack> alive = Alive();
                        for (int i = 0; i < alive.Count; i++)
                        {
                            if (!alive[i].Client.IsJoining) continue;
                            alive[i].Client.CancelJoin();
                            return;
                        }
                        ops[op]--;
                        return;
                    }
                case 11: // somebody wanders through the game's menus
                    {
                        RigStack[] m = w.InRoom;
                        if (m.Length == 0) { ops[op]--; return; }
                        RigStack p = m[random.Next(m.Length)];
                        FakeDolphin d = p.Game;
                        if (d == null || p.IsFrozen) { ops[op]--; return; }
                        if (d.State == FakeGameState.Booted) d.EnterOnlineRace();
                        else if (d.State != FakeGameState.Off) d.LeaveOnlineRace();
                        return;
                    }
                case 12: // the consoles go to race rate
                    {
                        if (snap == null || snap.Phase == RoomPhase.Lobby) { ops[op]--; return; }
                        RigStack[] m = w.InRoom;
                        for (int i = 0; i < m.Length; i++)
                        {
                            FakeDolphin d = m[i].Game;
                            if (d != null && d.State == FakeGameState.Searching && !m[i].IsFrozen) d.BeginRace();
                        }
                        return;
                    }
                default:
                    return;
            }
        }

        private int PickOp()
        {
            if (w.HostStack == null) return random.Next(3) == 0 ? 13 : 0;
            int r = random.Next(100);
            if (r < 30) return 1;
            if (r < 42) return 2;
            if (r < 56) return 3;
            if (r < 64) return 4;
            if (r < 70) return 5;
            if (r < 72) return 6;
            if (r < 76) return 7;
            if (r < 79) return 8;
            if (r < 81) return 9;
            if (r < 84) return 10;
            if (r < 92) return 11;
            if (r < 97) return 12;
            return 13;
        }

        private void CheckAlways()
        {
            invariantChecks++;
            if (RigFaults.Count > 0) Violation("an exception escaped from a package: " + RigFaults.Take()[0]);
            if (w.Network.ForeignCount != 0) Violation("a datagram was sent to an address no player has");
            FakeDolphin[] games = w.Games;
            for (int i = 0; i < games.Length; i++)
            {
                FakeDolphin d = games[i];
                if (d.UnexpectedFrames != 0 || d.AddressConflicts != 0 || d.SpoofedData != 0 || d.ChecksumErrors != 0 || d.DescriptionCorrupt != 0 || d.SawDisconnected)
                {
                    Violation("a console saw something it must never see: unexpected=" + d.UnexpectedFrames + " conflicts=" + d.AddressConflicts + " spoofed=" + d.SpoofedData
                        + " checksums=" + d.ChecksumErrors + " corrupt=" + d.DescriptionCorrupt + " disconnected=" + d.SawDisconnected);
                    break;
                }
            }
            RigStack[] all = w.Stacks;
            for (int i = 0; i < all.Length; i++)
            {
                RigStack p = all[i];
                if (!p.IsAlive || p.IsFrozen) continue;
                SlotTable table = p.Switch.SlotTable;
                if (p.InRoom)
                {
                    if (table == null || table.MySlot != p.Slot) Violation(p.Name + " is in a room but its switch has " + (table == null ? "no seat table" : "seat " + table.MySlot + " instead of " + p.Slot));
                }
                else if (table != null)
                {
                    Violation(p.Name + " is in no room but its switch still has a seat table");
                }
            }
            RigStack host = w.HostStack;
            RoomSnapshot snap = host == null ? null : host.Snapshot;
            if (snap != null)
            {
                if (snap.Members.Length > Proto.MaxPlayers || snap.Members.Length < 1 || snap.Find(Proto.HostSlot) == null) Violation("the host's room has " + snap.Members.Length + " members or no host seat");
                int mask = 0;
                for (int i = 0; i < snap.Members.Length; i++)
                {
                    int bit = 1 << snap.Members[i].Slot;
                    if ((mask & bit) != 0) Violation("seat " + snap.Members[i].Slot + " is taken twice");
                    mask |= bit;
                }
                maxMembers = Math.Max(maxMembers, snap.Members.Length);
            }
        }

        private bool Settled()
        {
            List<RigStack> alive = Alive();
            for (int i = 0; i < alive.Count; i++) if (alive[i].Client.IsJoining) return false;
            RigStack host = w.HostStack;
            if (host == null)
            {
                for (int i = 0; i < alive.Count; i++) if (alive[i].InRoom) return false;
                return true;
            }
            RoomSnapshot hs = host.Snapshot;
            RigStack[] members = w.InRoom;
            if (hs == null || hs.Members.Length != members.Length || !hs.AllPairsVerified()) return false;
            for (int i = 0; i < members.Length; i++)
            {
                RoomMember me = hs.Find(members[i].Slot);
                RoomSnapshot g = members[i].Snapshot;
                SlotTable table = members[i].Switch.SlotTable;
                if (me == null || me.Name != members[i].Name || g == null) return false;
                if (g.MemberMask != hs.MemberMask || g.Phase != hs.Phase || g.Match != hs.Match) return false;
                if (table == null || table.MemberMask != hs.MemberMask) return false;
            }
            return true;
        }

        private string Picture()
        {
            RigStack host = w.HostStack;
            string text = host == null ? "no host; " : "host " + host.Name + ": " + w.DescribeRoom(host) + "; ";
            List<RigStack> alive = Alive();
            for (int i = 0; i < alive.Count; i++)
            {
                RoomSnapshot g = alive[i].Snapshot;
                text += alive[i].Name + (alive[i].InRoom ? "(seat " + alive[i].Slot + ", sees " + (g == null ? 0 : g.Members.Length) + ")" : alive[i].Client.IsJoining ? "(joining)" : "(out)") + " ";
            }
            return text;
        }

        private void Settle()
        {
            settles++;
            Thaw(true);
            if (!w.WaitUntil(Settled, 25000))
            {
                Violation("the room did not settle in 25 s: " + Picture());
                return;
            }
            CheckAlways();
            RigStack host = w.HostStack;
            if (host == null || w.InRoom.Length < 2) return;

            // does the room that came out of all this still carry a race?
            RigStack[] m = w.InRoom;
            if (host.Snapshot.Phase != RoomPhase.Lobby) host.Host.ReturnToLobby();
            for (int i = 0; i < m.Length; i++) m[i].Game.LeaveOnlineRace();
            if (!w.WaitUntil(delegate { return host.Snapshot != null && host.Snapshot.Phase == RoomPhase.Lobby; }, 3000))
            {
                Violation("the room did not go back to the lobby");
                return;
            }
            w.Step(1300);
            string problem = w.StartRace(0);
            if (problem != null)
            {
                Violation("after settling, a race could not be started: " + problem);
                return;
            }
            w.Step(1500);
            m = w.InRoom;
            w.QuietAndDrain(300);
            RunTotals t = w.CollectRace(m);
            if (t.Sent == 0 || t.Unique != t.Sent || t.Duplicates != 0)
            {
                Violation("after settling, race data was not complete: sent=" + t.Sent + " arrived=" + t.Unique + " duplicates=" + t.Duplicates + " players=" + m.Length);
            }
            racesCounted++;
            w.Unquiet();
            host.Host.ReturnToLobby();
            for (int i = 0; i < m.Length; i++) m[i].Game.LeaveOnlineRace();
            w.Step(400);
        }

        public void Go()
        {
            int iterations = s.Options.ChaosOrDefault;
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (w = new RigWorld(o))
            {
                w.Network.SetDefault(NetworkScenarios.Link(15, 5, 0));
                for (int i = 0; i < Pool; i++) NewPlayer();
                for (iteration = 1; iteration <= iterations; iteration++)
                {
                    Thaw(false);
                    try
                    {
                        int op = PickOp();
                        int doneBefore = ops[op];
                        Do(op);
                        if (s.Options.EchoLogs) s.Info("step " + iteration + " at " + w.Clock.NowMs + " ms: " + OpNames[op] + (ops[op] == doneBefore ? " (not possible now)" : "") + " | " + Picture());
                        w.Step(20 + random.Next(600));
                        NoteJoins();
                        CheckAlways();
                        if (iteration % 25 == 0) Settle();
                    }
                    catch (CheckFailedException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        Violation("a package threw " + e.GetType().Name + ": " + e.Message);
                    }
                    if (violations.Count >= 50) break;
                }
                iteration = iterations + 1;
                try { Settle(); }
                catch (Exception e) { Violation("a package threw " + e.GetType().Name + ": " + e.Message); }
                NoteJoins();

                string opText = "";
                for (int i = 0; i < ops.Length; i++) opText += OpNames[i] + "=" + ops[i] + " ";
                string joinText = "";
                foreach (KeyValuePair<string, int> kv in joinAnswers) joinText += kv.Key + "=" + kv.Value + " ";
                s.Info(iterations + " steps with seed " + s.Options.Seed + " on a 15 ms +/-5 ms network; " + Num.I(w.SimSteps / 1000) + " simulated seconds; players created " + names);
                s.Info("what happened: " + opText);
                s.Info("join answers: " + joinText + "; rooms created " + roomsCreated + ", most members at once " + maxMembers + ", settles " + settles + ", races counted " + racesCounted);
                string first = "";
                for (int i = 0; i < violations.Count && i < 3; i++) first += " | " + violations[i];
                s.Check("invariants_held", violations.Count == 0, Num.I(invariantChecks) + " invariant passes, " + violations.Count + " violations" + first);
                if (iterations >= 200)
                {
                    int joined;
                    joinAnswers.TryGetValue("joined", out joined);
                    s.Check("the_run_exercised_the_room", roomsCreated >= 3 && joined >= 20 && racesCounted >= 3 && ops[7] + ops[9] >= 3 && maxMembers >= 4,
                        "rooms " + roomsCreated + ", joins " + joined + ", counted races " + racesCounted + ", PCs killed " + (ops[7] + ops[9]) + ", most members " + maxMembers);
                }
                s.CleanWorld(w, secrets.ToArray());
            }
        }
    }
}
