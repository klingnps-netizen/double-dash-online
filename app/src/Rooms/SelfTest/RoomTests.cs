using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>Host and guests in one process, through the fake overlay.</summary>
    internal static class RoomTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("host_creates_room", HostCreatesRoom);
            t.Add("eight_players_with_loss_and_reordering", EightPlayers);
            t.Add("refuse_version", RefuseVersion);
            t.Add("a_race_goes_on_without_a_player", RaceGoesOn);
            t.Add("new_button_delay_needs_new_games", NewDelay);
            t.Add("refuse_build_names_what_differs", RefuseBuild);
            t.Add("refuse_full", RefuseFull);
            t.Add("refuse_closed_then_reopened", RefuseClosed);
            t.Add("refuse_badcode_and_overlay_rate", RefuseBadCode);
            t.Add("refuse_rate_per_address", RefuseRate);
            t.Add("refuse_unreadable_hello", RefuseUnreadableHello);
            t.Add("join_no_answer_and_cancel", JoinNoAnswerAndCancel);
            t.Add("join_backstop_when_overlay_never_answers", JoinBackstop);
            t.Add("join_by_code_behind_same_router", JoinSameRouter);
            t.Add("worst_case_snapshot_fits_one_message", WorstCaseSnapshot);
            t.Add("duplicate_and_unsafe_names", DuplicateNames);
            t.Add("different_dolphin_warns_and_can_block", DifferentDolphin);
            t.Add("why_not_start_every_reason", WhyNotStartReasons);
            t.Add("start_armed_go_and_arm_timeout", ArmAndGo);
            t.Add("stale_stage_reports_cannot_start", StaleStage);
            t.Add("stale_link_reports_cannot_verify", StaleLinks);
            t.Add("garbage_from_a_guest_is_ignored", GarbageFromGuest);
            t.Add("quiet_member_is_dropped", QuietMember);
            t.Add("guest_leaves_in_each_phase", GuestLeaves);
            t.Add("host_leaves_in_each_phase", HostLeaves);
            t.Add("guest_vanishes_silently", GuestVanishes);
            t.Add("host_vanishes_silently", HostVanishes);
            t.Add("rejoin_after_drop", RejoinAfterDrop);
            t.Add("rejoin_before_the_host_noticed", RejoinEarly);
            t.Add("linking_slow_warning_once", LinkingSlow);
            t.Add("auto_start", AutoStart);
            t.Add("settings_travel_in_snapshot", Settings);
            t.Add("number_changes_once_a_second", NumbersRateLimit);
            t.Add("snapshot_before_overlay_calls", Ordering);
            t.Add("idle_object_on_shared_overlay_stays_quiet", SharedOverlay);
            t.Add("guest_against_a_broken_host", BrokenHost);
            t.Add("logs_have_no_names_addresses_or_codes", Logs);
            t.Add("threads_smoke", Threads);
        }

        private static Player P(World w, string name)
        {
            for (int i = w.Players.Count - 1; i >= 0; i--) if (w.Players[i].Name == name) return w.Players[i];
            Check.Fail("no player " + name);
            return null;
        }

        /// <summary>After StartMatch: every game links up, then somebody presses START in the game.</summary>
        private static void Race(World w)
        {
            w.LinkAll("");
            Check.Equal(RoomPhase.Linking, w.HostPlayer.Snap.Phase, "linked is not racing yet");
            w.ReportAll(GameStage.Racing);
            Check.True(w.Until(delegate { return w.HostPlayer.Snap.Phase == RoomPhase.Racing && w.Converged(); }, 10000), "racing");
        }

        /// <summary>A notice travels just behind the snapshot it belongs to: wait for it rather than expect it at once.</summary>
        private static RoomNotice Notice(World w, Recorder r, string kind, int slot)
        {
            w.Until(delegate { return r.FindNotice(kind, slot) != null; }, 3000);
            return r.FindNotice(kind, slot);
        }

        internal static void Sane(RoomSnapshot s, string what)
        {
            Check.NotNull(s, what + ": snapshot");
            Check.True(s.Members.Length >= 1 && s.Members.Length <= Proto.MaxPlayers, what + ": member count");
            Check.Equal(0, s.Members[0].Slot, what + ": the host is slot 0 and first");
            int slots = 0;
            HashSet<int> epochs = new HashSet<int>();
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < s.Members.Length; i++)
            {
                RoomMember m = s.Members[i];
                Check.True(SlotAddress.IsValidSlot(m.Slot), what + ": slot range");
                Check.True((slots & (1 << m.Slot)) == 0, what + ": duplicate slot " + m.Slot);
                slots |= 1 << m.Slot;
                if (i > 0) Check.True(m.Slot > s.Members[i - 1].Slot, what + ": ordered by slot");
                Check.True(epochs.Add(m.Epoch), what + ": duplicate epoch " + m.Epoch);
                Check.True(names.Add(m.Name), what + ": duplicate name");
                Check.True(m.Name.Length >= 1 && m.Name.Length <= Proto.MaxNameLength, what + ": name length");
                Check.Equal(s.Members.Length - 1, m.Links.Length, what + ": one link report per other member");
            }
            Check.Equal(1, s.Find(0).Epoch, what + ": the host's epoch is 1");
            if (s.Phase != RoomPhase.Lobby) Check.IsNull(s.WhyNotStart, what + ": no start reason while a match runs");
        }

        // ---------------------------------------------------------------------------------------------

        private static void HostCreatesRoom()
        {
            World w = new World(1);
            Player ann = w.Add("Ann");
            RoomCreated rc = w.Create(ann);
            Check.NotNull(rc.Code, "a code for an internet endpoint");
            Check.Equal(14, rc.Code.Length, "code shown as ABCD-EFGH-JKMN");
            Check.True(rc.Invite.StartsWith("DDO1:", StringComparison.Ordinal), "invite");
            JoinTarget t;
            Check.True(RoomCode.TryDecode(rc.Code, out t), "the code decodes");
            Check.Equal(rc.RoomBits, t.RoomBits, "room bits in the code");
            Check.True(t.EndPoints[0].Equals(ann.Overlay.PublicEndPoint), "the code holds the host's internet endpoint");
            Check.True(Invite.TryDecode(rc.Invite, out t), "the invite decodes");
            Check.Equal(2, t.EndPoints.Length, "invite: internet and home-network endpoint");

            Check.True(ann.Host.InRoom, "in room");
            Check.True(ann.Host.IsHost, "is host");
            Check.Equal(0, ann.Host.MySlot, "slot 0");
            RoomSnapshot s = ann.Host.Snapshot;
            Sane(s, "first snapshot");
            Check.Equal(1L, s.Revision, "revision 1");
            Check.Equal(1, s.Members.Length, "alone");
            Check.Equal("Ann", s.Members[0].Name, "name");
            Check.Equal(RoomPhase.Lobby, s.Phase, "lobby");
            Check.Equal(0, s.Match, "match 0");
            Check.Equal(rc.Code, s.Code, "code in the snapshot");
            Check.Equal(0, s.MySlot, "my slot");
            Check.True(s.IAmHost, "I am host");
            Check.Equal(Texts.WaitingForFriend, s.WhyNotStart, "why not start");
            Check.Equal(Texts.WaitingForFriend, ann.Host.WhyNotStart(), "WhyNotStart()");
            Check.Equal(1, ann.H.Snapshots.Count, "one SnapshotChanged");
            Check.True(ann.Overlay.IsHosting, "overlay is hosting");

            JsonObject a = Json.ParseObject(ann.Overlay.Announcement);
            Check.Equal("Ann", a.GetString("name", null), "announcement name");
            Check.Equal(1, a.GetInt("players", 0), "announcement players");
            Check.Equal(8, a.GetInt("max", 0), "announcement max");
            Check.Equal("lobby", a.GetString("phase", null), "announcement phase");
            Check.Equal(rc.RoomBits, a.GetInt("bits", -1), "announcement bits");
            Check.Equal(47820, a.GetInt("port", 0), "announcement port");
            Check.Equal("1.0.0", a.GetString("patch", null), "announcement patch");

            ann.Host.Start();
            Check.Equal(RoomPhase.Lobby, ann.Host.Snapshot.Phase, "Start alone does nothing");
            Check.Equal(0, ann.Host.Snapshot.Match, "match still 0");
            Check.Throws<InvalidOperationException>(delegate { w.Create(ann); }, "second Create");
            Check.Throws<InvalidOperationException>(delegate { w.Join(ann, rc.Invite); }, "joining while hosting");
            Check.Throws<ArgumentNullException>(delegate { ann.Host.Create(null); }, "null request");

            // No internet endpoint that fits a code -> invite only.
            IPEndPoint[] noCode = new IPEndPoint[]
            {
                new IPEndPoint(IPAddress.Parse("192.168.1.5"), 47820),     // a home-network address is not an internet endpoint
                new IPEndPoint(IPAddress.Parse("203.0.113.77"), 51234),    // the router changed the port
                new IPEndPoint(IPAddress.Parse("100.64.3.3"), 47820),      // carrier NAT
                null
            };
            for (int i = 0; i < noCode.Length; i++)
            {
                World w2 = new World(2 + i);
                Player h = w2.Add("Host");
                CreateRoomRequest r = new CreateRoomRequest();
                r.PlayerName = "Host";
                r.Build = World.Build();
                r.PublicEndPoint = noCode[i];
                r.LanEndPoints = new IPEndPoint[] { h.Overlay.LanEndPoint };
                RoomCreated c = h.Host.Create(r);
                Check.IsNull(c.Code, "no code in case " + i);
                Check.NotNull(c.Invite, "an invite always");
                Check.Equal("", h.Host.Snapshot.Code, "snapshot code empty in case " + i);
                Check.True(JoinCodes.TryParse(c.Invite, out t, out a_problem), "invite parses in case " + i);
                Check.True(JoinCodes.HasHomeNetworkEndPoint(t), "invite has the home-network endpoint in case " + i);
            }

            World w3 = new World(9);
            Player closed = w3.Add("Shut");
            closed.Overlay.Close();
            Check.Throws<InvalidOperationException>(delegate { w3.Create(closed); }, "overlay not open");
        }

        private static string a_problem;

        private static void EightPlayers()
        {
            World w = new World(7);
            w.Net.LossPercent = 10;
            w.Net.MinDelayMs = 5;
            w.Net.MaxDelayMs = 60;
            w.Net.ReorderPercent = 20;
            Player host = w.Add("Ann");
            RoomCreated rc = w.Create(host);
            string[] names = { "Ben", "Cat", "Dee", "Eli", "Fay", "Gus", "Hal" };
            List<Player> guests = new List<Player>();
            for (int i = 0; i < names.Length; i++)
            {
                Player g = w.Add(names[i]);
                guests.Add(g);
                w.Join(g, i % 2 == 0 ? rc.Code : rc.Invite);
                w.Run(40);
            }
            Check.True(w.Until(delegate { return w.LiveGuestsInRoom == 7; }, 40000), "all seven joined despite loss");
            Check.True(w.Net.LostCount > 0, "datagrams really were lost (" + w.Net.LostCount + ")");
            Check.True(w.Until(delegate { return w.Converged() && host.Snap.AllPairsVerified(); }, 40000), "snapshots agree and all 28 pairs are verified");

            RoomSnapshot s = host.Snap;
            Sane(s, "full room");
            Check.Equal(8, s.Members.Length, "eight members");
            Check.Equal(0xFF, s.MemberMask, "slots 0-7");
            for (int i = 0; i < guests.Count; i++)
            {
                Player g = guests[i];
                Check.True(g.C.LastJoin.Joined, g.Name + " joined");
                int slot = g.Client.MySlot;
                Check.True(slot >= 1 && slot <= 7, g.Name + " has a guest slot");
                Check.Equal(slot, g.C.LastJoin.Slot, "slot in the join result");
                Check.Equal(g.Name, s.Find(slot).Name, "name at its slot");
                Check.Equal(slot, g.Client.Snapshot.MySlot, "MySlot in its snapshot");
                Check.Equal(SlotAddress.IpText(slot), "10.77.1." + (slot + 1), "slot address table");
                Check.False(g.Client.IsHost, "guest is not host");
                Sane(g.Client.Snapshot, g.Name);
            }
            Check.Equal(Texts.WaitingForGame("Ann"), host.Host.WhyNotStart(), "everyone idle: the host's game first");

            w.ReportAll(GameStage.Booted);
            Check.True(w.Until(delegate { return host.Host.WhyNotStart() == Texts.WaitingForOnlineRace("Ann"); }, 20000), "booted: waiting for Online Race");
            w.StartMatch();
            Check.Equal(1, host.Snap.Match, "match 1");
            for (int i = 0; i < w.Players.Count; i++)
            {
                Check.Equal(1, w.Players[i].Overlay.Match, w.Players[i].Name + ": overlay told the match number");
            }
            Check.Equal(1, host.H.Gos.Count, "host: one Go");
            w.WaitConverged("linking");
            Check.Equal(RoomPhase.Linking, guests[3].Client.Snapshot.Phase, "guests see linking");
            Check.IsNull(guests[3].Client.Snapshot.WhyNotStart, "no reason while linking");

            w.LinkAll("");
            Check.Equal(RoomPhase.Linking, host.Snap.Phase, "linked: waiting for START");
            w.ReportAll(GameStage.Racing);
            Check.True(w.Until(delegate { return host.Snap.Phase == RoomPhase.Racing && w.Converged(); }, 20000), "racing once the games are in the session");

            host.Host.ReturnToLobby();
            w.WaitConverged("back in the lobby");
            Check.Equal(RoomPhase.Lobby, guests[6].Client.Snapshot.Phase, "lobby again");
            Check.Equal(8, host.Snap.Members.Length, "the room is kept");
            Check.Equal(1, host.Snap.Match, "match number kept");
            Check.NotNull(Notice(w, guests[0].C, RoomWords.KindLobby, -1), "guests are told");
            Check.True(w.Until(delegate { return host.Host.WhyNotStart() == Texts.WaitingForOnlineRace("Ann"); }, 5000),
                "old 'linked' reports do not count in the new lobby, but: " + host.Host.WhyNotStart());

            w.StartMatch();
            Check.Equal(2, host.Snap.Match, "match 2");
            for (int i = 0; i < guests.Count; i++)
            {
                Check.Equal(2, guests[i].C.Gos.Count, guests[i].Name + ": one Go per match");
                Check.Equal(2, guests[i].C.Gos[1], guests[i].Name + ": Go carries the match number");
            }
        }

        /// <summary>A player who leaves or vanishes does not end the race for the others.</summary>
        private static void RaceGoesOn()
        {
            RoomCreated rc;
            World w = World.Room(46, out rc, "Ann", "Ben", "Cat", "Dan");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            Player dan = P(w, "Dan");
            w.StartMatch();
            Race(w);
            int match = ann.Snap.Match;

            cat.Client.Leave();
            w.WaitConverged("Cat left");
            Check.Equal(3, ann.Snap.Members.Length, "three left");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "still racing");
            Check.Equal(RoomPhase.Racing, ben.Client.Snapshot.Phase, "for the guests too");
            Check.Equal(GameStage.Racing, ann.Snap.Find(1).Stage, "stages are kept");
            Check.Equal(Texts.RaceGoesOnLeft("Cat"), Notice(w, ben.C, RoomWords.KindLeft, 2).Text, "what they are told");
            Check.Equal(match, ann.Snap.Match, "the same match");
            JoinFinished late = w.JoinAndWait(cat, rc.Code);
            Check.False(late.Joined, "nobody can join in the middle");

            dan.Overlay.Kill();
            dan.Vanished = true;
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 2; }, Proto.PeerSilenceMs + 1000), "Dan is noticed");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "still racing");
            Check.Equal(Texts.RaceGoesOnLost("Dan"), Notice(w, ben.C, RoomWords.KindLost, 3).Text, "what they are told");

            ben.Client.Leave();
            w.Run(500);
            Check.Equal(1, ann.Snap.Members.Length, "alone");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "the last one may finish the race");
            ann.Host.ReturnToLobby();
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "and goes back when done");
            Check.True(w.JoinAndWait(cat, rc.Code).Joined, "then others can come in again");
        }

        private static void NewDelay()
        {
            RoomCreated rc;
            World w = World.Room(24, out rc, "Ann");
            Player ann = w.HostPlayer;
            ManualGuest m = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, m.Join(rc.Invite, ManualGuest.Hello("Manny")).Outcome, "joined");
            w.Run(200);
            ann.Host.ReportLocalStage(GameStage.AskedForAddress, 100);
            m.SendStats(m.LatestRev, "waiting", 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 3000), "ready");

            // The host picks another delay while everybody is ready: no game counts until it knows about it.
            long before = m.LatestRev;
            RoomSettings s = ann.Snap.Settings.Clone();
            s.InputDelayFrames = 4;
            ann.Host.SetSettings(s);
            Check.Equal(4, ann.Snap.Settings.InputDelayFrames, "changed");
            Check.True(ann.Host.WhyNotStart() != null, "not ready any more");
            ann.Host.ReportLocalStage(GameStage.AskedForAddress, 50);
            m.SendStats(before, "waiting", 0);
            w.Run(300);
            Check.Equal(Texts.WaitingForOnlineRace("Manny"), ann.Host.WhyNotStart(), "a report from before the change does not count");
            m.SendStats(m.LatestRev, "waiting", 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 3000), "ready with the new delay");

            // Another setting does not send anybody back.
            s = ann.Snap.Settings.Clone();
            s.StrictPorts = !s.StrictPorts;
            ann.Host.SetSettings(s);
            Check.IsNull(ann.Host.WhyNotStart(), "still ready");

            ann.Host.Start();
            s = ann.Snap.Settings.Clone();
            s.InputDelayFrames = 2;
            ann.Host.SetSettings(s);
            Check.Equal(4, ann.Snap.Settings.InputDelayFrames, "not in the middle of a match");
        }

        private static void RefuseVersion()
        {
            RoomCreated rc;
            World w = World.Room(11, out rc, "Ann");
            // The room's own check: the hello says another protocol.
            Player old = w.Add("Old");
            BuildFingerprint b = World.Build();
            b.Protocol = 4;
            JoinFinished f = w.JoinAndWait(old, rc.Invite, b);
            Check.False(f.Joined, "not joined");
            Check.Equal(RefuseCode.Version, f.Code, "code");
            Check.Contains(f.Text, Texts.RefusedVersion, "text");
            Check.Contains(f.Text, "host's is version 2 and yours is version 4", "names both versions");
            Check.False(old.Client.InRoom, "not in room");
            Check.False(old.Client.IsJoining, "not joining any more");
            Check.Equal(-1, old.Client.MySlot, "no slot");

            // The overlay's check: the fixed HELLO header says another protocol.
            Player older = w.Add("Older");
            older.Overlay.ProtocolVersion = 3;
            b = World.Build();
            b.Protocol = 3;
            f = w.JoinAndWait(older, rc.Invite, b);
            Check.Equal(RefuseCode.Version, f.Code, "overlay-level code");
            Check.Contains(f.Text, "host's is version 2 and yours is version 3", "overlay-level text names both versions");
            Check.Contains(f.Text, "The host needs the newer", "who must update");
            Check.Equal(1, w.HostPlayer.Snap.Members.Length, "nobody got in");
        }

        private static void RefuseBuild()
        {
            RoomCreated rc;
            World w = World.Room(12, out rc, "Ann");
            string[] expect =
            {
                "the game (the host has GM4E01, you have GM4P01)",
                "the game revision (the host has 0, you have 2)",
                "the online patch version (the host has 1.0.0, you have 0.9.0)",
                "the patched game file main.dol (the host's fingerprint starts 01234567, yours starts abcdef01)"
            };
            for (int i = 0; i < expect.Length; i++)
            {
                BuildFingerprint b = World.Build();
                if (i == 0) b.Game = "GM4P01";
                if (i == 1) b.Rev = 2;
                if (i == 2) b.PatchVersion = "0.9.0";
                if (i == 3) b.DolSha1 = "abcdef0123456789abcdef0123456789abcdef01";
                Player g = w.Add("Guest" + i);
                JoinFinished f = w.JoinAndWait(g, rc.Invite, b);
                Check.False(f.Joined, "case " + i + " refused");
                Check.Equal(RefuseCode.Build, f.Code, "case " + i + " code");
                Check.Contains(f.Text, Texts.RefusedBuild, "case " + i + " starts with the shared sentence");
                Check.Contains(f.Text, expect[i], "case " + i + " names what differs");
            }
            Check.Equal(1, w.HostPlayer.Snap.Members.Length, "nobody got in");
            Check.True(w.HostPlayer.Log.Contains("Refused a join from internet: different game files (patch version)."), "the host's log says why");
        }

        private static void RefuseFull()
        {
            RoomCreated rc;
            World w = World.Room(13, out rc, "Ann", "B", "C", "D", "E", "F", "G", "H");
            Player ninth = w.Add("Ninth");
            JoinFinished f = w.JoinAndWait(ninth, rc.Code);
            Check.False(f.Joined, "ninth refused");
            Check.Equal(RefuseCode.Full, f.Code, "code");
            Check.Equal(Texts.RefusedFull, f.Text, "text");
            // One leaves: the ninth gets that slot.
            Player d = P(w, "D");
            int freed = d.Client.MySlot;
            d.Client.Leave();
            w.WaitConverged("after D left");
            f = w.JoinAndWait(ninth, rc.Code);
            Check.True(f.Joined, "ninth joins once a slot is free");
            Check.Equal(freed, f.Slot, "lowest free slot");
            w.WaitConverged("full again");
            Sane(w.HostPlayer.Snap, "full again");
        }

        private static void RefuseClosed()
        {
            RoomCreated rc;
            World w = World.Room(14, out rc, "Ann", "Ben", "Cat");
            Player host = w.HostPlayer;
            w.StartMatch();
            Player late1 = w.Add("Late1");
            JoinFinished f = w.JoinAndWait(late1, rc.Invite);
            Check.Equal(RefuseCode.Closed, f.Code, "closed while linking");
            Check.Equal(Texts.RefusedClosed, f.Text, "text");

            Race(w);
            Player late2 = w.Add("Late2");
            f = w.JoinAndWait(late2, rc.Code);
            Check.Equal(RefuseCode.Closed, f.Code, "closed while racing");
            Check.Equal(3, host.Snap.Members.Length, "still three");
            JsonObject a = Json.ParseObject(host.Overlay.Announcement);
            Check.Equal("racing", a.GetString("phase", null), "home-network announcement shows the phase");

            host.Host.ReturnToLobby();
            w.WaitConverged("lobby");
            f = w.JoinAndWait(late2, rc.Code);
            Check.True(f.Joined, "open again in the lobby");
            Check.Equal(3, f.Slot, "next slot");
            w.WaitConverged("four");
            Check.Equal(4, host.Snap.Members.Length, "four members");
        }

        private static void RefuseBadCode()
        {
            RoomCreated rc;
            World w = World.Room(15, out rc, "Ann");
            JoinTarget good;
            string problem;
            Check.True(JoinCodes.TryParse(rc.Invite, out good, out problem), "invite parses");
            JoinTarget wrong = new JoinTarget();
            wrong.RoomBits = good.RoomBits ^ 1;
            wrong.EndPoints = good.EndPoints;
            Player g = w.Add("Guess");
            for (int i = 1; i <= Proto.HelloFailuresPerWindow; i++)
            {
                int before = g.C.Joins.Count;
                w.Join(g, wrong, World.Build());
                Check.True(w.Until(delegate { return g.C.Joins.Count > before; }, 15000), "answered");
                JoinFinished f = g.C.LastJoin;
                Check.False(f.Joined, "wrong room bits never join");
                if (i < Proto.HelloFailuresPerWindow)
                {
                    Check.Equal(RefuseCode.BadCode, f.Code, "attempt " + i);
                    Check.Equal(Texts.BadCode, f.Text, "text");
                }
                else
                {
                    Check.Equal(RefuseCode.Rate, f.Code, "the fifth wrong guess");
                    Check.Equal(Texts.RefusedRate, f.Text, "text");
                }
            }
            Check.Equal(0, w.HostPlayer.H.Notices.Count, "the room logic never heard of it");
        }

        private static void RefuseRate()
        {
            RoomCreated rc;
            World w = World.Room(16, out rc, "Ann");
            Player g = w.Add("Yoyo");
            for (int i = 1; i <= RoomTimings.JoinsPerAddress; i++)
            {
                JoinFinished f = w.JoinAndWait(g, rc.Invite);
                Check.True(f.Joined, "join " + i + " is fine (" + f.Code + ")");
                g.Client.Leave();
                w.Run(60);
            }
            JoinFinished refused = w.JoinAndWait(g, rc.Invite);
            Check.False(refused.Joined, "one too many");
            Check.Equal(RefuseCode.Rate, refused.Code, "code");
            Check.Equal(Texts.RefusedRate, refused.Text, "text");
            // Somebody else is not affected.
            Player other = w.Add("Other");
            Check.True(w.JoinAndWait(other, rc.Invite).Joined, "another address joins meanwhile");
            w.Run(1000);
            Check.Equal(RefuseCode.Rate, w.JoinAndWait(g, rc.Invite).Code, "still refused a second later");
            w.Run(Proto.HelloBanMs + 500);
            Check.True(w.JoinAndWait(g, rc.Invite).Joined, "allowed again after half a minute");
            w.WaitConverged("three");
            Sane(w.HostPlayer.Snap, "after the ban");
        }

        private static void RefuseUnreadableHello()
        {
            RoomCreated rc;
            World w = World.Room(17, out rc, "Ann");
            string[] hellos = { "[1,2,3]", "not json", "{}", "{\"proto\":2}", "{\"proto\":2,\"pad\":\"" + new string('x', 2000) + "\"}", "" };
            string[] codes = { RefuseCode.Version, RefuseCode.Version, RefuseCode.Version, RefuseCode.Build, RefuseCode.Version, RefuseCode.Version };
            for (int i = 0; i < hellos.Length; i++)
            {
                ManualGuest m = new ManualGuest(w);
                JoinResult r = m.Join(rc.Invite, hellos[i]);
                Check.Equal(JoinOutcome.Refused, r.Outcome, "hello " + i + " refused");
                Check.Equal(codes[i], r.RefuseCode, "hello " + i + " code");
                Check.True(!string.IsNullOrEmpty(r.RefuseText), "hello " + i + " has words");
            }
            // A hello with no name and no lan still gets in, as "Player".
            ManualGuest bare = new ManualGuest(w);
            BuildFingerprint b = World.Build();
            JoinResult ok = bare.Join(rc.Invite, Json.Write(new JsonObject().Set("proto", Proto.ProtocolVersion).Set("build", b.BuildToJson())
                .Set("lan", new JsonArray().Append("8.8.8.8:53").Append("192.168.5.5:47820").Append("junk").Append(7))));
            Check.Equal(JoinOutcome.Joined, ok.Outcome, "bare hello joins");
            w.Run(200);
            RoomMember member = w.HostPlayer.Snap.Find(ok.Slot);
            Check.Equal("Player", member.Name, "default name");
            Check.Equal(2, member.EndPoints.Length, "observed endpoint plus the one home-network endpoint; the internet address a guest listed is not passed on");
            JsonObject joined = Json.ParseObject(ok.JoinedJson);
            Check.Equal(rc.Code, joined.GetString("code", null), "joined JSON: code");
            Check.Equal("Ann", joined.GetString("host_name", null), "joined JSON: host name");
            Check.Equal(0, joined.GetInt("match", -1), "joined JSON: match");
            Check.False(joined.GetBool("dolphin_differs", true), "joined JSON: no Dolphin part sent means no warning");
        }

        private static void JoinNoAnswerAndCancel()
        {
            World w = new World(18);
            Player g = w.Add("Ben");
            // Nobody at that address.
            long t0 = w.Clock.NowMs;
            string code = JoinCodes.MakeCode(new IPEndPoint(IPAddress.Parse("203.0.113.250"), 47820), 5);
            JoinFinished f = w.JoinAndWait(g, code);
            Check.False(f.Joined, "no host");
            Check.Equal(RoomWords.CodeNoAnswer, f.Code, "noanswer");
            Check.Equal(Texts.NoAnswer, f.Text, "text");
            long took = w.Clock.NowMs - t0;
            Check.True(took >= Proto.JoinTimeoutMs && took <= Proto.JoinTimeoutMs + 600, "after the home search and ten seconds (" + took + " ms)");
            Check.True(g.Overlay.Calls.Contains("BeginLanSearch"), "a code join asks the home network first");

            // A code with no internet address and no room at home.
            JoinTarget home;
            string problem;
            Check.True(JoinCodes.TryParse(RoomCode.Encode(new IPEndPoint(IPAddress.Any, 47820), 5), out home, out problem), "home-only code");
            int before = g.C.Joins.Count;
            t0 = w.Clock.NowMs;
            w.Join(g, home, World.Build());
            Check.True(g.Client.IsJoining, "joining");
            Check.True(w.Until(delegate { return g.C.Joins.Count > before; }, 5000), "answered");
            Check.Equal(RoomWords.CodeNoAnswer, g.C.LastJoin.Code, "noanswer");
            Check.Equal(Texts.HomeNetworkOnlyCode, g.C.LastJoin.Text, "says it only works at the host's home");
            Check.True(w.Clock.NowMs - t0 >= RoomTimings.CodeLanSearchMs && w.Clock.NowMs - t0 < 1000, "after the 375 ms search");

            // Cancel while searching, and while waiting for the host.
            Player host = w.Add("Ann");
            RoomCreated rc = w.Create(host);
            before = g.C.Joins.Count;
            w.Join(g, rc.Code);
            w.Run(100);
            g.Client.CancelJoin();
            Check.Equal(before + 1, g.C.Joins.Count, "cancel answers at once");
            Check.Equal(RoomWords.CodeCancelled, g.C.LastJoin.Code, "cancelled (searching)");
            Check.False(g.Client.IsJoining, "not joining");
            w.Run(2000);
            Check.Equal(before + 1, g.C.Joins.Count, "and only once");
            Check.Equal(1, host.Snap.Members.Length, "nobody joined");

            w.Net.SetBlocked(host.Overlay, g.Overlay, true);
            w.Join(g, rc.Invite);
            w.Run(1500);
            Check.True(g.Client.IsJoining, "still trying");
            Check.Throws<InvalidOperationException>(delegate { w.Join(g, rc.Invite); }, "joining twice");
            g.Client.Leave();
            Check.Equal(RoomWords.CodeCancelled, g.C.LastJoin.Code, "Leave while joining cancels");
            Check.True(g.Overlay.Calls.Contains("CancelJoin"), "the overlay was told");
            w.Run(500);
            w.Net.SetBlocked(host.Overlay, g.Overlay, false);
            f = w.JoinAndWait(g, rc.Invite);
            Check.True(f.Joined, "joins after all");
            Check.Equal(1, f.Slot, "slot 1");
            Check.Equal(0, g.C.Closes.Count, "cancelling is not closing");

            // Cancel and try again in the same breath. Two things can go wrong: the overlay's late
            // "cancelled" for the first try ends the second one; or the first try's datagram reaches the
            // host AFTER the second one and throws out the membership the guest really holds.
            for (int n = 0; n < 6; n++)
            {
                Player q = w.Add("Quick" + n);
                w.Join(q, rc.Invite);
                w.Run(n % 2);
                q.Client.CancelJoin();
                Check.Equal(1, q.C.Joins.Count, "the cancel is answered");
                w.Join(q, rc.Invite);
                Check.True(w.Until(delegate { return q.C.Joins.Count >= 2; }, 5000), "the second try is answered");
                Check.True(q.C.Joins[1].Joined, "and it joined (" + q.C.Joins[1].Code + ")");
            }
            w.Run(12000);
            for (int n = 0; n < 6; n++)
            {
                Player q = P(w, "Quick" + n);
                Check.Equal(2, q.C.Joins.Count, "no third answer");
                Check.True(q.Client.InRoom, "Quick" + n + " is still in the room twelve seconds later");
                Check.Equal(0, q.C.Closes.Count, "never closed");
            }
            w.WaitConverged("after the quick retries");
            Sane(host.Snap, "after the quick retries");
            Check.Equal(8, host.Snap.Members.Length, "host, Ben and the six quick ones - no ghost of a cancelled try");
            Check.True(host.Log.Contains("app|rooms|Refused a join from internet: an older attempt arrived after a newer one."),
                "at least one first try did arrive after its retry, and was turned away");

            // The same rule, by hand: attempts of one app run are only taken in rising order.
            World w2 = new World(181);
            Player h2 = w2.Add("Ann");
            RoomCreated rc2 = w2.Create(h2);
            Func<int, string> helloTry = delegate(int number)
            {
                JsonObject o = Json.ParseObject(ManualGuest.Hello("Manny"));
                o.Set("run", "0123456789abcdef").Set("try", number);
                return Json.Write(o);
            };
            Check.Equal(JoinOutcome.Joined, new ManualGuest(w2).Join(rc2.Invite, helloTry(2)).Outcome, "try 2 joins");
            JoinResult stale = new ManualGuest(w2).Join(rc2.Invite, helloTry(1));
            Check.Equal(JoinOutcome.Refused, stale.Outcome, "try 1 after try 2 is refused");
            Check.Equal(RoomWords.CodeStale, stale.RefuseCode, "as stale");
            Check.Equal(RoomWords.StaleAttempt, VersionGate.GuestText(stale.RefuseCode, stale.RefuseText, 1, 1), "and a guest that did read it would show the host's words");
            Check.Equal(JoinOutcome.Refused, new ManualGuest(w2).Join(rc2.Invite, helloTry(2)).Outcome, "try 2 again (a new datagram, not a repeat) is refused");
            Check.Equal(JoinOutcome.Joined, new ManualGuest(w2).Join(rc2.Invite, helloTry(3)).Outcome, "try 3 joins");
            Check.Equal(JoinOutcome.Joined, new ManualGuest(w2).Join(rc2.Invite, ManualGuest.Hello("Old app")).Outcome, "a hello without these fields is judged as before");
            Check.Equal(4, h2.Snap.Members.Length, "three accepted");
        }

        private static void JoinBackstop()
        {
            World w = new World(60);
            Player host = w.Add("Ann");
            RoomCreated rc = w.Create(host);
            Player g = w.Add("Ben");
            g.Overlay.NeverAnswerJoin = true;
            w.Net.SetBlocked(host.Overlay, g.Overlay, true);
            long t0 = w.Clock.NowMs;
            w.Join(g, rc.Invite);
            w.Run(RoomTimings.JoinBackstopMs - 200);
            Check.True(g.Client.IsJoining, "still waiting for the overlay");
            Check.Equal(0, g.C.Joins.Count, "no answer yet");
            Check.True(w.Until(delegate { return g.C.Joins.Count == 1; }, 1000), "the room client gives up by itself");
            long took = w.Clock.NowMs - t0;
            Check.True(took >= RoomTimings.JoinBackstopMs && took <= RoomTimings.JoinBackstopMs + 50, "after the backstop time (" + took + " ms)");
            Check.Equal(RoomWords.CodeNoAnswer, g.C.LastJoin.Code, "as 'no answer'");
            Check.Equal(Texts.NoAnswer, g.C.LastJoin.Text, "text");
            Check.True(g.Overlay.Calls.Contains("CancelJoin"), "and tells the overlay to stop");
            Check.False(g.Client.IsJoining, "not joining any more");
            // The app can try again at once.
            g.Overlay.NeverAnswerJoin = false;
            w.Net.SetBlocked(host.Overlay, g.Overlay, false);
            Check.True(w.JoinAndWait(g, rc.Invite).Joined, "a later try works");
        }

        private static void WorstCaseSnapshot()
        {
            // Eight players, the longest names in three-byte characters, four home-network addresses each,
            // every pair reporting: the snapshot must still fit one control message with room to spare.
            World w = new World(61);
            string longName = new string('\u3042', 19);
            Player host = w.Add(longName + "0");
            CreateRoomRequest cr = new CreateRoomRequest();
            cr.PlayerName = host.Name;
            cr.Build = World.Build();
            cr.PublicEndPoint = host.Overlay.PublicEndPoint;
            cr.LanEndPoints = new IPEndPoint[]
            {
                host.Overlay.LanEndPoint, new IPEndPoint(IPAddress.Parse("192.168.200.200"), 47829),
                new IPEndPoint(IPAddress.Parse("172.31.255.255"), 47829), new IPEndPoint(IPAddress.Parse("10.255.255.255"), 47829),
                new IPEndPoint(IPAddress.Parse("10.1.1.1"), 47829), new IPEndPoint(IPAddress.Parse("10.1.1.2"), 47829)
            };
            RoomCreated rc = host.Host.Create(cr);
            JoinTarget target;
            string problem;
            Check.True(JoinCodes.TryParse(rc.Invite, out target, out problem), "invite parses");
            Check.True(target.EndPoints.Length <= 1 + RoomTimings.MaxLanEndPoints, "the invite holds at most four home-network endpoints");
            for (int i = 1; i < 8; i++)
            {
                Player g = w.Add(longName + i);
                JoinRequest jr = new JoinRequest();
                jr.Target = target;
                jr.PlayerName = g.Name;
                jr.Build = World.Build();
                jr.LanEndPoints = new IPEndPoint[]
                {
                    g.Overlay.LanEndPoint, new IPEndPoint(IPAddress.Parse("192.168.200." + (100 + i)), 47829),
                    new IPEndPoint(IPAddress.Parse("172.31.255." + (100 + i)), 47829), new IPEndPoint(IPAddress.Parse("10.255.255." + (100 + i)), 47829),
                    new IPEndPoint(IPAddress.Parse("10.2.2." + i), 47829)
                };
                int before = g.C.Joins.Count;
                g.Client.Join(jr);
                Check.True(w.Until(delegate { return g.C.Joins.Count > before; }, 5000) && g.C.LastJoin.Joined, "guest " + i + " joined");
            }
            Check.True(w.Until(delegate { return w.Converged() && host.Snap.AllPairsVerified(); }, 20000), "eight players, all verified");
            w.ReportAll(GameStage.AskedForAddress);
            w.WaitConverged("worst case");
            RoomSnapshot s = host.Snap;
            Sane(s, "worst case");
            for (int i = 0; i < 8; i++)
            {
                Check.Equal(20, s.Members[i].Name.Length, "20-character names kept");
                Check.True(s.Members[i].EndPoints.Length == 5, "internet endpoint plus four home-network ones (slot " + i + ": " + s.Members[i].EndPoints.Length + ")");
                Check.Equal(7, s.Members[i].Links.Length, "seven links each");
            }
            int bytes = System.Text.Encoding.UTF8.GetByteCount(Json.Write(s.ToJson()));
            Console.WriteLine("INFO  worst-case snapshot: " + bytes + " bytes of " + Proto.ControlMaxMessageBytes + " allowed in one control message.");
            Check.True(bytes <= Proto.ControlMaxMessageBytes / 2, "at most half of the limit (" + bytes + " bytes)");
            Check.False(host.Log.Contains("too large"), "nothing was held back for size");
        }

        private static void JoinSameRouter()
        {
            World w = new World(19);
            Player host = w.Add("Ann", 1);
            RoomCreated rc = w.Create(host);
            Check.NotNull(rc.Code, "the host has a code");
            Player near = w.Add("Near", 1);
            Player far = w.Add("Far");
            long t0 = w.Clock.NowMs;
            JoinFinished f = w.JoinAndWait(near, rc.Code);
            Check.True(f.Joined, "joined by code from behind the same router (" + f.Code + ")");
            Check.True(w.Clock.NowMs - t0 < RoomTimings.CodeLanSearchMs, "found at home before the search time ran out");
            f = w.JoinAndWait(far, rc.Code);
            Check.True(f.Joined, "joined by code over the internet");
            w.WaitConverged("three");
            Check.True(w.Until(delegate { return w.Converged() && host.Snap.AllPairsVerified(); }, 10000), "verified");
            RoomSnapshot s = host.Snap;
            Check.Equal(LinkPath.Lan, s.PairPath(0, near.Client.MySlot), "home-network pair");
            Check.Equal(LinkPath.Direct, s.PairPath(0, far.Client.MySlot), "internet pair");
            // The host sees its neighbour only under a home-network address, which the far guest cannot reach:
            // that pair runs through the host.
            Check.Equal(LinkPath.ViaHost, s.PairPath(near.Client.MySlot, far.Client.MySlot), "guest to guest: through the host");
            Check.Equal(1, s.Find(near.Client.MySlot).EndPoints.Length, "the neighbour is listed with its home-network endpoint only");
            Check.True(NetText.IsPrivate(s.Find(near.Client.MySlot).EndPoints[0].Address), "which is a private address");
        }

        private static void DuplicateNames()
        {
            RoomCreated rc;
            World w = World.Room(20, out rc, "Ben", "Ben", "ben", "  Ben ", "<Ben>", "<i>&</i>", "", "A very very long name indeed");
            RoomSnapshot s = w.HostPlayer.Snap;
            Sane(s, "names");
            string[] want = { "Ben", "Ben (2)", "ben (3)", "Ben (4)", "Ben (5)", "i/i", "Player", "A very very long nam" };
            for (int i = 0; i < want.Length; i++) Check.Equal(want[i], s.Members[i].Name, "name of slot " + i);
            for (int i = 1; i < w.Players.Count; i++)
            {
                Player g = w.Players[i];
                Check.Equal(want[g.Client.MySlot], g.Client.Snapshot.Me.Name, "each guest reads its own unique name");
            }
            Check.Equal("Ben (2) joined.", w.HostPlayer.H.Notices[0].Text, "notices use the unique name");
            // A second long name that collides after cutting.
            w.Players[7].Client.Leave();
            w.Players[6].Client.Leave();
            w.WaitConverged("two left");
            Player twin = w.Add("A very very long name indeed");
            Player twin2 = w.Add("A very very long name indeed");
            Check.True(w.JoinAndWait(twin, rc.Invite).Joined, "twin joins");
            Check.True(w.JoinAndWait(twin2, rc.Invite).Joined, "second twin joins");
            w.WaitConverged("twins");
            s = w.HostPlayer.Snap;
            Sane(s, "twins");
            Check.Equal("A very very long nam", s.Find(twin.Client.MySlot).Name, "first twin");
            Check.Equal("A very very long (2)", s.Find(twin2.Client.MySlot).Name, "second twin: cut to make room for the number");
        }

        private static void DifferentDolphin()
        {
            RoomCreated rc;
            World w = World.Room(21, out rc, "Ann", "Ben");
            Player host = w.HostPlayer;
            Player cat = w.Add("Cat");
            BuildFingerprint b = World.Build();
            b.DolphinSha1 = "1111111111111111111111111111111111111111";
            JoinFinished f = w.JoinAndWait(cat, rc.Invite, b);
            Check.True(f.Joined, "another Dolphin build still joins");
            w.WaitConverged("three");
            Check.True(cat.Client.Snapshot.Me.DolphinDiffers, "flagged in the snapshot");
            Check.True(P(w, "Ben").Client.Snapshot.Find(2).DolphinDiffers, "everyone sees the flag");
            Check.False(host.Snap.Find(1).DolphinDiffers, "Ben is not flagged");
            RoomNotice mine = cat.C.FindNotice(RoomWords.KindWarning, 2);
            Check.NotNull(mine, "the guest is warned");
            Check.Equal(RoomWords.YourDolphinDiffers, mine.Text, "in its own words");
            Check.Equal(1, cat.C.CountNotices(RoomWords.KindWarning), "once");
            RoomNotice theirs = host.H.FindNotice(RoomWords.KindWarning, 2);
            Check.NotNull(theirs, "the host is warned");
            Check.Equal(Texts.DifferentDolphin("Cat"), theirs.Text, "host's warning text");
            Check.NotNull(Notice(w, P(w, "Ben").C, RoomWords.KindWarning, 2), "the others are warned");

            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate { return host.Host.WhyNotStart() == null; }, 10000), "a warning does not block the start");
            RoomSettings s = host.Snap.Settings.Clone();
            s.RequireSameDolphin = true;
            host.Host.SetSettings(s);
            Check.Equal(Texts.DifferentDolphin("Cat"), host.Host.WhyNotStart(), "with same_dolphin it blocks");
            host.Host.Start();
            Check.Equal(RoomPhase.Lobby, host.Snap.Phase, "Start does nothing");
            Check.Equal(0, host.Snap.Match, "no match");
            w.WaitConverged("setting");
            Check.Equal(Texts.DifferentDolphin("Cat"), cat.Client.Snapshot.WhyNotStart, "guests see the same sentence");
            cat.Client.Leave();
            Check.True(w.Until(delegate { return host.Host.WhyNotStart() == null; }, 10000), "start allowed once that player is gone");
        }

        private static void WhyNotStartReasons()
        {
            World w = new World(22);
            Player ann = w.Add("Ann");
            RoomCreated rc = w.Create(ann);
            Player ben = w.Add("Ben");
            Player cat = w.Add("Cat");
            Action blockedStart = delegate
            {
                int gos = ann.H.Gos.Count;
                ann.Host.Start();
                Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "Start is refused while: " + ann.Host.WhyNotStart());
                Check.Equal(0, ann.Snap.Match, "no match number used");
                Check.Equal(gos, ann.H.Gos.Count, "no Go");
            };

            // 2: fewer than two members.
            Check.Equal(Texts.WaitingForFriend, ann.Host.WhyNotStart(), "alone");
            blockedStart();

            // 3: a pair that is not verified two-way, lowest slots first.
            w.Net.SetBlocked(ben.Overlay, cat.Overlay, true);
            Check.True(w.JoinAndWait(ben, rc.Invite).Joined, "Ben joins");
            Check.Equal(Texts.StillConnecting("Ann", "Ben"), ann.Host.WhyNotStart(), "the newcomer has not reported yet");
            Check.True(w.JoinAndWait(cat, rc.Invite).Joined, "Cat joins");
            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == Texts.StillConnecting("Ben", "Cat"); }, 10000),
                "the blocked pair is named, but: " + ann.Host.WhyNotStart());
            w.Run(8000);
            Check.Equal(Texts.StillConnecting("Ben", "Cat"), ann.Host.WhyNotStart(), "and stays named");
            blockedStart();
            w.WaitConverged("blocked pair");
            Check.Equal(Texts.StillConnecting("Ben", "Cat"), cat.Client.Snapshot.WhyNotStart, "guests read the same sentence");
            Check.False(ann.Snap.PairVerified(1, 2), "pair not verified");
            Check.Equal(LinkPath.None, ann.Snap.PairPath(1, 2), "no path");

            // The pair gets a path through the host instead.
            w.Net.SetBlocked(ben.Overlay, cat.Overlay, false);
            w.Net.SetNoDirect(ben.Overlay, cat.Overlay, true);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 10000), "via host counts as connected, but: " + ann.Host.WhyNotStart());
            Check.Equal(LinkPath.ViaHost, ann.Snap.PairPath(1, 2), "shown as via host");

            // 4: a game that is not running, lowest slot first.
            w.ReportAll(GameStage.NotRunning);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == Texts.WaitingForGame("Ann"); }, 5000), "idle: host first");
            blockedStart();
            ann.Host.ReportLocalStage(GameStage.Booted, 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == Texts.WaitingForGame("Ben"); }, 5000), "then Ben");
            ben.Client.ReportLocalStage(GameStage.AskedForAddress, 10);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == Texts.WaitingForGame("Cat"); }, 5000), "then Cat (rule 4 before rule 5)");
            blockedStart();

            // 5: a game that has not reached Online Race.
            cat.Client.ReportLocalStage(GameStage.Booted, 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == Texts.WaitingForOnlineRace("Ann"); }, 5000), "booted: host first");
            ann.Host.ReportLocalStage(GameStage.AskedForAddress, 10);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == Texts.WaitingForOnlineRace("Cat"); }, 5000), "then Cat");
            blockedStart();
            w.WaitConverged("rule 5");
            Check.Equal(Texts.WaitingForOnlineRace("Cat"), ben.Client.Snapshot.WhyNotStart, "in everyone's snapshot");

            // With the barrier off, rules 4 and 5 are skipped.
            RoomSettings off = ann.Snap.Settings.Clone();
            off.Barrier = BarrierMode.Off;
            ann.Host.SetSettings(off);
            Check.IsNull(ann.Host.WhyNotStart(), "barrier off: stages do not matter");
            off = off.Clone();
            off.Barrier = BarrierMode.HoldDhcp;
            ann.Host.SetSettings(off);
            Check.Equal(Texts.WaitingForOnlineRace("Cat"), ann.Host.WhyNotStart(), "barrier on again");

            // "Searching" (the barrier gave up and answered) also counts as having asked.
            cat.Client.ReportLocalStage(GameStage.Searching, 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 5000), "ready");
            w.WaitConverged("ready");
            Check.IsNull(cat.Client.Snapshot.WhyNotStart, "null in the snapshot when Start is allowed");

            // 1: a match is running.
            ann.Host.Start();
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "started");
            Check.Equal(Texts.MatchRunning, ann.Host.WhyNotStart(), "match running");
            Check.IsNull(ann.Snap.WhyNotStart, "but null in the snapshot while it runs");
            ann.Host.Start();
            Check.Equal(1, ann.Snap.Match, "a second Start does nothing");
        }

        private static void ArmAndGo()
        {
            RoomCreated rc;
            World w = World.Room(23, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            ManualGuest slow = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, slow.Join(rc.Invite, ManualGuest.Hello("Slow")).Outcome, "manual guest joins");
            int slowSlot = slow.Slot;
            w.Run(300);
            // Ben's real client must see the manual guest as connected; the manual guest claims the same.
            PeerInfo[] peers = { Peer(0, 1), Peer(1, ann.Snap.Find(1).Epoch, ben.Overlay.PublicEndPoint) };
            slow.Overlay.SetPeers(peers);
            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate
            {
                slow.SendStats(slow.LatestRev, "waiting", 0, 1);
                w.Run(50);
                return ann.Host.WhyNotStart() == null;
            }, 10000), "ready with the manual guest, but: " + ann.Host.WhyNotStart());

            long t0 = w.Clock.NowMs;
            ann.Host.Start();
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "linking");
            w.Run(Proto.ArmTimeoutMs - 150);
            Check.True(w.Until(delegate { slow.SendStats(slow.LatestRev, "waiting", 0, 1); return true; }, 1), "keep the manual guest talking");
            Check.Equal(0, ann.H.Gos.Count, "no Go while one guest has not said armed");
            Check.Equal(0, ben.C.Gos.Count, "nor at the guest that did");
            Check.True(w.Until(delegate { return ann.H.Gos.Count == 1; }, 400), "Go anyway after the arm timeout");
            long waited = w.Clock.NowMs - t0;
            Check.True(waited >= Proto.ArmTimeoutMs && waited <= Proto.ArmTimeoutMs + 20, "after 2000 ms (" + waited + ")");
            Check.True(w.Until(delegate { return ben.C.Gos.Count == 1 && slow.Count("go") == 1; }, 2000), "go reaches both guests");
            Check.Equal(1, slow.Last("go").GetInt("match", -1), "go carries the match");
            Check.Equal(1, slow.Last("room").GetInt("match", -1), "snapshot carries the match");
            Check.Equal("linking", slow.Last("room").GetString("phase", null), "and the phase");

            // Second match: this time the manual guest arms, but first for the wrong match.
            ann.Host.ReturnToLobby();
            w.Run(300);
            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate
            {
                slow.SendStats(slow.LatestRev, "waiting", 0, 1);
                w.Run(50);
                return ann.Host.WhyNotStart() == null;
            }, 10000), "ready again, but: " + ann.Host.WhyNotStart());
            t0 = w.Clock.NowMs;
            ann.Host.Start();
            slow.Send("{\"t\":\"armed\",\"match\":1}");
            slow.Send("{\"t\":\"armed\"}");
            slow.Send("{\"t\":\"armed\",\"match\":\"2\"}");
            w.Run(500);
            Check.Equal(1, ann.H.Gos.Count, "armed for another match does not release");
            slow.Send("{\"t\":\"armed\",\"match\":2}");
            Check.True(w.Until(delegate { return ann.H.Gos.Count == 2; }, 300), "released as soon as everyone is armed");
            Check.True(w.Clock.NowMs - t0 < Proto.ArmTimeoutMs, "before the timeout");
            Check.Equal(2, ann.H.Gos[1], "Go(2)");
            Check.True(w.Until(delegate { return ben.C.Gos.Count == 2 && slow.Count("go") == 2; }, 2000), "second go delivered");
            Check.True(slowSlot == 2, "manual guest was slot 2");
        }

        private static PeerInfo Peer(int slot, int epoch, params IPEndPoint[] endPoints)
        {
            PeerInfo p = new PeerInfo();
            p.Slot = slot;
            p.Epoch = epoch;
            p.EndPoints = endPoints;
            return p;
        }

        private static void StaleStage()
        {
            RoomCreated rc;
            World w = World.Room(24, out rc, "Ann");
            Player ann = w.HostPlayer;
            ManualGuest m = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, m.Join(rc.Invite, ManualGuest.Hello("Manny")).Outcome, "joined");
            w.Run(200);
            ann.Host.ReportLocalStage(GameStage.AskedForAddress, 100);
            m.SendStats(m.LatestRev, "waiting", 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 3000), "ready, but: " + ann.Host.WhyNotStart());
            ann.Host.Start();
            m.Send("{\"t\":\"armed\",\"match\":1}");
            w.Run(200);
            long seenBeforeLobby = m.LatestRev;
            m.SendStats(seenBeforeLobby, "racing", 0);
            ann.Host.ReportLocalStage(GameStage.Racing, 0);
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Racing && ann.Snap.Find(1).Stage == GameStage.Racing; }, 3000), "racing");

            ann.Host.ReturnToLobby();
            long lobbyRev = ann.Snap.Revision;
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "lobby");
            Check.Equal(GameStage.Booted, ann.Snap.Find(0).Stage, "the host's own old stage is not trusted");
            Check.Equal(GameStage.Booted, ann.Snap.Find(1).Stage, "nor the guest's");
            Check.Equal(Texts.WaitingForOnlineRace("Ann"), ann.Host.WhyNotStart(), "host must ask again");
            ann.Host.ReportLocalStage(GameStage.AskedForAddress, 50);
            Check.Equal(Texts.WaitingForOnlineRace("Manny"), ann.Host.WhyNotStart(), "now the guest");

            // A report that is still about the time before the lobby snapshot: ignored for the gate.
            m.SendStats(seenBeforeLobby, "waiting", 0);
            m.Send("{\"t\":\"stage\",\"seen\":" + seenBeforeLobby + ",\"stage\":\"linked\",\"wait_ms\":0}");
            w.Run(300);
            Check.Equal(Texts.WaitingForOnlineRace("Manny"), ann.Host.WhyNotStart(), "a stale 'waiting' does not open the gate");
            Check.Equal(GameStage.Booted, ann.Snap.Find(1).Stage, "shown as booted");
            ann.Host.Start();
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "so Start does nothing");

            // Claiming to have seen the future is cut down to what exists.
            m.SendStats(lobbyRev, "booted", 0);
            w.Run(200);
            Check.Equal(Texts.WaitingForOnlineRace("Manny"), ann.Host.WhyNotStart(), "fresh report, really booted");
            m.SendStats(m.LatestRev, "waiting", 0);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 2000), "fresh 'waiting' opens the gate");
        }

        private static void StaleLinks()
        {
            RoomCreated rc;
            World w = World.Room(25, out rc, "Ann");
            Player ann = w.HostPlayer;
            ManualGuest a = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, a.Join(rc.Invite, ManualGuest.Hello("Abe")).Outcome, "Abe joined");
            Check.Equal(1, a.Slot, "slot 1");
            w.Run(200);
            // A report about a slot nobody holds, about itself, and repeated: all dropped.
            a.SendStats(a.LatestRev, "waiting", 0, 2, 1, 2, 9);
            w.Run(200);
            Check.Equal(LinkPath.Direct, ann.Snap.Find(1).LinkTo(0).Path, "Abe's link to the host counts");
            Check.IsNull(ann.Snap.Find(1).LinkTo(2), "no report about an empty slot");
            Check.Equal(1, ann.Snap.Find(1).Links.Length, "exactly one report");

            Player cat = w.Add("Cat");
            Check.True(w.JoinAndWait(cat, rc.Invite).Joined, "Cat joined");
            Check.Equal(2, cat.Client.MySlot, "slot 2");
            long catJoinRev = ann.Snap.Revision;
            // Abe "knows" slot 2 is connected, but has not yet seen the snapshot that lists Cat.
            a.SendStats(catJoinRev - 1, "waiting", 0, 2);
            w.Run(300);
            Check.Equal(LinkPath.None, ann.Snap.Find(1).LinkTo(2).Path, "a report older than the member is not believed");
            a.SendStats(a.LatestRev, "waiting", 0, 2);
            w.Run(300);
            Check.Equal(LinkPath.Direct, ann.Snap.Find(1).LinkTo(2).Path, "believed once Abe has seen Cat in a snapshot");

            // Cat goes; someone else takes slot 2. Abe's old claim must not carry over.
            cat.Client.Leave();
            w.Run(300);
            Check.Equal(2, ann.Snap.Members.Length, "Cat gone");
            long revWithoutCat = a.LatestRev;
            Player dee = w.Add("Dee");
            Check.True(w.JoinAndWait(dee, rc.Invite).Joined, "Dee joined");
            Check.Equal(2, dee.Client.MySlot, "Dee got slot 2");
            w.Run(300);
            Check.Equal(LinkPath.None, ann.Snap.Find(1).LinkTo(2).Path, "the claim about the old holder is gone");
            a.SendStats(revWithoutCat, "waiting", 0, 2);
            w.Run(300);
            Check.Equal(LinkPath.None, ann.Snap.Find(1).LinkTo(2).Path, "and a late copy of it is not believed");
            Check.Equal(Texts.StillConnecting("Abe", "Dee"), ann.Host.WhyNotStart(), "so the pair blocks the start");
        }

        private static void GarbageFromGuest()
        {
            RoomCreated rc;
            World w = World.Room(26, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            ManualGuest m = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, m.Join(rc.Invite, ManualGuest.Hello("Mal")).Outcome, "joined");
            w.Run(200);
            string big = "{\"t\":\"stats\",\"pad\":\"" + new string('x', 15000) + "\"}";
            string[] junk =
            {
                "", "null", "42", "[]", "{", "{\"t\":5}", "{\"t\":\"unknown\"}", "{\"t\":\"room\",\"rev\":999,\"members\":[]}",
                "{\"t\":\"go\",\"match\":7}", "{\"t\":\"closed\",\"reason\":\"host_left\"}", "{\"t\":\"notice\",\"kind\":\"left\",\"slot\":1}",
                "{\"t\":\"stats\",\"seen\":\"x\",\"stage\":7,\"wait_ms\":-5,\"speed\":999999,\"links\":\"no\"}",
                "{\"t\":\"stats\",\"links\":[1,null,{\"to\":-1},{\"to\":99},{\"to\":0,\"path\":\"warp\",\"rtt\":-99,\"loss\":500}]}",
                "{\"t\":\"stage\",\"stage\":\"racing\",\"seen\":9999999999999}",
                "{\"t\":\"armed\",\"match\":99}", big
            };
            for (int i = 0; i < junk.Length; i++) m.Send(junk[i]);
            w.Run(500);
            RoomSnapshot s = ann.Snap;
            Sane(s, "after garbage");
            Check.Equal(3, s.Members.Length, "nobody was removed");
            Check.Equal(RoomPhase.Lobby, s.Phase, "phase untouched");
            Check.Equal(0, s.Match, "match untouched");
            Check.Equal(0, ann.H.Gos.Count, "no Go");
            Check.Equal(0, P(w, "Ben").C.Closes.Count, "nobody was closed");
            RoomMember mal = s.Find(m.Slot);
            Check.True(mal.GameSpeedPercent <= 1000, "speed capped");
            Check.True(mal.WaitingMs >= 0, "wait not negative");
            Check.Equal(LinkPath.None, mal.LinkTo(0).Path, "an unknown path word is no path");
            // The room still works.
            Check.True(P(w, "Ben").Client.InRoom, "the other guest is untouched");
            int malSlot = m.Slot;
            m.Send("{\"t\":\"leave\"}");
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 2; }, 2000), "a proper leave is honoured");
            Check.NotNull(ann.H.FindNotice(RoomWords.KindLeft, malSlot), "with a notice");
            Check.NotNull(Notice(w, P(w, "Ben").C, RoomWords.KindLeft, malSlot), "which the other guest gets too");
        }

        private static void QuietMember()
        {
            RoomCreated rc;
            World w = World.Room(27, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            ManualGuest m = new ManualGuest(w);
            Check.Equal(JoinOutcome.Joined, m.Join(rc.Invite, ManualGuest.Hello("Mute")).Outcome, "joined");
            int slot = m.Slot;
            long t0 = w.Clock.NowMs;
            // Its overlay answers, but its room client never says a word.
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 2; }, 20000), "dropped");
            long took = w.Clock.NowMs - t0;
            Check.True(took >= RoomTimings.MemberQuietLobbyMs - 100 && took <= RoomTimings.MemberQuietLobbyMs + 500, "after the quiet limit (" + took + " ms)");
            RoomNotice n = ann.H.FindNotice(RoomWords.KindLost, slot);
            Check.NotNull(n, "notice lost");
            Check.Equal(Texts.Lost("Mute"), n.Text, "text");
            Check.True(w.Until(delegate { return m.Count("closed") == 1; }, 2000), "it is told");
            Check.Equal("dropped", m.Last("closed").GetString("reason", null), "reason dropped");
            Check.True(ann.Log.Contains("Player " + (slot + 1) + " lost connection (its app stopped reporting)."), "the log says why");
            Check.NotNull(Notice(w, P(w, "Ben").C, RoomWords.KindLost, slot), "the others are told");
            Check.True(P(w, "Ben").Log.Contains("Player " + (slot + 1) + " lost connection (its app stopped reporting)."), "same line in a guest's log");

            // During a race the limit is longer: a busy PC may report late, and a wrong drop costs that player the race.
            RoomCreated rc2;
            World w2 = World.Room(271, out rc2, "Ann");
            Player ann2 = w2.HostPlayer;
            ManualGuest racer = new ManualGuest(w2);
            Check.Equal(JoinOutcome.Joined, racer.Join(rc2.Invite, ManualGuest.Hello("Racer")).Outcome, "joined");
            w2.Run(200);
            ann2.Host.ReportLocalStage(GameStage.AskedForAddress, 10);
            racer.SendStats(racer.LatestRev, "waiting", 0);
            Check.True(w2.Until(delegate { return ann2.Host.WhyNotStart() == null; }, 3000), "ready, but: " + ann2.Host.WhyNotStart());
            ann2.Host.Start();
            racer.Send("{\"t\":\"armed\",\"match\":1}");
            w2.Run(200);
            ann2.Host.ReportLocalStage(GameStage.Racing, 0);
            racer.SendStats(racer.LatestRev, "racing", 0);
            Check.True(w2.Until(delegate { return ann2.Snap.Phase == RoomPhase.Racing && ann2.Snap.Find(1).Stage == GameStage.Racing; }, 3000), "racing");
            long quietFrom = w2.Clock.NowMs;
            w2.Run(RoomTimings.MemberQuietRacingMs - 1000);
            Check.Equal(2, ann2.Snap.Members.Length, "not dropped at the lobby limit while racing");
            Check.Equal(RoomPhase.Racing, ann2.Snap.Phase, "still racing");
            Check.True(w2.Until(delegate { return ann2.Snap.Members.Length == 1; }, 3000), "dropped at the racing limit");
            long quietFor = w2.Clock.NowMs - quietFrom;
            Check.True(quietFor >= RoomTimings.MemberQuietRacingMs - 300 && quietFor <= RoomTimings.MemberQuietRacingMs + 500, "after about 20 s (" + quietFor + " ms)");
            Check.Equal(RoomPhase.Racing, ann2.Snap.Phase, "the host may finish the race");
            Check.Equal(Texts.RaceGoesOnLost("Racer"), ann2.H.FindNotice(RoomWords.KindLost, 1).Text, "and is told");
        }

        private static void GuestLeaves()
        {
            RoomCreated rc;
            World w = World.Room(28, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            int nextEpoch = 4;
            for (int phase = 0; phase < 3; phase++)
            {
                string what = phase == 0 ? "lobby" : (phase == 1 ? "linking" : "racing");
                int matchBefore = ann.Snap.Match;
                if (phase >= 1) w.StartMatch();
                if (phase == 2) Race(w);
                int annNotices = ann.H.Notices.Count;
                int benNotices = ben.C.Notices.Count;
                int closes = cat.C.Closes.Count;
                cat.Client.Leave();
                Check.Equal(closes + 1, cat.C.Closes.Count, what + ": Closed at once");
                Check.Equal(RoomCloseReason.YouLeft, cat.C.LastClose.Reason, what + ": you left");
                Check.Equal(Texts.YouLeft, cat.C.LastClose.Text, what + ": text");
                Check.False(cat.Client.InRoom, what + ": not in room");
                Check.IsNull(cat.Client.Snapshot, what + ": no snapshot");
                Check.Equal(-1, cat.Client.MySlot, what + ": no slot");
                Check.Equal(-1, cat.Overlay.MySlot, what + ": overlay session left");
                w.WaitConverged(what + ": after Cat left");

                RoomSnapshot s = ann.Snap;
                Sane(s, what);
                Check.Equal(2, s.Members.Length, what + ": two left");
                Check.IsNull(s.Find(2), what + ": slot freed");
                Check.Equal(phase == 0 ? RoomPhase.Lobby : (phase == 1 ? RoomPhase.Linking : RoomPhase.Racing), s.Phase, what + ": the other two go on");
                Check.Equal(phase == 0 ? matchBefore : matchBefore + 1, s.Match, what + ": match number");
                Check.True(ann.Host.InRoom && ben.Client.InRoom, what + ": the room is kept");
                string text = phase == 2 ? Texts.RaceGoesOnLeft("Cat") : Texts.Left("Cat");
                RoomNotice n = ann.H.FindNotice(RoomWords.KindLeft, 2);
                Check.True(ann.H.Notices.Count > annNotices && n != null, what + ": host notice");
                Check.Equal(text, n.Text, what + ": host notice text");
                Check.Equal("Cat", n.Name, what + ": notice name");
                w.Until(delegate { return ben.C.CountNotices(RoomWords.KindLeft) == phase + 1; }, 3000);
                n = ben.C.FindNotice(RoomWords.KindLeft, 2);
                Check.True(ben.C.Notices.Count > benNotices && n != null, what + ": guest notice");
                Check.Equal(phase + 1, ben.C.CountNotices(RoomWords.KindLeft), what + ": one 'left' notice per leave");
                Check.Equal(text, n.Text, what + ": guest notice text");
                Check.Equal(0, ben.C.Closes.Count, what + ": Ben stays");
                if (phase > 0)
                {
                    ann.Host.ReturnToLobby();
                    w.WaitConverged(what + ": lobby");
                    Check.Equal(Texts.WaitingForOnlineRace("Ann"), ann.Host.WhyNotStart(), what + ": everyone must get ready again");
                    Check.Equal(GameStage.Booted, ben.Client.Snapshot.Find(1).Stage, what + ": stages reset");
                }

                JoinFinished f = w.JoinAndWait(cat, rc.Code);
                Check.True(f.Joined, what + ": Cat can come back (" + f.Code + ")");
                Check.Equal(2, f.Slot, what + ": lowest free slot");
                w.WaitConverged(what + ": Cat back");
                Check.Equal(nextEpoch, ann.Snap.Find(2).Epoch, what + ": a fresh epoch for every join");
                nextEpoch++;
                Check.True(w.Until(delegate { return w.Converged() && ann.Snap.AllPairsVerified(); }, 10000), what + ": verified again");
            }
            Check.True(ann.Log.Contains("Player 3 left."), "host log");
            Check.True(ben.Log.Contains("Player 3 left."), "guest log, same words");
        }

        private static void HostLeaves()
        {
            for (int phase = 0; phase < 3; phase++)
            {
                string what = phase == 0 ? "lobby" : (phase == 1 ? "linking" : "racing");
                RoomCreated rc;
                World w = World.Room(30 + phase, out rc, "Ann", "Ben", "Cat");
                Player ann = w.HostPlayer;
                Player ben = P(w, "Ben");
                Player cat = P(w, "Cat");
                if (phase >= 1) w.StartMatch();
                if (phase == 2) Race(w);
                ann.Host.Leave();
                Check.Equal(1, ann.H.Closes.Count, what + ": host Closed at once");
                Check.Equal(RoomCloseReason.YouLeft, ann.H.LastClose.Reason, what + ": you left");
                Check.False(ann.Host.InRoom, what + ": host not in room");
                Check.IsNull(ann.Host.Snapshot, what + ": no snapshot");
                Check.Equal(-1, ann.Host.MySlot, what + ": no slot");
                Check.False(ann.Overlay.IsHosting, what + ": overlay stopped hosting");
                Check.IsNull(ann.Overlay.Announcement, what + ": no home-network announcement");
                Check.True(w.Until(delegate { return ben.C.Closes.Count == 1 && cat.C.Closes.Count == 1; }, 2000), what + ": guests closed quickly");
                Check.Equal(RoomCloseReason.HostClosed, ben.C.LastClose.Reason, what + ": host closed");
                Check.Equal(Texts.HostClosed, ben.C.LastClose.Text, what + ": text");
                Check.Equal(RoomCloseReason.HostClosed, cat.C.LastClose.Reason, what + ": host closed (2)");
                Check.False(ben.Client.InRoom, what + ": guest not in room");
                Check.Equal(-1, ben.Overlay.MySlot, what + ": guest overlay left");
                ann.Host.Leave();
                ben.Client.Leave();
                w.Run(500);
                Check.Equal(1, ann.H.Closes.Count, what + ": leaving twice does nothing");
                Check.Equal(1, ben.C.Closes.Count, what + ": leaving a closed room does nothing");

                // The same objects make and join a new room.
                RoomCreated again = w.Create(ann);
                Check.NotEqual(rc.Invite, again.Invite, what + ": a new room has new room bits or the test is unlucky");
                Check.True(w.JoinAndWait(ben, again.Invite).Joined, what + ": Ben joins the new room");
                Check.Equal(1, ben.Client.MySlot, what + ": slot 1 in the new room");
                Check.Equal(2, ann.Snap.Find(1).Epoch, what + ": epochs start again in a new room");
                Check.Equal(0, ann.Snap.Match, what + ": match starts again");
            }

            // The goodbye never arrives: guests notice by silence.
            RoomCreated rc2;
            World w2 = World.Room(34, out rc2, "Ann", "Ben");
            Player host = w2.HostPlayer;
            Player guest = P(w2, "Ben");
            w2.Net.SetBlocked(host.Overlay, guest.Overlay, true);
            host.Host.Leave();
            long t0 = w2.Clock.NowMs;
            Check.True(w2.Until(delegate { return guest.C.Closes.Count == 1; }, 15000), "closed by silence");
            Check.Equal(RoomCloseReason.HostLost, guest.C.LastClose.Reason, "host lost");
            Check.Equal(Texts.HostLost, guest.C.LastClose.Text, "text");
            Check.True(w2.Clock.NowMs - t0 >= Proto.PeerSilenceMs - 50, "after the silence limit");
        }

        private static void GuestVanishes()
        {
            for (int phase = 0; phase < 3; phase += 2)
            {
                string what = phase == 0 ? "lobby" : "racing";
                RoomCreated rc;
                World w = World.Room(40 + phase, out rc, "Ann", "Ben", "Cat");
                Player ann = w.HostPlayer;
                Player ben = P(w, "Ben");
                Player cat = P(w, "Cat");
                if (phase == 2)
                {
                    w.StartMatch();
                    Race(w);
                }
                long t0 = w.Clock.NowMs;
                cat.Overlay.Kill();
                cat.Vanished = true;
                w.Run(Proto.PeerSilenceMs - 500);
                Check.Equal(3, ann.Snap.Members.Length, what + ": not dropped early");
                Check.True(w.Until(delegate { return ann.Snap.Members.Length == 2; }, 3000), what + ": dropped");
                long took = w.Clock.NowMs - t0;
                Check.True(took >= Proto.PeerSilenceMs - 20 && took <= Proto.PeerSilenceMs + 300, what + ": after 8 seconds of silence (" + took + " ms)");
                w.WaitConverged(what + ": after the drop");
                Check.Equal(phase == 0 ? RoomPhase.Lobby : RoomPhase.Racing, ann.Snap.Phase, what + ": the other two go on");
                string text = phase == 0 ? Texts.Lost("Cat") : Texts.RaceGoesOnLost("Cat");
                RoomNotice n = ann.H.FindNotice(RoomWords.KindLost, 2);
                Check.NotNull(n, what + ": host notice");
                Check.Equal(text, n.Text, what + ": host text");
                n = Notice(w, ben.C, RoomWords.KindLost, 2);
                Check.NotNull(n, what + ": guest notice");
                Check.Equal(text, n.Text, what + ": guest text");
                Check.Equal(0, ann.H.CountNotices(RoomWords.KindLeft), what + ": 'lost', not 'left'");
                Check.True(ann.Log.Contains("Player 3 lost connection (no data for 8 seconds)."), what + ": host log");
                Check.True(ben.Log.Contains("Player 3 lost connection (no data for 8 seconds)."), what + ": guest log, same words");
                Check.True(ben.Client.InRoom, what + ": the room goes on");
                if (phase == 2) Check.False(ben.Log.Contains("Match 1: back in the lobby."), "guest log: not back in the lobby");
            }
        }

        private static void HostVanishes()
        {
            RoomCreated rc;
            World w = World.Room(43, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            w.StartMatch();
            long t0 = w.Clock.NowMs;
            ann.Overlay.Kill();
            ann.Vanished = true;
            Check.True(w.Until(delegate { return ben.C.Closes.Count == 1 && cat.C.Closes.Count == 1; }, 12000), "both guests closed");
            long took = w.Clock.NowMs - t0;
            Check.True(took >= Proto.PeerSilenceMs - 20 && took <= Proto.PeerSilenceMs + 300, "after 8 seconds (" + took + " ms)");
            Check.Equal(RoomCloseReason.HostLost, ben.C.LastClose.Reason, "host lost");
            Check.Equal(Texts.HostLost, ben.C.LastClose.Text, "text");
            Check.False(cat.Client.InRoom, "not in room");
            Check.Equal(-1, cat.Overlay.MySlot, "overlay left");
            // And a guest can go on to another room.
            Player eve = w.Add("Eve");
            RoomCreated other = w.Create(eve);
            Check.True(w.JoinAndWait(ben, other.Invite).Joined, "Ben joins another room");
        }

        private static void RejoinAfterDrop()
        {
            RoomCreated rc;
            World w = World.Room(44, out rc, "Ann", "Ben", "Cat", "Dee");
            Player ann = w.HostPlayer;
            Player cat = P(w, "Cat");
            cat.Overlay.Kill();
            cat.Vanished = true;
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 3; }, 12000), "Cat dropped");
            Check.IsNull(ann.Snap.Find(2), "slot 2 free");
            Player cat2 = w.Restart(cat);
            JoinFinished f = w.JoinAndWait(cat2, rc.Code);
            Check.True(f.Joined, "Cat's restarted app joins (" + f.Code + ")");
            Check.Equal(2, f.Slot, "lowest free slot: its old one");
            w.WaitConverged("Cat back");
            RoomSnapshot s = ann.Snap;
            Sane(s, "after rejoin");
            Check.Equal(5, s.Find(2).Epoch, "a new epoch, never the old one (4 were used)");
            Check.Equal("Cat", s.Find(2).Name, "same name");
            Check.Equal(5, P(w, "Dee").Client.Snapshot.Find(2).Epoch, "the others learn the new epoch");
            Check.True(w.Until(delegate { return w.Converged() && ann.Snap.AllPairsVerified(); }, 10000), "all pairs verified with the new member");
            w.StartMatch();
            Check.Equal(1, cat2.C.Gos.Count, "and it races");
        }

        private static void RejoinEarly()
        {
            RoomCreated rc;
            World w = World.Room(45, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Player cat = P(w, "Cat");
            w.StartMatch();
            w.LinkAll("");

            // Cat's app crashes on the link screen and is started again within a second.
            cat.Overlay.Kill();
            cat.Vanished = true;
            w.Run(700);
            Check.Equal(3, ann.Snap.Members.Length, "the host has not noticed yet");
            Player cat2 = w.Restart(cat);
            JoinFinished f = w.JoinAndWait(cat2, rc.Invite);
            Check.True(f.Joined, "the restarted app gets back in instead of 'already started' (" + f.Code + ")");
            Check.Equal(2, f.Slot, "its old slot");
            w.WaitConverged("after the early rejoin");
            RoomSnapshot s = ann.Snap;
            Sane(s, "early rejoin");
            Check.Equal(3, s.Members.Length, "three members, not four");
            Check.Equal("Cat", s.Find(2).Name, "not 'Cat (2)'");
            Check.Equal(4, s.Find(2).Epoch, "new epoch");
            Check.Equal(RoomPhase.Linking, s.Phase, "nobody else is disturbed");
            Check.Equal(GameStage.Linked, s.Find(1).Stage, "stages are kept");
            RoomNotice n = Notice(w, ben.C, RoomWords.KindLost, 2);
            Check.NotNull(n, "the others are told the old one was lost");
            Check.Equal(Texts.Lost("Cat"), n.Text, "text");
            Check.True(ann.Log.Contains("Player 3 lost connection (it joined again)."), "host log says why");
            Check.NotNull(Notice(w, ben.C, RoomWords.KindJoined, 2), "and that it joined");
            Check.True(w.Until(delegate { return cat2.C.Gos.Count == 1; }, 3000), "the start is released for the newcomer too: its game can link up");
            Check.Equal(1, cat2.C.Gos[0], "for the match that is on");
            Check.Equal(1, ben.C.Gos.Count, "and for nobody a second time");
            Check.Equal(1, ann.H.Gos.Count, "nor for the host");
            w.Run(10000);
            Check.Equal(3, ann.Snap.Members.Length, "nothing is dropped later");
            Check.True(cat2.Client.InRoom, "still in");

            // The same during the race: the others race on, and the door is closed until the next lobby.
            w.ReportAll(GameStage.Racing);
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Racing && w.Converged(); }, 5000), "racing");
            cat2.Overlay.Kill();
            cat2.Vanished = true;
            w.Run(700);
            Player cat3 = w.Restart(cat2);
            f = w.JoinAndWait(cat3, rc.Invite);
            Check.Equal(RefuseCode.Closed, f.Code, "nobody can come into a running race");
            Check.Equal(RoomPhase.Racing, ann.Snap.Phase, "which goes on");
            Check.Equal(2, ann.Snap.Members.Length, "without the old one");
            Check.True(w.Until(delegate { return ben.C.CountNotices(RoomWords.KindLost) == 2; }, 3000), "the others are told");
            Check.Equal(Texts.RaceGoesOnLost("Cat"), Notice(w, ben.C, RoomWords.KindLost, 2).Text, "text");
            ann.Host.ReturnToLobby();
            w.WaitConverged("lobby");
            Check.True(w.JoinAndWait(cat3, rc.Invite).Joined, "then it can");
        }

        private static void LinkingSlow()
        {
            RoomCreated rc;
            World w = World.Room(46, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            w.StartMatch();
            long t0 = w.Clock.NowMs;
            w.Run(Proto.LinkingWarnMs - 3000);
            Check.Equal(0, ann.H.CountNotices(RoomWords.KindWarning), "no warning yet");
            Check.True(w.Until(delegate { return ann.H.CountNotices(RoomWords.KindWarning) == 1; }, 4000), "warning");
            Check.True(w.Clock.NowMs - t0 >= Proto.LinkingWarnMs - 2100 && w.Clock.NowMs - t0 <= Proto.LinkingWarnMs + 100, "about 60 s after Start");
            Check.Equal(Texts.LinkingSlow, ann.H.FindNotice(RoomWords.KindWarning, -1).Text, "text");
            w.Run(30000);
            Check.Equal(1, ann.H.CountNotices(RoomWords.KindWarning), "only once");
            Check.Equal(1, ben.C.CountNotices(RoomWords.KindWarning), "guest got it once");
            Check.Equal(Texts.LinkingSlow, ben.C.FindNotice(RoomWords.KindWarning, -1).Text, "guest text");
            Check.Equal(RoomPhase.Linking, ann.Snap.Phase, "nothing else happens");
            Check.Equal(2, ann.Snap.Members.Length, "nobody dropped while waiting");
            Check.True(ben.Log.Contains("Match 1: linking is taking longer than usual."), "guest log");
        }

        private static void AutoStart()
        {
            RoomCreated rc;
            World w = World.Room(47, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            Check.False(ann.Snap.Settings.AutoStart, "off by default");
            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 5000), "ready");
            w.Run(5000);
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "ready, but the host waits for late friends");

            ben.Client.ReportLocalStage(GameStage.Booted, 0);
            w.Run(500);
            RoomSettings s = ann.Snap.Settings.Clone();
            s.AutoStart = true;
            ann.Host.SetSettings(s);
            w.Run(5000);
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "auto start waits for everyone");
            ben.Client.ReportLocalStage(GameStage.AskedForAddress, 5);
            Check.True(w.Until(delegate { return ann.Host.WhyNotStart() == null; }, 2000), "ready now");
            long t0 = w.Clock.NowMs;
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Linking; }, 5000), "started by itself");
            long waited = w.Clock.NowMs - t0;
            Check.True(waited >= Proto.AutoStartDelayMs - 10 && waited <= Proto.AutoStartDelayMs + 100, "after 1500 ms of being ready (" + waited + ")");
            Check.Equal(1, ann.Snap.Match, "match 1");
            Check.True(w.Until(delegate { return ben.C.Gos.Count == 1; }, 3000), "go");

            ann.Host.ReturnToLobby();
            w.Run(6000);
            Check.Equal(RoomPhase.Lobby, ann.Snap.Phase, "no restart on stale stages");
            Check.Equal(1, ann.Snap.Match, "still match 1");
            w.ReportAll(GameStage.AskedForAddress);
            Check.True(w.Until(delegate { return ann.Snap.Phase == RoomPhase.Linking && ann.Snap.Match == 2; }, 5000), "next match starts by itself once everyone is ready again");
        }

        private static void Settings()
        {
            RoomCreated rc;
            World w = World.Room(48, out rc, "Ann", "Ben");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            RoomSettings d = ben.Client.Snapshot.Settings;
            Check.True(d.DuplicateSend && d.Barrier == BarrierMode.HoldDhcp && !d.AutoStart && !d.StrictPorts && d.InputDelayFrames == Proto.DefaultInputDelay && !d.RequireSameDolphin, "defaults");
            RoomSettings s = new RoomSettings();
            s.DuplicateSend = false;
            s.Barrier = BarrierMode.HoldFrames;
            s.StrictPorts = true;
            s.InputDelayFrames = 99;
            long rev = ann.Snap.Revision;
            ann.Host.SetSettings(s);
            Check.Equal(rev + 1, ann.Snap.Revision, "a new snapshot at once");
            s.StrictPorts = false;
            Check.True(ann.Snap.Settings.StrictPorts, "the room keeps its own copy");
            w.WaitConverged("settings");
            RoomSettings got = ben.Client.Snapshot.Settings;
            Check.False(got.DuplicateSend, "dup_send");
            Check.Equal(BarrierMode.HoldFrames, got.Barrier, "barrier");
            Check.True(got.StrictPorts, "strict_ports");
            Check.Equal(Proto.MaxInputDelay, got.InputDelayFrames, "input_delay is capped");
            rev = ann.Snap.Revision;
            RoomSettings same = ann.Snap.Settings.Clone();
            ann.Host.SetSettings(same);
            Check.Equal(rev, ann.Snap.Revision, "the same settings again: no new snapshot");
            Check.Throws<ArgumentNullException>(delegate { ann.Host.SetSettings(null); }, "null settings");
        }

        private static void NumbersRateLimit()
        {
            RoomCreated rc;
            World w = World.Room(49, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            w.ReportAll(GameStage.AskedForAddress);
            w.Run(2000);
            long rev = ann.Snap.Revision;
            int count = ann.H.Snapshots.Count;
            w.Run(20000);
            long sent = ann.Snap.Revision - rev;
            Check.True(sent <= 21, "numbers alone: at most one snapshot a second (" + sent + " in 20 s)");
            Check.True(sent >= 4, "but a heartbeat at least every 5 s (" + sent + " in 20 s)");
            Check.Equal(sent, (long)(ann.H.Snapshots.Count - count), "one SnapshotChanged per revision");
            for (int i = 1; i < ann.H.Snapshots.Count; i++)
            {
                Check.Equal(ann.H.Snapshots[i - 1].Revision + 1, ann.H.Snapshots[i].Revision, "revisions go up by one");
            }
            // Anything that is not just a number goes out at once.
            rev = ann.Snap.Revision;
            ann.Host.ReportLocalStage(GameStage.Searching, 0);
            Check.Equal(rev + 1, ann.Snap.Revision, "a stage change is published in the same call");
            ann.Host.ReportLocalStage(GameStage.Searching, 0);
            Check.Equal(rev + 1, ann.Snap.Revision, "the same stage again is not");
            Player ben = P(w, "Ben");
            long t0 = w.Clock.NowMs;
            ben.Client.ReportLocalStage(GameStage.Booted, 0);
            Check.True(w.Until(delegate { return ann.Snap.Find(1).Stage == GameStage.Booted; }, 100), "a guest's stage change arrives at once, not with the next stats");
            Check.True(w.Clock.NowMs - t0 < 50, "within a few milliseconds");
            // Guests never see a revision twice or go backwards.
            Player cat = P(w, "Cat");
            for (int i = 1; i < cat.C.Snapshots.Count; i++)
            {
                Check.True(cat.C.Snapshots[i].Revision > cat.C.Snapshots[i - 1].Revision, "guest revisions strictly increase");
            }
            Check.Equal(0L, cat.C.Snapshots[0].Revision, "the first is the stand-in made from the join answer");
            Check.Equal(2, cat.C.Snapshots[0].Members.Length, "holding the host and me");
        }

        private static int IndexOf(List<string> calls, string text, int from)
        {
            for (int i = Math.Max(from, 0); i < calls.Count; i++) if (calls[i] == text) return i;
            return -1;
        }

        private static int IndexOfPrefix(List<string> calls, string prefix, int from)
        {
            for (int i = Math.Max(from, 0); i < calls.Count; i++) if (calls[i].StartsWith(prefix, StringComparison.Ordinal)) return i;
            return -1;
        }

        private static void Ordering()
        {
            World w = new World(50);
            Player ann = w.Add("Ann");
            RoomCreated rc = w.Create(ann);
            Player ben = w.Add("Ben");
            Check.True(w.JoinAndWait(ben, rc.Invite).Joined, "joined");
            w.WaitConverged("two");
            List<string> h = ann.Overlay.Calls;
            // Create: hosting first, then the first snapshot, then the overlay hears about it.
            int hosting = IndexOf(h, "StartHosting", 0);
            int snap1 = IndexOf(h, "event host snapshot 1", 0);
            int peers0 = IndexOfPrefix(h, "SetPeers", 0);
            Check.True(hosting >= 0 && hosting < snap1 && snap1 < peers0, "create: StartHosting, SnapshotChanged, SetPeers");
            // Join: accept, then the snapshot event, then SetPeers, then the snapshot goes to the guest.
            int accept = IndexOf(h, "AcceptHello 1", 0);
            int snap2 = IndexOf(h, "event host snapshot 2", 0);
            int peers1 = IndexOf(h, "SetPeers 1", snap2);
            int room = IndexOf(h, "SendControl 1 room", accept);
            Check.True(accept >= 0 && accept < snap2 && snap2 < peers1 && peers1 < room, "join: AcceptHello, SnapshotChanged, SetPeers, room message");
            Check.Equal(-1, IndexOf(h, "SendControl 1 room", 0) < accept ? IndexOf(h, "SendControl 1 room", 0) : -1, "nothing is sent to a guest before it is accepted");
            int notice = IndexOf(h, "SendControl 1 notice", 0);
            Check.Equal(-1, notice, "the newcomer is not told that it joined");

            // Guest: join result, stand-in snapshot, then real snapshots: event, SetPeers, in that order.
            List<string> g = ben.Overlay.Calls;
            int join = IndexOfPrefix(g, "BeginJoin", 0);
            int s0 = IndexOf(g, "event client snapshot 0", 0);
            int gp = IndexOf(g, "SetPeers 0", s0);
            int gm = IndexOf(g, "SetMatch 0", s0);
            Check.True(join >= 0 && join < s0 && s0 < gp && gp < gm, "guest: BeginJoin, stand-in snapshot, SetPeers, SetMatch");

            w.StartMatch();
            w.Run(200);
            long linkingRev = -1;
            for (int i = 0; i < ann.H.Snapshots.Count; i++) if (ann.H.Snapshots[i].Phase == RoomPhase.Linking) { linkingRev = ann.H.Snapshots[i].Revision; break; }
            int hs = IndexOf(h, "event host snapshot " + linkingRev, 0);
            int hp = IndexOf(h, "SetPeers 1", hs);
            int hm = IndexOf(h, "SetMatch 1", hs);
            int hr = IndexOf(h, "SendControl 1 room", hs);
            int hstart = IndexOf(h, "SendControl 1 notice", hr);
            int hgo = IndexOf(h, "SendControl 1 go", hs);
            int hev = IndexOf(h, "event host go 1", hs);
            Check.True(hs >= 0 && hs < hp && hp < hm && hm < hr && hr < hstart && hstart < hgo && hgo < hev,
                "host start: SnapshotChanged, SetPeers, SetMatch, room, notice, go, Go event");

            int gs = IndexOf(g, "event client snapshot " + linkingRev, 0);
            int gsp = IndexOf(g, "SetPeers 0", gs);
            int gsm = IndexOf(g, "SetMatch 1", gs);
            int ga = IndexOf(g, "SendControl 0 armed", gs);
            int gg = IndexOf(g, "event client go 1", gs);
            Check.True(gs >= 0 && gs < gsp && gsp < gsm && gsm < ga && ga < gg, "guest start: SnapshotChanged, SetPeers, SetMatch, armed, Go");
            Check.Equal(-1, IndexOf(g, "SendControl 0 armed", 0) < gs ? IndexOf(g, "SendControl 0 armed", 0) : -1, "no 'armed' before the match changed");

            // Leaving: goodbye, then the session, then Closed.
            ben.Client.Leave();
            int leave = IndexOf(g, "SendControl 0 leave", 0);
            int session = IndexOf(g, "LeaveSession", 0);
            Check.True(leave >= 0 && leave < session, "guest leave: leave message, then LeaveSession");
            w.Run(300);
            ann.Host.Leave();
            int lan = IndexOf(h, "SetLanAnnouncement null", 0);
            int hsession = IndexOf(h, "LeaveSession", 0);
            Check.True(lan >= 0 && lan < hsession, "host leave: announcement off, then LeaveSession");
        }

        private static void SharedOverlay()
        {
            RoomCreated rc;
            World w = World.Room(51, out rc, "Ann", "Ben", "Cat");
            Player ann = w.HostPlayer;
            Player ben = P(w, "Ben");
            w.StartMatch();
            w.ReportAll(GameStage.Linked);
            w.Run(1000);
            ann.Host.ReturnToLobby();
            P(w, "Cat").Client.Leave();
            w.Run(1000);
            // The object that is not in use heard every overlay event and did nothing.
            Check.Equal(0, ann.C.EventCount, "the host app's guest object raised nothing");
            Check.False(ann.Client.InRoom || ann.Client.IsJoining, "and is idle");
            Check.Equal(-1, ann.Client.MySlot, "no slot");
            Check.IsNull(ann.Client.Snapshot, "no snapshot");
            Check.Equal(0, ben.H.EventCount, "a guest app's host object raised nothing");
            Check.False(ben.Host.InRoom, "and is idle");
            Check.Equal(Texts.WaitingForFriend, ben.Host.WhyNotStart(), "WhyNotStart outside a room");
            ben.Host.Start();
            ben.Host.ReturnToLobby();
            ben.Host.Leave();
            ben.Host.ReportLocalStage(GameStage.Racing, 0);
            ann.Client.Leave();
            ann.Client.CancelJoin();
            ann.Client.ReportLocalStage(GameStage.Racing, 0);
            w.Run(500);
            Check.Equal(0, ann.C.EventCount + ben.H.EventCount, "calls in the wrong role do nothing");
            Check.True(ben.Client.InRoom && ann.Host.InRoom, "the room is untouched");
            Check.Throws<InvalidOperationException>(delegate { w.Create(ben); }, "a guest cannot also host");
            w.WaitConverged("still fine");
            // Dispose: says goodbye and unhooks.
            ben.Client.Dispose();
            Check.Equal(1, ben.C.Closes.Count, "Dispose leaves the room");
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 1; }, 2000), "the host sees it go");
            ann.Host.Dispose();
            Check.Equal(1, ann.H.Closes.Count, "host Dispose closes the room");
            Check.False(ann.Overlay.IsHosting, "overlay no longer hosting");
            ann.Host.Tick();
            ben.Client.Tick();
        }

        private static void BrokenHost()
        {
            World w = new World(52);
            // A "host" that is only an overlay: it accepts, then does whatever the test says.
            FakeOverlay hostNode = w.Net.CreateNode(-1);
            hostNode.Open(new OverlayOptions());
            HostingInfo info = new HostingInfo();
            info.RoomBits = 77;
            info.RoomSecret = new byte[32];
            hostNode.StartHosting(info);
            int nextSlot = 1;
            hostNode.HelloReceived += delegate(HelloRequest r)
            {
                int slot = nextSlot++;
                hostNode.AcceptHello(r, slot, 10 + slot, "{\"code\":\"<b>bad</b>\",\"host_name\":\"<Hosty>\\u0000\",\"match\":4,\"dolphin_differs\":true}");
            };
            JoinTarget target = new JoinTarget();
            target.RoomBits = 77;
            target.EndPoints = new IPEndPoint[] { hostNode.PublicEndPoint, new IPEndPoint(IPAddress.Parse("192.168.250.250"), 47820) };

            // 1. No snapshot ever comes.
            Player g = w.Add("Ben");
            w.Join(g, target, World.Build());
            Check.True(w.Until(delegate { return g.Client.InRoom; }, 3000), "joined");
            RoomSnapshot s = g.Client.Snapshot;
            Check.NotNull(s, "a stand-in snapshot right away");
            Check.Equal(0L, s.Revision, "revision 0");
            Check.Equal("", s.Code, "a code that is not a code is not shown");
            Check.Equal("Hosty", s.Find(0).Name, "host name cleaned");
            Check.Equal(4, s.Match, "match from the join answer");
            Check.Equal(4, g.Overlay.Match, "overlay told");
            Check.Equal(1, g.Client.MySlot, "slot");
            Check.True(s.Me.DolphinDiffers, "flag from the join answer");
            Check.NotNull(g.C.FindNotice(RoomWords.KindWarning, 1), "warned about Dolphin");
            long t0 = w.Clock.NowMs;
            Check.True(w.Until(delegate { return g.C.Closes.Count == 1; }, 15000), "gives up");
            Check.Equal(RoomCloseReason.HostLost, g.C.LastClose.Reason, "host lost");
            long took = w.Clock.NowMs - t0;
            Check.True(took >= RoomTimings.FirstSnapshotTimeoutMs - 200 && took <= RoomTimings.FirstSnapshotTimeoutMs + 200, "after 10 s without a snapshot (" + took + ")");
            Check.Equal(-1, g.Overlay.MySlot, "session left");

            // 2. Garbage, wrong senders, old and odd snapshots.
            Player g2 = w.Add("Cat");
            w.Join(g2, target, World.Build());
            Check.True(w.Until(delegate { return g2.Client.InRoom; }, 3000), "joined");
            int slot2 = g2.Client.MySlot;
            int epoch2 = 10 + slot2;
            Func<long, string, int, string> room = delegate(long rev, string phase, int match)
            {
                return "{\"t\":\"room\",\"rev\":" + rev + ",\"code\":\"\",\"phase\":\"" + phase + "\",\"match\":" + match + ",\"host\":0,\"members\":["
                    + "{\"slot\":0,\"epoch\":1,\"name\":\"Hosty\",\"stage\":\"waiting\",\"ep\":[\"203.0.113.1:47820\"],\"links\":[]},"
                    + "{\"slot\":" + slot2 + ",\"epoch\":" + epoch2 + ",\"name\":\"Cat\",\"stage\":\"idle\",\"ep\":[\"224.0.0.1:1\",\"198.51.100.4:47820\"],\"links\":[]}]}";
            };
            string[] junk = { "", "nope", "[]", "{\"t\":\"room\"}", "{\"t\":\"room\",\"rev\":5,\"members\":[{\"slot\":9}]}", "{\"t\":\"go\"}", "{\"t\":\"go\",\"match\":4}",
                "{\"t\":\"notice\"}", "{\"t\":\"notice\",\"kind\":\"\",\"text\":\"x\"}", "{\"t\":\"stats\"}", "{\"t\":\"what\"}" };
            for (int i = 0; i < junk.Length; i++) hostNode.SendControl(slot2, junk[i]);
            w.Run(300);
            Check.True(g2.Client.InRoom, "garbage from the host is ignored");
            Check.Equal(0L, g2.Client.Snapshot.Revision, "no snapshot taken from it");
            Check.Equal(0, g2.C.Gos.Count, "a go before any snapshot is ignored");
            Check.Equal(1, g2.C.Notices.Count, "only the Dolphin warning so far");

            hostNode.SendControl(slot2, room(7, "lobby", 4));
            w.Run(100);
            Check.Equal(7L, g2.Client.Snapshot.Revision, "first real snapshot");
            hostNode.SendControl(slot2, room(6, "linking", 9));
            hostNode.SendControl(slot2, room(7, "linking", 9));
            w.Run(100);
            Check.Equal(7L, g2.Client.Snapshot.Revision, "older and repeated revisions are ignored");
            Check.Equal(RoomPhase.Lobby, g2.Client.Snapshot.Phase, "still the lobby");
            hostNode.SendControl(slot2, "{\"t\":\"go\",\"match\":4}");
            w.Run(100);
            Check.Equal(0, g2.C.Gos.Count, "go in the lobby is ignored");
            hostNode.SendControl(slot2, room(8, "linking", 5));
            hostNode.SendControl(slot2, "{\"t\":\"go\",\"match\":4}");
            hostNode.SendControl(slot2, "{\"t\":\"go\",\"match\":5}");
            hostNode.SendControl(slot2, "{\"t\":\"go\",\"match\":5}");
            w.Run(100);
            Check.Equal(1, g2.C.Gos.Count, "one Go for the current match, however often it is sent");
            Check.Equal(5, g2.C.Gos[0], "Go(5)");
            Check.Equal(5, g2.Overlay.Match, "overlay told the new match");

            // A notice with markup and control characters, and one too long.
            hostNode.SendControl(slot2, "{\"t\":\"notice\",\"kind\":\"left\",\"slot\":3,\"name\":\"<Zed>\",\"text\":\"Zed\\u0000 left.\\r\\n\",\"match\":5}");
            hostNode.SendControl(slot2, "{\"t\":\"notice\",\"kind\":\"warning\",\"slot\":-7,\"text\":\"" + new string('w', 5000) + "\"}");
            hostNode.SendControl(slot2, "{\"t\":\"notice\",\"kind\":\"lost\",\"slot\":2,\"name\":\"Yan\"}");
            w.Run(100);
            RoomNotice left = g2.C.FindNotice(RoomWords.KindLeft, 3);
            Check.NotNull(left, "notice arrives");
            Check.Equal("Zed left.", left.Text, "text cleaned");
            Check.Equal("Zed", left.Name, "name cleaned");
            RoomNotice warn = g2.C.Notices[g2.C.Notices.Count - 2];
            Check.Equal(RoomTimings.MaxNoticeTextChars, warn.Text.Length, "long text cut");
            Check.Equal(-1, warn.Slot, "odd slot becomes none");
            Check.Equal(Texts.Lost("Yan"), g2.C.FindNotice(RoomWords.KindLost, 2).Text, "a notice without text gets our own words");

            // The overlay is only ever given endpoints worth trying.
            Check.True(g2.Overlay.Calls.Contains("SetPeers 0"), "peers set");

            // 3. A snapshot that no longer lists me: I have been dropped.
            hostNode.SendControl(slot2, "{\"t\":\"room\",\"rev\":9,\"members\":[{\"slot\":0,\"epoch\":1,\"name\":\"Hosty\"}]}");
            Check.True(w.Until(delegate { return g2.C.Closes.Count == 1; }, 1000), "closed");
            Check.Equal(RoomCloseReason.Dropped, g2.C.LastClose.Reason, "dropped");
            Check.Equal(Texts.Dropped, g2.C.LastClose.Text, "text");

            // 4. My slot under another epoch is not me either; and 'closed dropped' says so directly.
            Player g3 = w.Add("Dee");
            w.Join(g3, target, World.Build());
            Check.True(w.Until(delegate { return g3.Client.InRoom; }, 3000), "joined");
            int slot3 = g3.Client.MySlot;
            hostNode.SendControl(slot3, "{\"t\":\"room\",\"rev\":3,\"members\":[{\"slot\":0,\"epoch\":1,\"name\":\"H\"},{\"slot\":" + slot3 + ",\"epoch\":999,\"name\":\"Dee\"}]}");
            Check.True(w.Until(delegate { return g3.C.Closes.Count == 1; }, 1000), "closed");
            Check.Equal(RoomCloseReason.Dropped, g3.C.LastClose.Reason, "dropped (other epoch)");

            Player g4 = w.Add("Eli");
            w.Join(g4, target, World.Build());
            Check.True(w.Until(delegate { return g4.Client.InRoom; }, 3000), "joined");
            hostNode.SendControl(g4.Client.MySlot, "{\"t\":\"closed\",\"reason\":\"dropped\",\"text\":\"whatever\"}");
            Check.True(w.Until(delegate { return g4.C.Closes.Count == 1; }, 1000), "closed");
            Check.Equal(RoomCloseReason.Dropped, g4.C.LastClose.Reason, "closed dropped");
            Check.Equal(Texts.Dropped, g4.C.LastClose.Text, "our own words, not the host's");

            // 5. The host goes quiet at room level although its overlay still answers.
            Player g5 = w.Add("Fay");
            w.Join(g5, target, World.Build());
            Check.True(w.Until(delegate { return g5.Client.InRoom; }, 3000), "joined");
            int slot5 = g5.Client.MySlot;
            hostNode.SendControl(slot5, "{\"t\":\"room\",\"rev\":1,\"members\":[{\"slot\":0,\"epoch\":1,\"name\":\"H\"},{\"slot\":" + slot5 + ",\"epoch\":" + (10 + slot5) + ",\"name\":\"Fay\"}]}");
            t0 = w.Clock.NowMs;
            Check.True(w.Until(delegate { return g5.C.Closes.Count == 1; }, 30000), "closed");
            Check.Equal(RoomCloseReason.HostLost, g5.C.LastClose.Reason, "host lost");
            took = w.Clock.NowMs - t0;
            Check.True(took >= RoomTimings.HostQuietMs - 200 && took <= RoomTimings.HostQuietMs + 200, "after 20 s without a room message (" + took + ")");
        }

        private static void Logs()
        {
            World w = new World(53);
            Player ann = w.Add("Zanzibar");
            RoomCreated rc = w.Create(ann);
            Player ben = w.Add("Quetzal");
            Player cat = w.Add("Xylophone");
            BuildFingerprint other = World.Build();
            other.DolphinSha1 = "5555555555555555555555555555555555555555";
            Check.True(w.JoinAndWait(ben, rc.Code).Joined, "joined by code");
            Check.True(w.JoinAndWait(cat, rc.Invite, other).Joined, "joined by invite");
            Player bad = w.Add("Wolfgang");
            BuildFingerprint wrong = World.Build();
            wrong.PatchVersion = "9.9.9";
            Check.False(w.JoinAndWait(bad, rc.Invite, wrong).Joined, "refused");
            w.StartMatch();
            Race(w);
            cat.Client.Leave();
            w.WaitConverged("Cat left");
            ann.Host.ReturnToLobby();
            w.WaitConverged("lobby");
            w.StartMatch();
            ben.Overlay.Kill();
            ben.Vanished = true;
            Check.True(w.Until(delegate { return ann.Snap.Members.Length == 1; }, 12000), "Ben lost");
            ann.Host.Leave();
            w.Run(500);

            string code = rc.Code;
            string[] secrets = { "Zanzibar", "Quetzal", "Xylophone", "Wolfgang", "203.0.113", "192.168", code, RoomCode.Normalize(code), rc.Invite, rc.Invite.Substring(5), "DDO1" };
            Player[] all = { ann, ben, cat, bad };
            int lines = 0;
            for (int p = 0; p < all.Length; p++)
            {
                string[] log = all[p].Log.Snapshot();
                lines += log.Length;
                for (int i = 0; i < log.Length; i++)
                {
                    for (int k = 0; k < secrets.Length; k++)
                    {
                        if (log[i].IndexOf(secrets[k], StringComparison.OrdinalIgnoreCase) >= 0) Check.Fail("a log line holds a name, an address or a code: \"" + log[i] + "\"");
                    }
                    if (!log[i].EndsWith(".", StringComparison.Ordinal)) Check.Fail("a log line is not a sentence: \"" + log[i] + "\"");
                    if (log[i].IndexOf("|rooms|", StringComparison.Ordinal) < 0) Check.Fail("wrong source: \"" + log[i] + "\"");
                }
            }
            Check.True(lines > 20, "the scenario did log (" + lines + " lines)");
            string[] hostAndGuest =
            {
                "online|rooms|Player 3 joined.", "online|rooms|Match 1: started by the host.", "online|rooms|Match 1: start released.",
                "online|rooms|Match 1: everyone is linked.", "online|rooms|Match 1: the race has begun.", "online|rooms|Player 3 left.",
                "online|rooms|Match 1: back in the lobby.",
                "online|rooms|Match 2: start released.", "online|rooms|Player 3 has a different Dolphin version from the host."
            };
            for (int i = 0; i < hostAndGuest.Length; i++)
            {
                Check.True(ann.Log.Contains(hostAndGuest[i]), "host log has: " + hostAndGuest[i]);
                Check.True(ben.Log.Contains(hostAndGuest[i]) || cat.Log.Contains(hostAndGuest[i]), "a guest's log has the same line: " + hostAndGuest[i]);
            }
            Check.True(ann.Log.Contains("online|rooms|Room opened. You are Player 1 (the host)."), "room opened");
            Check.True(ann.Log.Contains("online|rooms|Player 2 lost connection (no data for 8 seconds)."), "lost with the reason");
            Check.True(ann.Log.Contains("app|rooms|Refused a join from internet: different game files (patch version)."), "refusal in app.log");
            Check.True(ben.Log.Contains("online|rooms|Joined the room as Player 2."), "guest joined");
            Check.True(cat.Log.Contains("online|rooms|The room is over for Player 3: you left."), "guest left");
            Check.True(bad.Log.Contains("online|rooms|Could not join the room (build)."), "guest refused");
        }

        private static void Threads()
        {
            RoomCreated rc;
            World w = World.Room(54, out rc, "Ann", "Ben", "Cat", "Dee");
            Player ann = w.HostPlayer;
            w.StepMs = 5;
            w.Net.SyncEvents = true;
            List<Exception> errors = new List<Exception>();
            bool stop = false;
            System.Threading.ThreadStart reporter = delegate
            {
                try
                {
                    Random rnd = new Random(1);
                    GameStage[] stages = { GameStage.Booted, GameStage.AskedForAddress, GameStage.Searching, GameStage.Linked };
                    while (!System.Threading.Volatile.Read(ref stop))
                    {
                        for (int i = 0; i < w.Players.Count; i++)
                        {
                            Player p = w.Players[i];
                            p.Session.ReportLocalStage(stages[rnd.Next(stages.Length)], rnd.Next(5000));
                            p.Session.ReportLocalGameSpeed(90 + rnd.Next(11));
                            RoomSnapshot s = p.Session.Snapshot;
                            if (s != null && s.Members.Length == 0) throw new InvalidOperationException("empty snapshot");
                        }
                        ann.Host.WhyNotStart();
                    }
                }
                catch (Exception e) { lock (errors) { errors.Add(e); } }
            };
            System.Threading.ThreadStart boss = delegate
            {
                try
                {
                    Random rnd = new Random(2);
                    while (!System.Threading.Volatile.Read(ref stop))
                    {
                        int what = rnd.Next(4);
                        if (what == 0) ann.Host.Start();
                        else if (what == 1) ann.Host.ReturnToLobby();
                        else if (what == 2)
                        {
                            RoomSettings s = new RoomSettings();
                            s.DuplicateSend = rnd.Next(2) == 0;
                            s.AutoStart = rnd.Next(2) == 0;
                            ann.Host.SetSettings(s);
                        }
                        else ann.Host.WhyNotStart();
                        System.Threading.Thread.Sleep(1);
                    }
                }
                catch (Exception e) { lock (errors) { errors.Add(e); } }
            };
            System.Threading.Thread t1 = new System.Threading.Thread(reporter);
            System.Threading.Thread t2 = new System.Threading.Thread(boss);
            t1.IsBackground = true;
            t2.IsBackground = true;
            t1.Start();
            t2.Start();
            System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                // One step, then let real time pass. The made-up clock must not run away from the two
                // real threads: with SyncEvents the thread that happens to be handing out events can be
                // parked by Windows for a few milliseconds, and stepping thousands of 5 ms steps in
                // that time made 12 made-up seconds pass with no event delivered - the host then
                // dropped members as "stopped reporting" (seen in 3 of 20 runs on a busy PC). At most
                // 1500 steps x 5 ms = 7.5 s pass here, below every timeout of the room.
                while (watch.ElapsedMilliseconds < 1500)
                {
                    w.Run(1);
                    System.Threading.Thread.Sleep(1);
                }
            }
            finally
            {
                System.Threading.Volatile.Write(ref stop, true);
            }
            Check.True(t1.Join(20000), "the reporting thread finished (no deadlock)");
            Check.True(t2.Join(20000), "the host-actions thread finished (no deadlock)");
            lock (errors)
            {
                if (errors.Count > 0) Check.Fail("a thread failed: " + errors[0].GetType().Name + ": " + errors[0].Message);
            }
            // Afterwards the room is whole and everyone agrees.
            w.StepMs = 1;
            RoomSettings calm = new RoomSettings();
            ann.Host.SetSettings(calm);
            ann.Host.ReturnToLobby();
            w.WaitConverged("after the storm");
            Sane(ann.Snap, "after the storm");
            string lostWhy = "";
            for (int i = 0; i < ann.H.Notices.Count; i++)
            {
                RoomNotice n = ann.H.Notices[i];
                if (n.Kind == "lost" || n.Kind == "left") lostWhy += " [" + n.Kind + " slot " + n.Slot + ": " + n.Text + "]";
            }
            for (int i = 1; i < w.Players.Count; i++)
            {
                Recorder rc2 = w.Players[i].C;
                for (int k = 0; k < rc2.Closes.Count; k++) lostWhy += " [player " + i + " closed: " + rc2.Closes[k].Reason + " " + rc2.Closes[k].Text + "]";
            }
            if (ann.Snap.Members.Length != 4)
            {
                string[] lines = ann.Log.Snapshot();
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].IndexOf("lost", StringComparison.OrdinalIgnoreCase) >= 0 || lines[i].IndexOf("quiet", StringComparison.OrdinalIgnoreCase) >= 0
                        || lines[i].IndexOf("dropped", StringComparison.OrdinalIgnoreCase) >= 0) lostWhy += " {" + lines[i] + "}";
                }
                lostWhy += " (clock " + w.Clock.NowMs + " ms)";
            }
            Check.Equal(4, ann.Snap.Members.Length, "nobody was lost" + lostWhy);
            for (int i = 1; i < w.Players.Count; i++)
            {
                Recorder r = w.Players[i].C;
                for (int k = 1; k < r.Snapshots.Count; k++)
                {
                    Check.True(r.Snapshots[k].Revision > r.Snapshots[k - 1].Revision, "snapshot events stayed in order under threads");
                }
            }
        }
    }
}
