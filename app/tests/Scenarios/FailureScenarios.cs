using System;
using System.Collections.Generic;

namespace Ddo.Tests
{
    /// <summary>A guest's PC dies mid-race, the host's PC dies mid-race, a guest's PC stops for 1 s, 5 s and 25 s.</summary>
    public static class FailureScenarios
    {
        private static WorldOptions Sim(Scn s, int seedOffset)
        {
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed + seedOffset;
            o.EchoLogs = s.Options.EchoLogs;
            return o;
        }

        /// <summary>Among the given players: frames that never arrived although a later one did (holes in the middle of a stream).</summary>
        private static long Holes(RigStack[] members)
        {
            long holes = 0;
            for (int a = 0; a < members.Length; a++)
            {
                for (int b = 0; b < members.Length; b++)
                {
                    if (a == b) continue;
                    FakePeer p = members[b].Game.Peer(members[a].Game.Slot);
                    if (p != null && p.RaceStreamSeen == members[a].Game.RaceStream) holes += p.RaceData.MissingBelowHighest;
                }
            }
            return holes;
        }

        private static long LongestGapAmong(RigStack[] members)
        {
            long gap = 0;
            for (int a = 0; a < members.Length; a++)
            {
                for (int b = 0; b < members.Length; b++)
                {
                    if (a == b) continue;
                    FakePeer p = members[b].Game.Peer(members[a].Game.Slot);
                    if (p != null) gap = Math.Max(gap, p.RaceData.LongestGapUs);
                }
            }
            return gap;
        }

        private static RigStack[] Without(RigStack[] all, RigStack one)
        {
            List<RigStack> list = new List<RigStack>();
            for (int i = 0; i < all.Length; i++) if (all[i] != one) list.Add(all[i]);
            return list.ToArray();
        }

        // ---- a guest's PC dies ------------------------------------------------------------------------------

        public static void GuestKilled(Scn s)
        {
            int players = Math.Max(3, s.Options.Players);
            using (RigWorld w = new RigWorld(Sim(s, 0)))
            {
                w.Network.SetDefault(NetworkScenarios.Link(20, 0, 0));
                s.Must("room_of_" + players, w.BuildRoom(players, new RoomSettings(), true));
                RigStack host = w.HostStack;
                RoomCreated created = host.Created;
                s.Must("race_started", w.StartRace(0));
                w.Step(3000);
                RigStack[] before = w.InRoom;
                RigStack victim = before[players / 2];
                int seat = victim.Slot;
                string name = victim.Name;
                RigStack[] survivors = Without(before, victim);
                for (int i = 0; i < survivors.Length; i++) survivors[i].ClearNotices();

                long t0 = w.NowUs();
                victim.Kill();
                bool dropped = w.WaitUntil(delegate { RoomSnapshot h = host.Snapshot; return h != null && h.Find(seat) == null; }, Proto.PeerSilenceMs + 6000);
                double took = (w.NowUs() - t0) / 1000.0;
                s.Check("host_notices_the_dead_guest", dropped && took >= 2000 && took <= Proto.PeerSilenceMs + 3000,
                    dropped ? "dropped after " + Num.F1(took) + " ms of silence (rule: " + Proto.PeerSilenceMs + " ms)" : "still listed after " + Num.F1(took) + " ms");
                bool goesOn = w.WaitUntil(delegate
                {
                    for (int i = 0; i < survivors.Length; i++)
                    {
                        RoomSnapshot g = survivors[i].Snapshot;
                        if (g == null || g.Members.Length != players - 1) return false;
                    }
                    return true;
                }, 5000);
                bool racing = host.Snapshot.Phase == RoomPhase.Racing;
                s.Check("everyone_else_races_on", goesOn && racing, w.DescribeRoom(host));
                w.Step(2000);
                s.Check("and_still_does_two_seconds_later", host.Snapshot.Phase == RoomPhase.Racing, w.DescribeRoom(host));
                host.Host.ReturnToLobby();
                bool lobby = w.WaitUntil(delegate
                {
                    for (int i = 0; i < survivors.Length; i++)
                    {
                        RoomSnapshot g = survivors[i].Snapshot;
                        if (g == null || g.Phase != RoomPhase.Lobby || g.Members.Length != players - 1 || !survivors[i].Switch.Barrier.IsHolding) return false;
                    }
                    return true;
                }, 5000);
                s.Check("everyone_else_is_back_in_the_lobby", lobby, w.DescribeRoom(host));
                int told = 0;
                string words = null;
                for (int i = 0; i < survivors.Length; i++)
                {
                    RoomNotice[] n = survivors[i].Notices;
                    for (int k = 0; k < n.Length; k++)
                    {
                        if (n[k].Kind != "lost" || n[k].Slot != seat) continue;
                        told++;
                        words = n[k].Text;
                        break;
                    }
                }
                s.Check("everyone_is_told_who_was_lost", told == survivors.Length && words == Texts.RaceGoesOnLost(name), told + " of " + survivors.Length + " players told: \"" + (words ?? "") + "\"");
                s.Equal("no_holes_between_the_survivors_until_the_stop", 0, Holes(survivors));
                s.Info("while the host waited for the dead guest, the survivors' streams kept flowing: longest gap " + Num.Ms(LongestGapAmong(survivors)) + " ms. The real game would have been stuck for those " + Num.F1(took / 1000.0) + " s: it waits for every console");

                // traffic for the dead seat must stop
                w.Step(500);
                long[] pair = w.Network.GetPairCounters(host.Address, victim.Address);
                long sentBefore = pair[0];
                w.Step(3000);
                pair = w.Network.GetPairCounters(host.Address, victim.Address);
                s.Equal("host_stops_sending_to_the_dead_guest", 0, pair[0] - sentBefore);

                // the room goes on: next match with the survivors, and the seat is free for a newcomer
                RigStack newcomer = w.AddPlayer("Newcomer");
                JoinFinished j = w.Join(newcomer, created.Code, 15000);
                bool joined = j != null && j.Joined && w.WaitUntil(delegate { return w.RoomSettled(host, players); }, 30000);
                s.Check("free_seat_goes_to_a_newcomer", joined && j.Slot == seat, j == null ? "no answer" : (j.Joined ? "seat " + j.Slot + " (the dead guest had " + seat + ")" : j.Code));
                RigStack[] now = w.InRoom;
                for (int i = 0; i < now.Length; i++) if (now[i].Game.State != FakeGameState.Booted) now[i].Game.LeaveOnlineRace();
                w.Step(1500);
                string second = w.StartRace(0);
                s.Check("next_match_starts", second == null, second ?? "match " + host.Snapshot.Match + " with " + w.InRoom.Length + " players");
                if (second == null)
                {
                    w.Step(3000);
                    w.QuietAndDrain(400);
                    RunTotals t = w.CollectRace(w.InRoom);
                    s.Check("next_match_data_complete", t.Sent > 0 && t.Unique == t.Sent && t.Duplicates == 0, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " duplicates=" + t.Duplicates);
                }
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        // ---- the host's PC dies -----------------------------------------------------------------------------

        public static void HostKilled(Scn s)
        {
            int players = Math.Max(3, s.Options.Players);
            using (RigWorld w = new RigWorld(Sim(s, 0)))
            {
                w.Network.SetDefault(NetworkScenarios.Link(20, 0, 0));
                s.Must("room_of_" + players, w.BuildRoom(players, new RoomSettings(), true));
                RigStack host = w.HostStack;
                RoomCreated created = host.Created;
                s.Must("race_started", w.StartRace(0));
                w.Step(3000);
                RigStack[] guests = Without(w.InRoom, host);

                long t0 = w.NowUs();
                host.Kill();
                bool closed = w.WaitUntil(delegate
                {
                    for (int i = 0; i < guests.Length; i++) if (guests[i].InRoom) return false;
                    return true;
                }, Proto.PeerSilenceMs + 6000);
                double took = (w.NowUs() - t0) / 1000.0;
                int told = 0, consolesOff = 0, tablesCleared = 0, closedOnce = 0;
                for (int i = 0; i < guests.Length; i++)
                {
                    RoomClosedInfo info = guests[i].LastClosed;
                    if (info != null && info.Reason == RoomCloseReason.HostLost && info.Text == Texts.ForClose(RoomCloseReason.HostLost)) told++;
                    if (guests[i].Game.State == FakeGameState.Off) consolesOff++;
                    if (guests[i].Switch.SlotTable == null) tablesCleared++;
                    if (guests[i].ClosedCount == 1) closedOnce++;
                }
                s.Check("every_guest_learns_the_host_is_gone", closed && told == guests.Length && closedOnce == guests.Length && took <= Proto.PeerSilenceMs + 3000,
                    told + " of " + guests.Length + " guests told \"" + Texts.ForClose(RoomCloseReason.HostLost) + "\" after " + Num.F1(took) + " ms; told exactly once: " + closedOnce);
                s.Check("games_stopped_and_seats_cleared", consolesOff == guests.Length && tablesCleared == guests.Length, consolesOff + " consoles stopped, " + tablesCleared + " seat tables cleared, of " + guests.Length);

                // the dead room must go quiet
                w.Step(1500);
                long sentBefore = w.Network.SentCount;
                w.Step(4000);
                s.Equal("dead_room_goes_silent", 0, w.Network.SentCount - sentBefore);

                // the old code is dead; the friends make a new room and carry on
                JoinFinished old = w.Join(guests[1], created.Code, 15000);
                s.Check("old_code_no_longer_works", old != null && !old.Joined && old.Code == "noanswer", old == null ? "no result" : (old.Joined ? "joined a dead room" : old.Code));
                RoomCreated fresh = guests[0].CreateRoom(new RoomSettings());
                bool allIn = fresh != null && fresh.Code != null;
                for (int i = 1; allIn && i < guests.Length; i++)
                {
                    JoinFinished j = w.Join(guests[i], fresh.Code, 15000);
                    if (j == null || !j.Joined) allIn = false;
                }
                bool settled = allIn && w.WaitUntil(delegate { return w.RoomSettled(guests[0], guests.Length); }, 30000);
                s.Check("friends_regroup_in_a_new_room", settled && fresh.Code != created.Code, settled ? guests.Length + " players in the new room" : "the new room did not form: " + w.DescribeRoom(guests[0]));
                if (settled)
                {
                    string problem = w.StartRace(0);
                    s.Check("new_room_race_starts", problem == null, problem ?? "racing");
                    if (problem == null)
                    {
                        w.Step(3000);
                        w.QuietAndDrain(400);
                        RunTotals t = w.CollectRace(w.InRoom);
                        s.Check("new_room_data_complete", t.Sent > 0 && t.Unique == t.Sent && t.Duplicates == 0, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " duplicates=" + t.Duplicates);
                    }
                }
                s.CleanWorld(w, new string[] { created.Code, created.Invite, fresh == null ? null : fresh.Code, fresh == null ? null : fresh.Invite });
            }
        }

        // ---- a guest's PC stops for a while -------------------------------------------------------------------

        public static void GuestFreeze(Scn s)
        {
            int players = Math.Max(3, s.Options.Players);
            int[] freezes = new int[] { 1000, 5000, 25000 };
            for (int f = 0; f < freezes.Length; f++)
            {
                int ms = freezes[f];
                string label = "freeze_" + (ms / 1000) + "s";
                using (RigWorld w = new RigWorld(Sim(s, f)))
                {
                    w.Network.SetDefault(NetworkScenarios.Link(20, 0, 0));
                    string problem = w.BuildRoom(players, new RoomSettings(), true);
                    if (problem == null) problem = w.StartRace(0);
                    if (problem != null)
                    {
                        s.Check(label + "_race_started", false, problem);
                        continue;
                    }
                    RigStack host = w.HostStack;
                    RoomCreated created = host.Created;
                    w.Step(3000);
                    RigStack[] all = w.InRoom;
                    RigStack sleeper = all[2];
                    int seat = sleeper.Slot;
                    RigStack[] others = Without(all, sleeper);

                    sleeper.Freeze();
                    w.Step(ms);
                    bool stillListed = host.Snapshot.Find(seat) != null;
                    long heldBack = sleeper.Env.Gate.DroppedWhileFrozen;
                    sleeper.Thaw();

                    if (ms < Proto.PeerSilenceMs)
                    {
                        w.Step(3000);
                        RoomSnapshot hs = host.Snapshot;
                        s.Check(label + "_nobody_is_dropped", stillListed && hs.Members.Length == players && sleeper.InRoom && hs.Phase == RoomPhase.Racing && sleeper.ClosedCount == 0, w.DescribeRoom(host));
                        // the sleeper's stream to the others: one gap about as long as the freeze, then data again
                        long gap = 0, after = 0;
                        for (int i = 0; i < others.Length; i++)
                        {
                            FakePeer p = others[i].Game.Peer(seat);
                            if (p == null) continue;
                            gap = Math.Max(gap, p.RaceData.LongestGapUs);
                            if (p.RaceData.LastArrivalUs > w.NowUs() - 500000) after++;
                        }
                        s.Between(label + "_gap_in_the_sleepers_stream_ms", gap / 1000.0, ms, ms + 1200, "ms");
                        s.Check(label + "_data_flows_again_after_waking", after == others.Length, after + " of " + others.Length + " players hear the sleeper again");
                        s.AtMost(label + "_others_keep_hearing_each_other_gap_ms", LongestGapAmong(others) / 1000, 60, "ms");
                        s.Info(label + ": " + Num.I(heldBack) + " datagrams for the sleeper were lost because its socket buffer was full; in the real game every console would have waited these " + (ms / 1000) + " s (the stall limit is " + Proto.MaxStallMs + " ms)");
                        w.QuietAndDrain(400);
                        // frames the sleeper sent after waking all arrive
                        long holesAfter = 0;
                        for (int a = 0; a < others.Length; a++) for (int b = 0; b < others.Length; b++) if (a != b)
                        {
                            FakePeer p = others[b].Game.Peer(others[a].Game.Slot);
                            if (p != null) holesAfter += p.RaceData.MissingBelowHighest;
                        }
                        s.Equal(label + "_no_holes_between_the_others", 0, holesAfter);
                    }
                    else
                    {
                        bool gone = !stillListed;
                        bool racing = host.Snapshot.Phase == RoomPhase.Racing;
                        bool lobby = w.WaitUntil(delegate
                        {
                            for (int i = 0; i < others.Length; i++)
                            {
                                RoomSnapshot g = others[i].Snapshot;
                                if (g == null || (g.Phase == RoomPhase.Racing) != racing || g.Members.Length != players - 1) return false;
                            }
                            return true;
                        }, 3000);
                        s.Check(label + "_sleeper_was_dropped_and_the_rest_race_on", gone && lobby, "dropped while asleep: " + gone + "; " + w.DescribeRoom(host));
                        long t0 = w.NowUs();
                        bool out1 = w.WaitUntil(delegate { return !sleeper.InRoom; }, Proto.PeerSilenceMs + 5000);
                        RoomClosedInfo info = sleeper.LastClosed;
                        s.Check(label + "_sleeper_learns_it_is_out", out1 && info != null && (info.Reason == RoomCloseReason.HostLost || info.Reason == RoomCloseReason.Dropped) && sleeper.Switch.SlotTable == null,
                            out1 ? "told \"" + (info == null ? "" : info.Text) + "\" " + Num.Ms(w.NowUs() - t0) + " ms after waking" : "still believes it is in the room");
                        // what the woken console sent in the meantime must not have reached anyone
                        long ghost = 0;
                        for (int i = 0; i < others.Length; i++) ghost += others[i].Game.AddressConflicts + others[i].Game.UnexpectedFrames;
                        s.Equal(label + "_nothing_from_the_ghost_reached_a_console", 0, ghost);
                        if (racing)
                        {
                            host.Host.ReturnToLobby();
                            w.Step(500);
                        }
                        JoinFinished j = w.Join(sleeper, created.Code, 15000);
                        bool back = j != null && j.Joined && w.WaitUntil(delegate { return w.RoomSettled(host, players); }, 30000);
                        s.Check(label + "_sleeper_can_rejoin", back, j == null ? "no answer" : (j.Joined ? "back in seat " + j.Slot : j.Code + " / " + j.Text));
                    }
                    string[] faults = RigFaults.Take();
                    s.Check(label + "_no_exceptions_escaped", faults.Length == 0, faults.Length == 0 ? "0" : faults.Length + ", first: " + faults[0]);
                    if (f == freezes.Length - 1) s.CleanWorld(w, Scn.Secrets(created));
                }
            }
        }
    }
}
