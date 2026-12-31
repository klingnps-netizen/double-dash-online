using System;
using System.Collections.Generic;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>Random join / leave / vanish / restart / start / lobby sequences with the invariants checked all the way.</summary>
    internal static class FuzzTests
    {
        /// <summary>500 sequences in five parts, so that parts can run at the same time and none takes a minute.</summary>
        public const int Parts = 5;
        public const int SequencesPerPart = 100;

        public static void Register(TestRunner t)
        {
            for (int i = 0; i < Parts; i++)
            {
                int part = i;
                t.Add("fuzz_random_sequences_part_" + (part + 1), delegate { RunPart(part); });
            }
        }

        private sealed class Tally
        {
            public int Ops, Joins, Refused, Leaves, Vanishes, Restarts, Starts, BlockedStarts, Lobbies, HostLeaves, Matches, Races, WentOn, EndedByItself;
            public long HostSnapshots, GuestSnapshots;
        }

        private sealed class Watch
        {
            public int HostChecked;                                   // host snapshots already checked
            public readonly Dictionary<long, string> HostJson = new Dictionary<long, string>();
            public readonly Dictionary<Recorder, int> GuestChecked = new Dictionary<Recorder, int>();
            public readonly Dictionary<int, int> SlotEpoch = new Dictionary<int, int>();
            public int MaxEpoch;
            public int Match;
            public RoomPhase Phase = RoomPhase.Lobby;
            public int Members;
            public int NoticesSeen;
        }

        private static void RunPart(int part)
        {
            Tally tally = new Tally();
            for (int i = part * SequencesPerPart; i < (part + 1) * SequencesPerPart; i++)
            {
                try
                {
                    One(5000 + i, tally);
                }
                catch (CheckFailedException e)
                {
                    throw new CheckFailedException("sequence " + i + " (seed " + (5000 + i) + "): " + e.Message);
                }
            }
            Console.WriteLine("INFO  fuzz: " + SequencesPerPart + " sequences, " + tally.Ops + " steps: " + tally.Joins + " joins (" + tally.Refused + " refused or unanswered), "
                + tally.Leaves + " leaves, " + tally.Vanishes + " silent vanishes, " + tally.Restarts + " restarts, " + tally.Starts + " starts ("
                + tally.BlockedStarts + " more blocked), " + tally.Races + " races (" + tally.WentOn + " times one went on without somebody, " + tally.EndedByItself
                + " ended by themselves), " + tally.Lobbies + " returns to lobby, " + tally.HostLeaves + " host leaves; "
                + tally.HostSnapshots + " host snapshots and " + tally.GuestSnapshots + " guest snapshots checked.");
            Check.True(tally.Joins > 300 && tally.Leaves > 40 && tally.Vanishes > 20 && tally.Starts > 60 && tally.Restarts > 10
                && tally.Races > 60 && tally.WentOn > 10 && tally.EndedByItself > 5, "the random runs did exercise everything");
        }

        private static void One(int seed, Tally tally)
        {
            World w = new World(seed);
            Sequence(seed, w, tally);
            for (int i = 1; i < w.Players.Count; i++)
            {
                List<JoinFinished> joins = w.Players[i].C.Joins;
                for (int k = 0; k < joins.Count; k++) if (!joins[k].Joined) tally.Refused++;
            }
        }

        private static void Sequence(int seed, World w, Tally tally)
        {
            Random rnd = new Random(seed);
            w.StepMs = 1 + rnd.Next(4);
            w.Net.LossPercent = rnd.Next(3) == 0 ? 0 : rnd.Next(9);
            w.Net.MinDelayMs = 1 + rnd.Next(10);
            w.Net.MaxDelayMs = w.Net.MinDelayMs + rnd.Next(60);
            w.Net.ReorderPercent = rnd.Next(25);
            // Now and then the host has neighbours behind its own router, and some pairs only work through the host.
            int hostLan = rnd.Next(3) == 0 ? 1 : -1;
            Player host = w.Add("Host", hostLan);
            RoomSettings settings = new RoomSettings();
            settings.AutoStart = rnd.Next(6) == 0;
            RoomCreated rc = w.Create(host, settings);
            Watch watch = new Watch();
            List<Player> dead = new List<Player>();
            int made = 0;
            int ops = 12 + rnd.Next(25);
            bool hostLeft = false;
            GameStage[] stages = { GameStage.NotRunning, GameStage.Booted, GameStage.AskedForAddress, GameStage.Searching, GameStage.Linked, GameStage.Racing };

            for (int op = 0; op < ops && !hostLeft; op++)
            {
                tally.Ops++;
                int what = rnd.Next(100);
                // Once a match is on, the games move more often than anything else.
                bool match = host.Snap.Phase != RoomPhase.Lobby;
                if (match && rnd.Next(5) < 2) what = 90;
                List<Player> inRoom = new List<Player>();
                List<Player> idle = new List<Player>();
                for (int i = 1; i < w.Players.Count; i++)
                {
                    Player p = w.Players[i];
                    if (p.Vanished) continue;
                    if (p.Client.InRoom) inRoom.Add(p);
                    else if (!p.Client.IsJoining) idle.Add(p);
                }

                if (what < 34)
                {
                    // Someone joins: a new app, or one that is sitting idle. Same name now and then.
                    Player p;
                    if (idle.Count > 0 && rnd.Next(2) == 0) p = idle[rnd.Next(idle.Count)];
                    else if (made < 14)
                    {
                        int lan = rnd.Next(4) == 0 ? (hostLan >= 0 && rnd.Next(2) == 0 ? hostLan : 2) : -1;
                        p = w.Add(rnd.Next(4) == 0 ? "Twin" : "G" + made, lan);
                        made++;
                        if (rnd.Next(5) == 0 && w.Players.Count > 2)
                        {
                            Player other = w.Players[1 + rnd.Next(w.Players.Count - 2)];
                            w.Net.SetNoDirect(p.Overlay, other.Overlay, true);
                        }
                    }
                    else p = null;
                    if (p != null)
                    {
                        tally.Joins++;
                        w.Join(p, rnd.Next(2) == 0 ? rc.Code : rc.Invite);
                        if (rnd.Next(4) == 0) { w.Run(rnd.Next(40)); p.Client.CancelJoin(); }
                    }
                }
                else if (what < 46)
                {
                    if (inRoom.Count > 0)
                    {
                        Player p = inRoom[rnd.Next(inRoom.Count)];
                        int closes = p.C.Closes.Count;
                        p.Client.Leave();
                        Check.Equal(closes + 1, p.C.Closes.Count, "Leave raises Closed once");
                        Check.Equal(RoomCloseReason.YouLeft, p.C.LastClose.Reason, "with 'you left'");
                        tally.Leaves++;
                    }
                }
                else if (what < 54)
                {
                    if (inRoom.Count > 0)
                    {
                        Player p = inRoom[rnd.Next(inRoom.Count)];
                        p.Overlay.Kill();
                        p.Vanished = true;
                        dead.Add(p);
                        tally.Vanishes++;
                    }
                }
                else if (what < 60)
                {
                    if (dead.Count > 0)
                    {
                        Player old = dead[rnd.Next(dead.Count)];
                        dead.Remove(old);
                        Player again = w.Restart(old);
                        w.Join(again, rc.Invite);
                        tally.Restarts++;
                        tally.Joins++;
                    }
                }
                else if (what < 78)
                {
                    // Everyone gets ready (mostly), then the host presses Start.
                    if (rnd.Next(5) != 0)
                    {
                        w.ReportAll(GameStage.AskedForAddress);
                        w.Run(50 + rnd.Next(2500));
                    }
                    string why = host.Host.WhyNotStart();
                    RoomSnapshot before = host.Snap;
                    host.Host.Start();
                    RoomSnapshot after = host.Snap;
                    if (why == null)
                    {
                        Check.Equal(RoomPhase.Linking, after.Phase, "Start with nothing in the way starts");
                        Check.Equal(before.Match + 1, after.Match, "and uses the next match number");
                        tally.Starts++;
                    }
                    else
                    {
                        Check.Equal(before.Phase, after.Phase, "Start is ignored while: " + why);
                        Check.Equal(before.Match, after.Match, "and uses no match number");
                        tally.BlockedStarts++;
                    }
                }
                else if (what < 86)
                {
                    if (host.Snap.Phase != RoomPhase.Lobby) tally.Lobbies++;
                    host.Host.ReturnToLobby();
                    Check.Equal(RoomPhase.Lobby, host.Snap.Phase, "ReturnToLobby");
                }
                else if (what < 94)
                {
                    // Games move on: all of them the same way (linked, START pressed, everybody quit) or each on its own.
                    int together = match ? rnd.Next(6) : 5;
                    GameStage same = together == 0 ? GameStage.Linked : (together == 1 ? GameStage.Booted : GameStage.Racing);
                    for (int i = 0; i < w.Players.Count; i++)
                    {
                        Player p = w.Players[i];
                        if (p.Vanished || !p.InRoom) continue;
                        if (together >= 4)
                        {
                            if (rnd.Next(3) == 0) continue;
                            same = rnd.Next(3) == 0 ? stages[rnd.Next(stages.Length)] : GameStage.Linked;
                        }
                        p.Session.ReportLocalStage(same, rnd.Next(4000));
                        p.Session.ReportLocalGameSpeed(80 + rnd.Next(21));
                    }
                    if (together == 1) w.Run(1000 + rnd.Next(4000));
                }
                else if (what < 98)
                {
                    RoomSettings s = host.Snap.Settings.Clone();
                    s.DuplicateSend = rnd.Next(2) == 0;
                    s.Barrier = rnd.Next(4) == 0 ? BarrierMode.Off : BarrierMode.HoldDhcp;
                    s.InputDelayFrames = 2 + rnd.Next(3);
                    host.Host.SetSettings(s);
                }
                else if (rnd.Next(3) == 0)
                {
                    host.Host.Leave();
                    hostLeft = true;
                    tally.HostLeaves++;
                }
                w.Run(rnd.Next(4) == 0 ? rnd.Next(9000) : rnd.Next(400));
                Inspect(w, host, watch, tally);
            }

            // Settle: the network gets quiet, everything that is still alive must end up agreeing.
            w.Net.LossPercent = 0;
            if (hostLeft)
            {
                Check.False(host.Host.InRoom, "the host is out");
                Check.True(w.Until(delegate
                {
                    for (int i = 1; i < w.Players.Count; i++)
                    {
                        Player p = w.Players[i];
                        if (!p.Vanished && (p.Client.InRoom || p.Client.IsJoining)) return false;
                    }
                    return true;
                }, 40000), "after the host left, every guest ends up out of the room");
                for (int i = 1; i < w.Players.Count; i++)
                {
                    Player p = w.Players[i];
                    if (p.Vanished || p.C.Closes.Count == 0) continue;
                    RoomCloseReason r = p.C.LastClose.Reason;
                    Check.True(r == RoomCloseReason.HostClosed || r == RoomCloseReason.HostLost || r == RoomCloseReason.YouLeft || r == RoomCloseReason.Dropped,
                        "a sensible reason for the end");
                }
                Inspect(w, host, watch, tally);
                return;
            }

            host.Host.ReturnToLobby();
            Check.True(w.Until(delegate
            {
                for (int i = 1; i < w.Players.Count; i++)
                {
                    if (!w.Players[i].Vanished && w.Players[i].Client.IsJoining) return false;
                }
                return w.Converged();
            }, 60000), "everyone who is still there ends up with the host's snapshot" + Describe(w, host));
            Inspect(w, host, watch, tally);

            RoomSnapshot hs = host.Snap;
            int slots = 0;
            for (int i = 1; i < w.Players.Count; i++)
            {
                Player p = w.Players[i];
                if (p.Vanished) continue;
                if (!p.Client.InRoom)
                {
                    Check.Equal(-1, p.Client.MySlot, "out of the room: no slot");
                    Check.IsNull(p.Client.Snapshot, "out of the room: no snapshot");
                    continue;
                }
                int slot = p.Client.MySlot;
                Check.True(slot >= 1 && slot <= 7, "guest slot range");
                Check.True((slots & (1 << slot)) == 0, "two apps hold slot " + slot);
                slots |= 1 << slot;
                RoomMember m = hs.Find(slot);
                Check.NotNull(m, "the host lists that slot");
                Check.Equal(slot, p.Client.Snapshot.MySlot, "MySlot in the guest's snapshot");
                Check.False(p.Client.Snapshot.IAmHost, "guest is not host");
                Check.Equal(slot, p.Overlay.MySlot, "the overlay agrees about the slot");
                Check.Equal(m.Epoch, p.Overlay.MyEpoch, "and about the epoch");
            }
            Check.Equal(hs.MemberMask, slots | 1, "the host's members are exactly the apps that are in");

            // The room still works: if two or more are left, a match can be started and reaches racing.
            if (hs.Members.Length >= 2)
            {
                RoomSettings calm = new RoomSettings();
                host.Host.SetSettings(calm);
                Check.True(w.Until(delegate { return w.Converged() && host.Snap.AllPairsVerified(); }, 30000), "every pair is verified again" + Describe(w, host));
                w.StartMatch();
                w.LinkAll(Describe(w, host));
                Check.Equal(RoomPhase.Linking, host.Snap.Phase, "linked is not racing yet");
                w.ReportAll(GameStage.Racing);
                Check.True(w.Until(delegate { return host.Snap.Phase == RoomPhase.Racing && w.Converged(); }, 20000), "a match still reaches racing" + Describe(w, host));
                tally.Matches++;
                Inspect(w, host, watch, tally);
            }
        }

        private static int Ended(Recorder host, Watch watch)
        {
            int n = 0;
            lock (host.Notices)
            {
                for (; watch.NoticesSeen < host.Notices.Count; watch.NoticesSeen++) if (host.Notices[watch.NoticesSeen].Text == RoomWords.NobodyRacing) n++;
            }
            return n;
        }

        private static string Describe(World w, Player host)
        {
            RoomSnapshot s = host.Snap;
            if (s == null) return " [host has no snapshot]";
            string text = " [host rev " + s.Revision + " " + s.Phase + " members " + s.Members.Length + " why: " + (host.Host.WhyNotStart() ?? "-") + ";";
            for (int i = 1; i < w.Players.Count; i++)
            {
                Player p = w.Players[i];
                text += " " + i + ":" + (p.Vanished ? "dead" : (p.Client.InRoom ? "slot" + p.Client.MySlot + "@rev" + p.Client.Snapshot.Revision : (p.Client.IsJoining ? "joining" : "out")));
            }
            return text + "]";
        }

        /// <summary>The invariants. Looks only at what was raised since the last look.</summary>
        private static void Inspect(World w, Player host, Watch watch, Tally tally)
        {
            // 1. Every snapshot the host ever raised.
            List<RoomSnapshot> hs = host.H.Snapshots;
            for (int i = watch.HostChecked; i < hs.Count; i++)
            {
                RoomSnapshot s = hs[i];
                RoomTests.Sane(s, "host snapshot " + s.Revision);
                Check.Equal((long)(i + 1), s.Revision, "host revisions are 1, 2, 3, ...");
                Check.True(s.IAmHost && s.MySlot == 0, "the host's own view");
                // Slots keep their epoch while held; a newcomer always has an epoch never seen before.
                Dictionary<int, int> now = new Dictionary<int, int>();
                for (int k = 0; k < s.Members.Length; k++)
                {
                    RoomMember m = s.Members[k];
                    now[m.Slot] = m.Epoch;
                    int had;
                    if (watch.SlotEpoch.TryGetValue(m.Slot, out had) && had == m.Epoch) continue;
                    Check.True(m.Epoch > watch.MaxEpoch, "a new member's epoch (" + m.Epoch + ") is higher than every earlier one (" + watch.MaxEpoch + ")");
                    watch.MaxEpoch = m.Epoch;
                }
                watch.SlotEpoch.Clear();
                foreach (KeyValuePair<int, int> kv in now) watch.SlotEpoch[kv.Key] = kv.Value;
                // Phases and match numbers.
                Check.True(s.Match == watch.Match || s.Match == watch.Match + 1, "match numbers go up one at a time");
                if (s.Match == watch.Match + 1) Check.Equal(RoomPhase.Linking, s.Phase, "a new match number arrives with linking");
                if (s.Phase == RoomPhase.Racing) Check.True(watch.Phase != RoomPhase.Lobby && s.Match == watch.Match, "racing only follows linking of the same match");
                if (s.Phase == RoomPhase.Linking && watch.Phase != RoomPhase.Linking) Check.Equal(watch.Match + 1, s.Match, "linking starts with a new match number");
                if (s.Phase != RoomPhase.Lobby && watch.Phase == RoomPhase.Lobby) Check.True(s.Members.Length >= 2, "no match with one player");
                if (s.Phase == RoomPhase.Linking) Check.True(s.Members.Length >= 2, "nobody links alone");
                if (s.Phase == RoomPhase.Racing && watch.Phase == RoomPhase.Linking)
                {
                    bool somebody = false;
                    for (int k = 0; k < s.Members.Length; k++) if (s.Members[k].Stage == GameStage.Racing) somebody = true;
                    Check.True(somebody, "a race begins when a game is in it");
                    tally.Races++;
                }
                if (s.Phase == RoomPhase.Racing && watch.Phase == RoomPhase.Racing && s.Members.Length < watch.Members) tally.WentOn++;
                watch.Members = s.Members.Length;
                watch.Match = s.Match;
                watch.Phase = s.Phase;
                watch.HostJson[s.Revision] = Json.Write(s.ToJson());
                tally.HostSnapshots++;
            }
            watch.HostChecked = hs.Count;

            tally.EndedByItself += Ended(host.H, watch);

            // 2. The host's Go events.
            for (int i = 0; i < host.H.Gos.Count; i++)
            {
                Check.True(host.H.Gos[i] >= 1 && host.H.Gos[i] <= watch.Match, "host Go is for a match that exists");
                if (i > 0) Check.True(host.H.Gos[i] > host.H.Gos[i - 1], "host Go: once per match, in order");
            }

            // 3. Every snapshot every guest ever raised is, word for word, one the host published.
            for (int p = 1; p < w.Players.Count; p++)
            {
                Recorder r = w.Players[p].C;
                int done;
                watch.GuestChecked.TryGetValue(r, out done);
                for (int i = done; i < r.Snapshots.Count; i++)
                {
                    RoomSnapshot s = r.Snapshots[i];
                    Check.False(s.IAmHost, "a guest's snapshot never says 'I am host'");
                    if (s.Revision == 0)
                    {
                        Check.Equal(2, s.Members.Length, "the stand-in snapshot holds the host and me");
                        continue;
                    }
                    // Revisions restart only across a new join, and that always begins with a stand-in (revision 0).
                    if (i > 0 && r.Snapshots[i - 1].Revision != 0) Check.True(s.Revision > r.Snapshots[i - 1].Revision, "a guest's revisions only go up");
                    string want;
                    Check.True(watch.HostJson.TryGetValue(s.Revision, out want), "a guest holds revision " + s.Revision + " which the host never published");
                    Check.Equal(want, Json.Write(s.ToJson()), "guest snapshot " + s.Revision + " equals the host's");
                    Check.NotNull(s.Me, "a guest's snapshot always lists the guest itself");
                    tally.GuestSnapshots++;
                }
                watch.GuestChecked[r] = r.Snapshots.Count;
                for (int i = 0; i < r.Gos.Count; i++)
                {
                    Check.True(r.Gos[i] >= 1 && r.Gos[i] <= watch.Match, "guest Go is for a match that exists");
                    if (i > 0) Check.True(r.Gos[i] > r.Gos[i - 1], "guest Go: once per match, in order");
                }
            }
        }
    }
}
