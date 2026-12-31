using System;
using System.Collections.Generic;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>
    /// When a match counts as a race, who can end it, how it ends by itself, and what the room sends while
    /// people race. "Racing" is what an app reports once its game is in the online session (somebody has
    /// pressed START in the game); on the "N systems connected" screen a game is only "linked".
    /// </summary>
    internal static class RaceTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("linked_is_not_racing_yet", LinkedIsNotRacing);
            t.Add("one_racing_game_begins_the_race", OneRacingGame);
            t.Add("who_is_not_in_the_race_cannot_end_it", OutsiderLeaves);
            t.Add("leaving_while_linking_only_ends_a_match_of_two", LeaveWhileLinking);
            t.Add("match_ends_when_no_game_is_in_it", MatchOver);
            t.Add("going_back_in_keeps_the_match", GoingBackIn);
            t.Add("racing_snapshots_are_few_and_spread", FewSnapshots);
            t.Add("start_without_a_stuck_player", StuckPlayer);
        }

        private static Player P(World w, string name)
        {
            for (int i = 0; i < w.Players.Count; i++) if (w.Players[i].Name == name) return w.Players[i];
            Check.Fail("no player " + name);
            return null;
        }

        private static RoomNotice Wait(World w, Recorder r, string kind, int slot)
        {
            w.Until(delegate { return r.FindNotice(kind, slot) != null; }, 3000);
            RoomNotice n = r.FindNotice(kind, slot);
            Check.NotNull(n, "notice " + kind);
            return n;
        }

        private static int Lines(MemoryLog log, string text)
        {
            int n = 0;
            string[] lines = log.Snapshot();
            for (int i = 0; i < lines.Length; i++) if (lines[i].IndexOf(text, StringComparison.Ordinal) >= 0) n++;
            return n;
        }

        private static void Report(Player p, GameStage stage)
        {
            p.Session.ReportLocalStage(stage, stage == GameStage.AskedForAddress ? 1500 : 0);
        }

        private static void Racing(World w)
        {
            w.StartMatch();
            w.LinkAll("");
            w.ReportAll(GameStage.Racing);
            Check.True(w.Until(delegate { return w.HostPlayer.Snap.Phase == RoomPhase.Racing && w.Converged(); }, 10000), "racing");
        }

        // ---- when a match counts as a race -------------------------------------------------------------

        private static void LinkedIsNotRacing()
        {
            RoomCreated rc;
            World w = World.Room(61, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            w.StartMatch();
            w.LinkAll("");
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "everyone is on the link screen, but nobody has pressed START");
            Check.Equal(1, Lines(ann.Log, "Match 1: everyone is linked."), "the host's log says so");
            Check.True(w.Until(delegate { return Lines(ben.Log, "Match 1: everyone is linked.") == 1; }, 1000), "a guest's log too");

            // People may sit on that screen for as long as they like: that is not "linking takes long".
            w.Run(Proto.LinkingWarnMs + 5000);
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "still waiting for START");
            Check.Equal(0, ann.H.CountNotices(RoomWords.KindWarning), "no warning while everyone is linked");
            // Somebody goes back out and does not return: now it does take long, a minute from then.
            Report(ben, GameStage.Booted);
            w.Run(Proto.LinkingWarnMs - 2000);
            Check.Equal(0, ann.H.CountNotices(RoomWords.KindWarning), "the minute starts when somebody drops out");
            Check.True(w.Until(delegate { return ann.H.CountNotices(RoomWords.KindWarning) == 1; }, 3000), "then the warning comes");
            Report(ben, GameStage.Linked);
            w.WaitConverged("linked again");
            Check.Equal(1, Lines(ann.Log, "Match 1: everyone is linked."), "logged once per match");

            Report(ann, GameStage.Racing);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "START was pressed: racing");
            w.WaitConverged("racing");
            Check.Equal(RoomPhase.Racing, ben.Client.Snapshot.Phase, "for the guests too");
            Check.Equal(1, Lines(ann.Log, "Match 1: the race has begun."), "host log");
            Check.Equal(1, Lines(ben.Log, "Match 1: the race has begun."), "guest log, same words");
        }

        private static void OneRacingGame()
        {
            RoomCreated rc;
            World w = World.Room(62, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            ManualGuest m = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, m.Join(rc.Invite, ManualGuest.Hello("Manny")).Outcome, "joined");
            w.Run(300);
            PeerInfo host = new PeerInfo();
            host.Slot = 0;
            host.Epoch = 1;
            PeerInfo second = new PeerInfo();
            second.Slot = 1;
            second.Epoch = ann.Snap.Find(1).Epoch;
            second.EndPoints = new System.Net.IPEndPoint[] { ben.Overlay.PublicEndPoint };
            m.Overlay.SetPeers(new PeerInfo[] { host, second });
            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate
            {
                m.SendStats(m.LatestRev, "waiting", 0, 1);
                w.Run(50);
                return ann.Host.WhyNotStart() == null;
            }, 10000), "ready, but: " + ann.Host.WhyNotStart());
            long before = m.LatestRev;
            ann.Host.Start();
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "linking");
            m.Send("{\"t\":\"armed\",\"match\":1}");
            // "racing", said by somebody who does not know about this match yet: from the last one.
            m.SendStats(before, "racing", 0, 1);
            w.Run(300);
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "a stale report does not begin the race");
            // One guest in the session is enough. The host's game may be the one that has just closed.
            Report(ann, GameStage.NotRunning);
            Report(ben, GameStage.Linked);
            w.Run(300);
            m.SendStats(m.LatestRev, "racing", 0, 1);
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Racing; }, 1000), "one racing game: the race is on");
            // "Everyone is linked" is about the link screen. Without it in front of "the race has begun", a log tells
            // that somebody was missing when START was pressed; what the others report later does not change that.
            Report(ann, GameStage.Linked);
            m.SendStats(m.LatestRev, "racing", 0, 1);
            Check.True(w.Until(delegate { RoomSnapshot s = ben.Client.Snapshot; return s.Phase == RoomPhase.Racing && s.Members[0].Stage == GameStage.Linked && s.Members[1].Stage == GameStage.Linked; }, 12000), "Ben's app knows that all three are at the link screen or further");
            Check.Equal(0, Lines(ann.Log, "Match 1: everyone is linked."), "not in the host's log");
            Check.Equal(0, Lines(ben.Log, "Match 1: everyone is linked."), "nor in a guest's");
        }

        // ---- who can end it --------------------------------------------------------------------------------

        private static void OutsiderLeaves()
        {
            RoomCreated rc;
            World w = World.Room(63, out rc, "Ann", "Ben", "Cat", "Dan");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            Player dan = P(w, "Dan");
            w.StartMatch();
            // Dan's game closes while the others look for each other; the host presses START with three.
            Report(dan, GameStage.NotRunning);
            Report(ann, GameStage.Linked);
            Report(ben, GameStage.Linked);
            Report(cat, GameStage.Linked);
            w.Run(500);
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "one is missing");
            Report(ann, GameStage.Racing);
            Report(ben, GameStage.Racing);
            Report(cat, GameStage.Racing);
            w.WaitConverged("three race");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "the three who race make it a race");
            int match = ann.Snap.Match;

            dan.Client.Leave();
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 3 && w.Converged(); }, 5000), "Dan is gone");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "his leaving ends nothing");
            Check.Equal(match, ann.Snap.Match, "the same match");
            Check.Equal(GameStage.Racing, ben.Client.Snapshot.Find(2).Stage, "nobody's stage is forgotten");
            Check.Equal(Texts.Left("Dan"), Wait(w, ben.C, RoomWords.KindLeft, 3).Text, "he was not in the race: just 'left'");

            cat.Overlay.Kill();
            cat.Vanished = true;
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 2; }, Proto.PeerSilenceMs + 1000), "Cat is noticed");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "still racing");
            Check.Equal(Texts.RaceGoesOnLost("Cat"), Wait(w, ben.C, RoomWords.KindLost, 2).Text, "she was in it");
        }

        private static void LeaveWhileLinking()
        {
            RoomCreated rc;
            World w = World.Room(64, out rc, "Ann", "Ben", "Cat", "Dan");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            w.StartMatch();
            w.ReportAll(GameStage.Searching);
            w.Run(300);
            P(w, "Dan").Client.Leave();
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 3 && w.Converged(); }, 5000), "Dan is gone");
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "the other three go on linking");
            Check.Equal(GameStage.Searching, ann.Snap.Find(1).Stage, "stages are kept");
            Check.Equal(Texts.Left("Dan"), Wait(w, ben.C, RoomWords.KindLeft, 3).Text, "what they are told");
            cat.Overlay.Kill();
            cat.Vanished = true;
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 2; }, Proto.PeerSilenceMs + 1000), "Cat is noticed");
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "two can still race");
            Check.Equal(Texts.Lost("Cat"), Wait(w, ben.C, RoomWords.KindLost, 2).Text, "what they are told");
            ben.Client.Leave();
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 1; }, 2000), "Ben is gone");
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "alone: back to the lobby");
            Check.Equal(Texts.LeftDuringMatch("Ben"), Wait(w, ann.H, RoomWords.KindLeft, 1).Text, "and that is said");

            // Somebody who never says "armed" goes: the others are released at once, not after the timeout.
            World w2 = World.Room(65, out rc, "Ann", "Ben");
            Player ann2 = w2.HostPlayer;
            ManualGuest slow = new ManualGuest(w2);
            Check.Equal(JoinOutcome.Joined, slow.Join(rc.Invite, ManualGuest.Hello("Slow")).Outcome, "joined");
            w2.Run(300);
            PeerInfo host = new PeerInfo();
            host.Slot = 0;
            host.Epoch = 1;
            PeerInfo second = new PeerInfo();
            second.Slot = 1;
            second.Epoch = ann2.Snap.Find(1).Epoch;
            second.EndPoints = new System.Net.IPEndPoint[] { P(w2, "Ben").Overlay.PublicEndPoint };
            slow.Overlay.SetPeers(new PeerInfo[] { host, second });
            w2.ReportAll(GameStage.AskedForAddress);
            Check.True(w2.Until(delegate
            {
                slow.SendStats(slow.LatestRev, "waiting", 0, 1);
                w2.Run(50);
                return ann2.Host.WhyNotStart() == null;
            }, 10000), "ready, but: " + ann2.Host.WhyNotStart());
            long t0 = w2.Clock.NowMs;
            ann2.Host.Start();
            w2.Run(200);
            Check.Equal(0, ann2.H.Gos.Count, "one guest has not said armed");
            slow.Send("{\"t\":\"leave\"}");
            Check.True(w2.Until(delegate { return ann2.H.Gos.Count == 1 && P(w2, "Ben").C.Gos.Count == 1; }, 1000), "released without the one who left");
            Check.True(w2.Clock.NowMs - t0 < Proto.ArmTimeoutMs, "before the timeout");
            Check.Equal(RoomPhase.Linking, ann2.Snap.Phase, "the match is on");
        }

        // ---- how it ends by itself ---------------------------------------------------------------------------

        private static void MatchOver()
        {
            RoomCreated rc;
            World w = World.Room(66, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            Racing(w);
            // One of three has nothing to do with it any more: the race goes on.
            Report(cat, GameStage.NotRunning);
            w.Run(20000);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "two still race");
            Report(ben, GameStage.Booted);
            w.Run(20000);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "one still races");
            // The last game leaves the session (the players quit online play in the game, or everybody has the error screen).
            Report(ann, GameStage.Booted);
            w.Run(RoomTimings.MatchOverMs - 300);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "not on the spot");
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Lobby; }, 1000), "then back to the lobby by itself");
            w.WaitConverged("lobby");
            Check.Equal(RoomWords.NobodyRacing, Wait(w, ann.H, RoomWords.KindLobby, -1).Text, "the host is told why");
            Check.Equal(RoomWords.NobodyRacing, Wait(w, ben.C, RoomWords.KindLobby, -1).Text, "the guests too");
            Check.Equal(3, ann.Snap.Members.Length, "nobody was dropped");
            Check.Equal(1, Lines(ann.Log, "Match 1: back in the lobby."), "host log");
            Check.Equal(1, Lines(ben.Log, "Match 1: back in the lobby."), "guest log");
            Check.Equal(Texts.WaitingForGame("Cat"), ann.Host.WhyNotStart(), "everyone has to get ready again");
            w.StartMatch();
            Check.Equal(2, ann.Snap.Match, "and the next match can be started");
        }

        private static void GoingBackIn()
        {
            RoomCreated rc;
            World w = World.Room(67, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            Racing(w);
            // They quit online play in the game and one is quick to choose Online Race again.
            w.ReportAll(GameStage.Booted);
            w.Run(1500);
            Report(ann, GameStage.Searching);
            w.Run(12000);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "somebody is looking for the others: the match goes on");
            Report(ben, GameStage.Searching);
            w.Run(8000);
            Report(ann, GameStage.Linked);
            Report(ben, GameStage.Linked);
            w.Run(90000);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "linked again: no limit");
            Report(ann, GameStage.Racing);
            Report(ben, GameStage.Racing);
            w.Run(1000);
            Check.Equal(1, ann.Snap.Match, "the same match");
            // This time everybody quits and only one goes back in; nobody ever comes.
            w.ReportAll(GameStage.Booted);
            Report(cat, GameStage.Searching);
            w.Run(RoomTimings.MatchOverSearchingMs - 1000);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "it waits a while");
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Lobby; }, 2000), "but not for ever");
            Check.Equal(RoomWords.NobodyRacing, Wait(w, ben.C, RoomWords.KindLobby, -1).Text, "with the reason");
        }

        // ---- what the room sends during a race ----------------------------------------------------------------

        private static void FewSnapshots()
        {
            RoomCreated rc;
            World w = World.Room(68, out rc, "Ann", "Ben", "Cat", "Dee", "Eli", "Fay", "Gus", "Hal");
            Player ann = w.HostPlayer;
            Racing(w);
            w.Run(3000);

            // Every player's numbers change every second, as they do on a real network.
            List<int> sendsPerMs = new List<int>();
            int seenCalls = ann.Overlay.Calls.Count;
            long rev = ann.Snap.Revision;
            int bytes = System.Text.Encoding.UTF8.GetByteCount(Json.Write(ann.Snap.ToJson()));
            for (int ms = 0; ms < 40000; ms++)
            {
                if (ms % 1000 == 0) for (int i = 0; i < w.Players.Count; i++) w.Players[i].Session.ReportLocalGameSpeed(90 + (ms / 1000 + i) % 10);
                w.Run(1);
                sendsPerMs.Add(RoomSends(ann, ref seenCalls));
            }
            long published = ann.Snap.Revision - rev;
            Check.True(published <= 5, "numbers alone: about one snapshot in 10 s while racing (" + published + " in 40 s, " + bytes + " bytes each)");
            Check.True(published >= 3, "but the guests hear from the room often enough (" + published + " in 40 s)");
            Check.True(Worst(sendsPerMs, 10) <= 1, "never two guests' snapshots within 10 ms (" + Worst(sendsPerMs, 10) + ")");
            Check.Equal(0, ann.C.Closes.Count, "nobody gave the host up");
            for (int i = 1; i < w.Players.Count; i++) Check.True(w.Players[i].Client.InRoom, w.Players[i].Name + " is still in");

            // What matters goes out at once, but not as one burst either: 7 guests x 4 datagrams would delay the race.
            Player hal = P(w, "Hal");
            rev = ann.Snap.Revision;
            sendsPerMs.Clear();
            seenCalls = ann.Overlay.Calls.Count;
            Report(hal, GameStage.NotRunning);
            long t0 = w.Clock.NowMs;
            while (w.Clock.NowMs - t0 < 200) { w.Run(1); sendsPerMs.Add(RoomSends(ann, ref seenCalls)); }
            Check.True(ann.Snap.Revision > rev, "a stage change is published although only seconds have passed");
            for (int i = 1; i < w.Players.Count; i++)
            {
                Check.Equal(GameStage.NotRunning, w.Players[i].Client.Snapshot.Find(hal.Client.MySlot).Stage, w.Players[i].Name + " knows within 0.2 s");
            }
            Check.True(Worst(sendsPerMs, 4) <= 1, "spread over a few milliseconds each (" + Worst(sendsPerMs, 4) + ")");

            // A guest that leaves while its snapshot is still waiting is not sent one.
            hal.Client.Leave();
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 7 && w.Converged(); }, 3000), "everybody else has the newest snapshot");

            // Back in the lobby everything is immediate again.
            seenCalls = ann.Overlay.Calls.Count;
            ann.Host.ReturnToLobby();
            Check.Equal(6, RoomSends(ann, ref seenCalls), "the lobby snapshot goes to everybody in the same call");
            w.WaitConverged("lobby");
        }

        private static int RoomSends(Player host, ref int from)
        {
            int n = 0;
            lock (host.Overlay.Calls)
            {
                for (; from < host.Overlay.Calls.Count; from++)
                {
                    string c = host.Overlay.Calls[from];
                    if (c.StartsWith("SendControl ", StringComparison.Ordinal) && c.EndsWith(" room", StringComparison.Ordinal)) n++;
                }
            }
            return n;
        }

        /// <summary>The most sends in any stretch of so many milliseconds.</summary>
        private static int Worst(List<int> perMs, int window)
        {
            int worst = 0, sum = 0;
            for (int i = 0; i < perMs.Count; i++)
            {
                sum += perMs[i];
                if (i >= window) sum -= perMs[i - window];
                worst = Math.Max(worst, sum);
            }
            return worst;
        }

        // ---- a player who is away ---------------------------------------------------------------------------------

        private static void StuckPlayer()
        {
            RoomCreated rc;
            World w = World.Room(69, out rc, "Ann", "Ben", "Cat", "Dan");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            Player dan = P(w, "Dan");
            RoomSettings auto = ann.Snap.Settings.Clone();
            auto.AutoStart = true;
            ann.Host.SetSettings(auto);
            Report(ben, GameStage.AskedForAddress);
            Report(cat, GameStage.AskedForAddress);
            Report(dan, GameStage.Booted);
            w.Run(RoomTimings.StartWithoutAfterMs + 5000);
            Check.Equal(Texts.WaitingForGame("Ann"), ann.Host.WhyNotStart(), "never without the host's own game");

            Report(ann, GameStage.AskedForAddress);
            w.Run(RoomTimings.StartWithoutAfterMs - 1000);
            Check.Equal(Texts.WaitingForOnlineRace("Dan"), ann.Host.WhyNotStart(), "at first everybody is waited for");
            ann.Host.Start();
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "so Start does nothing");
            // Ben falls out and comes back: something is moving, the wait starts again.
            Report(ben, GameStage.Booted);
            w.Run(200);
            Report(ben, GameStage.AskedForAddress);
            w.Run(RoomTimings.StartWithoutAfterMs - 1000);
            Check.NotNull(ann.Host.WhyNotStart(), "still waiting");
            w.Run(1500);
            Check.IsNull(ann.Host.WhyNotStart(), "nothing has moved for a while: the host may start without Dan");
            Check.Equal(Texts.WaitingForOnlineRace("Dan"), ann.Snap.WhyNotStart, "the snapshot still says who is missing");
            Check.Equal(Texts.WaitingForOnlineRace("Dan"), ben.Client.Snapshot.WhyNotStart, "so do the guests'");
            w.Run(10000);
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "it never starts without somebody by itself");

            ann.Host.Start();
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "the host decides");
            Check.Equal(4, ann.Snap.Members.Length, "Dan stays in the room");
            Check.Equal(RoomWords.StartingWithout(new string[] { "Dan" }), Wait(w, dan.C, RoomWords.KindStart, -1).Text, "everybody reads who is missing");
            Check.True(w.Until(delegate { return dan.C.Gos.Count == 1 && ben.C.Gos.Count == 1; }, 5000), "Dan's app is released too: he can still come in before START");
            Report(ann, GameStage.Racing);
            Report(ben, GameStage.Racing);
            Report(cat, GameStage.Racing);
            w.Run(500);
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "the three race");

            // Next match: Dan is there again and nobody is left out.
            ann.Host.ReturnToLobby();
            auto = ann.Snap.Settings.Clone();
            auto.AutoStart = false;
            ann.Host.SetSettings(auto);
            w.Run(300);
            w.StartMatch();
            Check.Equal(RoomWords.MatchStarting, Wait(w, dan.C, RoomWords.KindStart, -1).Text, "everybody is ready");

            // Two people who are ready but cannot reach each other are not "a stuck player": that start would fail.
            World w2 = new World(70);
            Player ann2 = w2.Add("Ann");
            RoomCreated rc2 = w2.Create(ann2);
            Player ben2 = w2.Add("Ben");
            Player cat2 = w2.Add("Cat");
            Player dan2 = w2.Add("Dan");
            w2.Net.SetBlocked(ben2.Overlay, cat2.Overlay, true);
            Check.True(w2.JoinAndWait(ben2, rc2.Invite).Joined, "Ben joins");
            Check.True(w2.JoinAndWait(cat2, rc2.Invite).Joined, "Cat joins");
            Check.True(w2.JoinAndWait(dan2, rc2.Invite).Joined, "Dan joins");
            w2.ReportAll(GameStage.AskedForAddress);
            Report(dan2, GameStage.Booted);
            w2.Run(RoomTimings.StartWithoutAfterMs + 10000);
            Check.Equal(Texts.StillConnecting("Ben", "Cat"), ann2.Host.WhyNotStart(), "still not allowed");
            w2.Net.SetBlocked(ben2.Overlay, cat2.Overlay, false);
            Check.True(w2.Until(delegate { return ann2.Host.WhyNotStart() == null; }, 20000), "allowed once they are connected, but: " + ann2.Host.WhyNotStart());
        }
    }
}
