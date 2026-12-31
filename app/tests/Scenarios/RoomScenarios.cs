using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Tests
{
    /// <summary>Rooms: create and join, the start barrier, refusals, two rooms on one PC, and the chaos run.</summary>
    public static class RoomScenarios
    {
        private static WorldOptions Sim(Scn s, int seedOffset)
        {
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed + seedOffset;
            o.EchoLogs = s.Options.EchoLogs;
            return o;
        }

        private static string Sloppy(string code)
        {
            // what a person types: lower case, spaces instead of dashes, a stray space at the end
            return " " + code.ToLowerInvariant().Replace("-", " ") + " ";
        }

        /// <summary>
        /// A refusal must come with a sentence for the player. The exact words are the Rooms package's
        /// business (it may say more than Texts.ForRefusal, for example which file differs), so only
        /// the refusal code is compared exactly.
        /// </summary>
        private static bool Plain(string text)
        {
            return text != null && text.Trim().Length >= 12 && text.IndexOf(' ') > 0;
        }

        private static string Refusal(JoinFinished j)
        {
            if (j == null) return "no answer at all";
            return j.Joined ? "joined as seat " + j.Slot : "refused: " + j.Code + " / \"" + j.Text + "\"";
        }

        // ---- create and join -----------------------------------------------------------------------------

        public static void CreateJoin(Scn s)
        {
            int players = s.Options.Players;
            using (RigWorld w = new RigWorld(Sim(s, 0)))
            {
                RigStack host = w.AddPlayer("Hana");
                RoomCreated created = host.CreateRoom(new RoomSettings());
                JoinTarget fromCode = null, fromInvite = null;
                bool codeOk = created != null && created.Code != null && RoomCode.TryDecode(created.Code, out fromCode);
                bool inviteOk = created != null && created.Invite != null && Invite.TryDecode(created.Invite, out fromInvite);
                s.Check("code_decodes_to_the_host", codeOk && fromCode.RoomBits == created.RoomBits && fromCode.EndPoints.Length == 1 && fromCode.EndPoints[0].Equals(host.Overlay.LocalEndPoint)
                    && RoomCode.Normalize(created.Code).Length == 12, codeOk ? "12 characters, room bits and address match" : "the code does not decode");
                s.Check("invite_decodes_to_the_host", inviteOk && fromInvite.RoomBits == created.RoomBits && fromInvite.EndPoints.Length >= 1, inviteOk ? fromInvite.EndPoints.Length + " address(es), room bits match" : "the invite does not decode");
                s.Check("host_is_in_seat_0", host.InRoom && host.IsHost && host.Slot == 0 && host.Snapshot != null && host.Snapshot.Members.Length == 1, "seat " + host.Slot);
                if (!codeOk) { s.Finish(); return; }

                List<RigStack> guests = new List<RigStack>();
                DelaySeries joinTimes = new DelaySeries(100);
                bool allJoined = true, seatsInOrder = true;
                for (int i = 1; i < players; i++)
                {
                    RigStack g = w.AddPlayer("Guest" + i);
                    guests.Add(g);
                    long t0 = w.NowUs();
                    JoinFinished j = w.Join(g, i % 2 == 1 ? Sloppy(created.Code) : created.Invite, 15000);
                    joinTimes.Add(w.NowUs() - t0);
                    if (j == null || !j.Joined) { allJoined = false; s.Info("player " + (i + 1) + ": " + Refusal(j)); continue; }
                    if (j.Slot != i || g.Slot != i) seatsInOrder = false;
                }
                s.Check("everyone_joined", allJoined, (players - 1) + " guests, by typed code and by invite in turn; join took p50 " + Num.Ms(joinTimes.PercentileUs(50)) + " ms, longest " + Num.Ms(joinTimes.MaxUs) + " ms");
                s.Check("seats_given_in_order", seatsInOrder, "seats 1 to " + (players - 1));
                long t1 = w.NowUs();
                bool settled = w.WaitUntil(delegate { return w.RoomSettled(host, players); }, 30000);
                s.Check("every_pair_connected", settled, settled ? "all " + (players * (players - 1) / 2) + " pairs connected " + Num.Ms(w.NowUs() - t1) + " ms after the last join" : w.DescribeRoom(host));
                if (!settled) { s.Finish(); return; }

                // everyone holds the same picture of the room
                RoomSnapshot hs = host.Snapshot;
                bool namesOk = true, epochsDiffer = true, converged;
                converged = w.WaitUntil(delegate
                {
                    RoomSnapshot h = host.Snapshot;
                    for (int i = 0; i < guests.Count; i++)
                    {
                        RoomSnapshot g = guests[i].Snapshot;
                        if (g == null || g.Revision != h.Revision) return false;
                    }
                    return true;
                }, 5000);
                hs = host.Snapshot;
                HashSet<int> epochs = new HashSet<int>();
                for (int i = 0; i < hs.Members.Length; i++)
                {
                    RigStack owner = i == 0 ? host : guests[i - 1];
                    if (hs.Members[i].Name != owner.Name || hs.Members[i].Slot != i) namesOk = false;
                    if (!epochs.Add(hs.Members[i].Epoch)) epochsDiffer = false;
                }
                bool direct = true;
                for (int a = 0; a < players; a++) for (int b = a + 1; b < players; b++) if (hs.PairPath(a, b) != LinkPath.Direct) direct = false;
                s.Check("all_players_see_the_same_room", converged && namesOk && epochsDiffer, "same revision everywhere: " + converged + ", names and seats right: " + namesOk + ", join numbers all different: " + epochsDiffer);
                s.Check("pairs_are_direct", direct, direct ? "every pair shows as direct" : "some pair is not direct");

                if (players == Proto.MaxPlayers)
                {
                    RigStack ninth = w.AddPlayer("Ninth");
                    JoinFinished j9 = w.Join(ninth, created.Code, 15000);
                    s.Check("ninth_player_refused_full", j9 != null && !j9.Joined && j9.Code == RefuseCode.Full && Plain(j9.Text) && !ninth.InRoom, Refusal(j9));
                }

                // wrong code for the right address
                RigStack typo = w.AddPlayer("Typo");
                string wrongBits = RoomCode.Format(RoomCode.Encode(host.Overlay.LocalEndPoint, created.RoomBits ^ 0x2A));
                JoinFinished jw = w.Join(typo, wrongBits, 15000);
                s.Check("wrong_code_refused", jw != null && !jw.Joined && jw.Code == RefuseCode.BadCode, Refusal(jw));
                string mistyped = created.Code.Substring(0, created.Code.Length - 1) + (created.Code[created.Code.Length - 1] == 'A' ? 'B' : 'A');
                string problem;
                bool parsed = typo.BeginJoin(mistyped, out problem);
                if (parsed) w.WaitUntil(delegate { return typo.LastJoin != null; }, 15000);
                s.Check("mistyped_code_caught", !parsed || (typo.LastJoin != null && !typo.LastJoin.Joined), parsed ? "sent, then " + Refusal(typo.LastJoin) : "caught before sending: \"" + problem + "\"");

                // a code for an address where nobody is hosting
                RigStack lonely = w.AddPlayer("Lonely");
                long t2 = w.NowUs();
                RigOutsider silent = w.AddOutsider(5);
                JoinFinished jn = w.Join(lonely, RoomCode.Format(RoomCode.Encode(new IPEndPoint(silent.LocalEndPoint.Address, Proto.OverlayPortFirst), 5)), 15000);
                s.Check("nobody_there_times_out", jn != null && !jn.Joined && jn.Code == "noanswer" && jn.Text == Texts.NoAnswer, Refusal(jn) + " after " + Num.Ms(w.NowUs() - t2) + " ms");
                s.Between("nobody_there_wait_ms", (w.NowUs() - t2) / 1000.0, Proto.JoinTimeoutMs, Proto.JoinTimeoutMs + 600, "ms");

                // one guest leaves; the others see it; a newcomer takes the seat with a new join number
                RigStack leaver = guests[guests.Count / 2];
                int seat = leaver.Slot;
                int oldEpoch = hs.Find(seat).Epoch;
                leaver.Leave();
                bool left = w.WaitUntil(delegate { return w.RoomSettled(host, players - 1); }, 10000);
                bool noticed = true;
                RigStack[] still = w.InRoom;
                for (int i = 0; i < still.Length; i++) if (!still[i].HasNotice("left")) noticed = false;
                s.Check("leaving_is_seen_by_everyone", left && noticed && !leaver.InRoom && leaver.LastClosed != null && leaver.LastClosed.Reason == RoomCloseReason.YouLeft && host.Snapshot.Find(seat) == null,
                    "room settled with " + (players - 1) + ": " + left + ", 'left' notice everywhere: " + noticed);
                RigStack newcomer = w.AddPlayer("Newcomer");
                JoinFinished jr = w.Join(newcomer, created.Code, 15000);
                bool back = jr != null && jr.Joined && w.WaitUntil(delegate { return w.RoomSettled(host, players); }, 30000);
                RoomMember again = back ? host.Snapshot.Find(jr.Slot) : null;
                s.Check("freed_seat_is_reused_with_a_new_join_number", back && jr.Slot == seat && again != null && again.Epoch != oldEpoch && again.Name == "Newcomer",
                    Refusal(jr) + (again == null ? "" : ", join number " + oldEpoch + " -> " + again.Epoch));

                // the host closes the room
                host.Leave();
                bool closed = w.WaitUntil(delegate
                {
                    RigStack[] all = w.Stacks;
                    for (int i = 0; i < all.Length; i++) if (all[i].InRoom) return false;
                    return true;
                }, 10000);
                int told = 0;
                RigStack[] everyone = w.Stacks;
                int expectedTold = 0;
                for (int i = 0; i < everyone.Length; i++)
                {
                    if (everyone[i] == host || everyone[i].LastClosed == null || everyone[i] == leaver) continue;
                    expectedTold++;
                    if (everyone[i].LastClosed.Reason == RoomCloseReason.HostClosed && everyone[i].LastClosed.Text == Texts.ForClose(RoomCloseReason.HostClosed)) told++;
                }
                s.Check("host_closing_ends_the_room_for_everyone", closed && told == players - 1 && expectedTold == told, told + " of " + (players - 1) + " guests told the host closed the room");
                w.Step(1000);
                RigStack late = w.AddPlayer("TooLate");
                JoinFinished jl = w.Join(late, created.Code, 15000);
                s.Check("closed_room_cannot_be_joined", jl != null && !jl.Joined, Refusal(jl));
                s.CleanWorld(w, Scn.Secrets(created));
            }

            // a room that only exists on the home network
            WorldOptions home = Sim(s, 7);
            home.HomeNetwork = true;
            using (RigWorld w = new RigWorld(home))
            {
                RigStack host = w.AddPlayer("Hana");
                RoomCreated created = host.CreateRoom(new RoomSettings());
                ConnectionReport report = host.Overlay.LastConnectionReport;
                s.Check("home_only_host_is_told_so", report != null && report.CanHost == HostAbility.HomeNetworkOnly && report.PublicEndPoint == null, report == null ? "no report" : report.CanHost + ": \"" + report.Headline + "\"");
                RigStack guest = w.AddPlayer("Gil");
                guest.Overlay.BeginLanSearch();
                w.WaitUntil(delegate { return guest.LanRooms.Length > 0; }, Proto.LanSearchMs + 200);
                LanRoom[] found = guest.LanRooms;
                JsonObject a;
                bool listed = found.Length == 1 && Json.TryParseObject(found[0].Json, out a) && a.GetString("name", "") == "Hana" && a.GetInt("players", 0) == 1;
                s.Check("home_network_search_finds_the_room", listed, found.Length + " room(s) answered");
                if (found.Length > 0 && Json.TryParseObject(found[0].Json, out a))
                {
                    JoinTarget t = new JoinTarget();
                    t.RoomBits = a.GetInt("bits", -1);
                    t.EndPoints = new IPEndPoint[] { new IPEndPoint(found[0].From.Address, a.GetInt("port", found[0].From.Port)) };
                    guest.BeginJoin(t);
                    w.WaitUntil(delegate { return guest.LastJoin != null; }, 15000);
                    bool ok = guest.LastJoin != null && guest.LastJoin.Joined && w.WaitUntil(delegate { return w.RoomSettled(host, 2); }, 20000);
                    LinkPath p = ok ? host.Snapshot.PairPath(0, guest.Slot) : LinkPath.None;
                    s.Check("joined_over_the_home_network", ok && p == LinkPath.Lan, Refusal(guest.LastJoin) + ", path shown as " + p);
                }
                if (created.Invite != null)
                {
                    RigStack third = w.AddPlayer("Ines");
                    JoinFinished j = w.Join(third, created.Invite, 15000);
                    s.Check("home_invite_works", j != null && j.Joined, Refusal(j));
                }
                s.Check("home_only_room_has_no_internet_code", created.Code == null, created.Code == null ? "no code, invite only" : "a code was made for an address nobody outside can reach");
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        // ---- the start barrier ---------------------------------------------------------------------------

        public static void StartBarrier(Scn s)
        {
            int players = s.Options.Players;
            using (RigWorld w = new RigWorld(Sim(s, 0)))
            {
                w.Network.SetDefault(NetworkScenarios.Link(20, 0, 0));
                s.Must("room_of_" + players, w.BuildRoom(players, new RoomSettings(), true));
                RigStack host = w.HostStack;
                RoomCreated created = host.Created;
                RigStack[] m = w.InRoom;

                // players reach Online Race one after the other, 700 ms apart
                bool blockedUntilLast = true;
                for (int i = 0; i < m.Length; i++)
                {
                    if (host.Host.WhyNotStart() == null) blockedUntilLast = false;
                    m[i].Game.EnterOnlineRace();
                    w.Step(700);
                }
                long addressed = 0, offers = 0;
                int waiting = 0, holding = 0;
                w.Step(1500);
                RoomSnapshot snap = host.Snapshot;
                long longestWait = 0;
                for (int i = 0; i < m.Length; i++)
                {
                    if (m[i].Game.HasAddress) addressed++;
                    offers += m[i].Game.DhcpOffers;
                    if (m[i].Switch.Barrier.IsHolding) holding++;
                    RoomMember member = snap.Find(m[i].Slot);
                    if (member != null && member.Stage == GameStage.AskedForAddress) waiting++;
                    if (member != null) longestWait = Math.Max(longestWait, member.WaitingMs);
                }
                s.Check("start_blocked_until_everyone_is_in_online_race", blockedUntilLast, blockedUntilLast ? "the host was told who to wait for each time" : "Start was allowed while a player was still on the title screen");
                s.Check("nobody_gets_an_address_before_start", addressed == 0 && offers == 0 && holding == players, addressed + " consoles with an address, " + offers + " offers sent, " + holding + " of " + players + " barriers holding");
                s.Check("lobby_shows_everyone_waiting", waiting == players && host.Host.WhyNotStart() == null, waiting + " of " + players + " shown as waiting; longest wait shown " + longestWait + " ms; start allowed: " + (host.Host.WhyNotStart() == null));
                int osd = 0;
                for (int i = 0; i < m.Length; i++) if (m[i].Game.OsdMessages.Length > 0) osd++;
                s.Check("consoles_show_the_waiting_text", osd == players, osd + " of " + players + " consoles were sent on-screen text");

                host.Host.Start();
                bool released = w.WaitUntil(delegate
                {
                    for (int i = 0; i < m.Length; i++) if (!m[i].Game.HasAddress) return false;
                    return true;
                }, 10000);
                long first = long.MaxValue, last = 0;
                int rightAddress = 0, issues = 0, selfAssigned = 0;
                string firstIssue = null;
                for (int i = 0; i < m.Length; i++)
                {
                    FakeDolphin d = m[i].Game;
                    if (d.GotAddressAtUs >= 0)
                    {
                        first = Math.Min(first, d.GotAddressAtUs);
                        last = Math.Max(last, d.GotAddressAtUs);
                    }
                    byte[] ip = d.Ip;
                    if (ip != null && Bytes.Same(ip, 0, SlotAddress.Ip(m[i].Slot), 0, 4)) rightAddress++;
                    if (d.SelfAssigned) selfAssigned++;
                    string[] di = d.DhcpIssues;
                    issues += di.Length;
                    if (di.Length > 0 && firstIssue == null) firstIssue = di[0];
                }
                s.Check("everyone_released_together", released && last - first <= 60000, released ? "all " + players + " consoles got their address within " + Num.Ms(last - first) + " ms of each other (20 ms links)" : "some console never got an address");
                s.Check("each_console_got_its_seat_address", rightAddress == players && selfAssigned == 0, rightAddress + " of " + players + " right, " + selfAssigned + " self-assigned");
                s.Check("address_answers_are_well_formed", issues == 0, issues == 0 ? "no complaints from the consoles" : issues + " complaints, first: " + firstIssue);
                long goUs = host.LastGoAtUs;
                bool linked = w.WaitUntil(delegate
                {
                    for (int i = 0; i < m.Length; i++) if (m[i].Game.TwoWayPeerCount < players - 1) return false;
                    return true;
                }, 20000);
                s.Check("consoles_find_each_other_after_release", linked, linked ? "all " + players + " consoles linked with all others " + Num.Ms(w.NowUs() - goUs) + " ms after the release" : w.DescribeLinks());
                for (int i = 0; i < m.Length; i++) m[i].Game.BeginRace();
                bool racing = w.WaitUntil(delegate { RoomSnapshot h = host.Snapshot; return h != null && h.Phase == RoomPhase.Racing; }, 8000);
                bool allRacing = w.WaitUntil(delegate
                {
                    RoomSnapshot h = host.Snapshot;
                    for (int i = 0; i < h.Members.Length; i++) if (h.Members[i].Stage != GameStage.Racing) return false;
                    return true;
                }, 8000);
                s.Check("room_shows_racing", racing && allRacing, w.DescribeRoom(host));

                // back to the lobby: the barrier must close again and stay closed until the next start
                host.Host.ReturnToLobby();
                bool lobby = w.WaitUntil(delegate
                {
                    for (int i = 0; i < m.Length; i++)
                    {
                        RoomSnapshot g = m[i].Snapshot;
                        if (g == null || g.Phase != RoomPhase.Lobby || !m[i].Switch.Barrier.IsHolding) return false;
                    }
                    return true;
                }, 5000);
                w.Step(300);
                long[] before = new long[m.Length];
                for (int i = 0; i < m.Length; i++) before[i] = m[i].Game.FramesReceived;
                w.Step(2000);
                long leaked = 0;
                for (int i = 0; i < m.Length; i++) leaked += m[i].Game.FramesReceived - before[i];
                s.Check("back_in_lobby_everything_is_held_again", lobby && leaked == 0, "all in lobby with the barrier closed: " + lobby + "; frames that still reached a console in 2 s: " + leaked + " (the consoles were still sending race data)");

                // second match in the same room
                for (int i = 0; i < m.Length; i++) m[i].Game.LeaveOnlineRace();
                w.Step(1500);
                string second = w.StartRace(0);
                s.Check("second_match_starts", second == null && host.Snapshot.Match == 2, second ?? "match number " + host.Snapshot.Match);
                if (second == null)
                {
                    w.Step(3000);
                    w.QuietAndDrain(400);
                    RunTotals t = w.CollectRace(w.InRoom);
                    s.Check("second_match_data_complete", t.Sent > 0 && t.Unique == t.Sent && t.Duplicates == 0, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " duplicates=" + t.Duplicates);
                }
                s.CleanWorld(w, Scn.Secrets(created));
            }

            // the barrier's own patience (Proto.BarrierMaxHoldMs): then it lets the game through rather than let it give up
            using (RigWorld w = new RigWorld(Sim(s, 1)))
            {
                s.Must("expiry_room_of_3", w.BuildRoom(3, new RoomSettings(), false));
                RigStack host = w.HostStack;
                RigStack eager = w.Stacks[1];
                eager.Game.EnterOnlineRace();
                long t0 = w.NowUs();
                bool got = w.WaitUntil(delegate { return eager.Game.HasAddress; }, Proto.BarrierMaxHoldMs + 5000);
                double waited = (w.NowUs() - t0) / 1000.0;
                s.Check("held_request_is_answered_before_the_game_gives_up", got && !eager.Game.SelfAssigned && waited >= Proto.BarrierMaxHoldMs - 50 && waited <= Proto.BarrierMaxHoldMs + 2100,
                    got ? "address after " + Num.F1(waited) + " ms, self-assigned: " + eager.Game.SelfAssigned : "no address after " + Num.F1(waited) + " ms");
                s.Check("player_is_warned_about_the_expiry", eager.HasWarning(SwitchWarningKind.BarrierExpired) && eager.Switch.Barrier.Expired, "warning raised: " + eager.HasWarning(SwitchWarningKind.BarrierExpired) + ", barrier says expired: " + eager.Switch.Barrier.Expired);
                s.Equal("others_were_not_released", 0, (host.Game.HasAddress ? 1 : 0) + (w.Stacks[2].Game.HasAddress ? 1 : 0));
                // It is not lost for that: the others get ready some time later, and the start links all three.
                w.Step(5000);
                string problem = w.StartRace(0);
                s.Check("the_early_one_is_in_the_match", problem == null, problem ?? "all 3 linked and racing after the start");
            }

            // the two other barrier modes
            RoomSettings frames = new RoomSettings();
            frames.Barrier = BarrierMode.HoldFrames;
            using (RigWorld w = new RigWorld(Sim(s, 2)))
            {
                s.Must("frames_mode_room_of_3", w.BuildRoom(3, frames, false));
                RigStack[] m = w.InRoom;
                for (int i = 0; i < m.Length; i++) m[i].Game.EnterOnlineRace();
                w.Step(3000);
                int withAddress = 0;
                long crossed = 0;
                for (int i = 0; i < m.Length; i++)
                {
                    if (m[i].Game.HasAddress) withAddress++;
                    crossed += m[i].Game.EarlyFrames + m[i].Game.Peers.Length;
                }
                s.Check("frames_mode_addresses_at_once_but_nothing_crosses", withAddress == 3 && crossed == 0, withAddress + " of 3 consoles have an address before Start; frames or peers seen across the barrier: " + crossed);
                string problem = w.StartRace(0);
                s.Check("frames_mode_race_starts", problem == null, problem ?? "linked and racing after Start");
            }
            RoomSettings off = new RoomSettings();
            off.Barrier = BarrierMode.Off;
            using (RigWorld w = new RigWorld(Sim(s, 3)))
            {
                s.Must("off_mode_room_of_3", w.BuildRoom(3, off, false));
                RigStack[] m = w.InRoom;
                for (int i = 0; i < m.Length; i++) m[i].Game.EnterOnlineRace();
                bool linked = w.WaitUntil(delegate
                {
                    for (int i = 0; i < m.Length; i++) if (m[i].Game.TwoWayPeerCount < 2) return false;
                    return true;
                }, 8000);
                s.Check("off_mode_consoles_link_without_start", linked, linked ? "all 3 linked before Start was pressed" : w.DescribeLinks());
            }
        }

        // ---- a player who arrives during a race ----------------------------------------------------------

        public static void LateJoiner(Scn s)
        {
            using (RigWorld w = new RigWorld(Sim(s, 0)))
            {
                s.Must("room_of_4", w.BuildRoom(4, new RoomSettings(), false));
                RigStack host = w.HostStack;
                RoomCreated created = host.Created;
                // during linking (Start pressed, consoles still finding each other)
                RigStack[] m = w.InRoom;
                for (int i = 0; i < m.Length; i++) m[i].Game.EnterOnlineRace();
                w.WaitUntil(delegate { return host.Host.WhyNotStart() == null; }, 20000);
                host.Host.Start();
                RigStack early = w.AddPlayer("DuringLinking");
                JoinFinished j0 = w.Join(early, created.Code, 15000);
                s.Check("refused_while_linking", j0 != null && !j0.Joined && j0.Code == RefuseCode.Closed, Refusal(j0));
                bool linked = w.WaitUntil(delegate
                {
                    for (int i = 0; i < m.Length; i++) if (m[i].Game.TwoWayPeerCount < m.Length - 1) return false;
                    return true;
                }, 20000);
                s.Must("race_started", linked ? null : "the consoles did not all find each other: " + w.DescribeLinks());
                for (int i = 0; i < m.Length; i++) m[i].Game.BeginRace();
                w.Step(2000);

                RigStack late = w.AddPlayer("Late");
                JoinFinished j1 = w.Join(late, created.Code, 15000);
                s.Check("refused_during_the_race", j1 != null && !j1.Joined && j1.Code == RefuseCode.Closed && Plain(j1.Text) && !late.InRoom, Refusal(j1));
                JoinFinished j2 = w.Join(late, created.Invite, 15000);
                s.Check("refused_by_invite_too", j2 != null && !j2.Joined && j2.Code == RefuseCode.Closed, Refusal(j2));
                w.Step(1000);
                s.Check("race_untouched_by_the_knocking", host.Snapshot.Members.Length == 4 && host.Snapshot.Phase == RoomPhase.Racing && late.GamesStarted == 0,
                    w.DescribeRoom(host) + "; consoles started for the refused player: " + late.GamesStarted);
                w.QuietAndDrain(300);
                RunTotals t = w.CollectRace(w.InRoom);
                s.Check("race_data_complete", t.Sent > 0 && t.Unique == t.Sent, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique));
                w.Unquiet();

                host.Host.ReturnToLobby();
                w.WaitUntil(delegate { return host.Snapshot.Phase == RoomPhase.Lobby; }, 3000);
                JoinFinished j3 = w.Join(late, created.Code, 15000);
                bool settled = j3 != null && j3.Joined && w.WaitUntil(delegate { return w.RoomSettled(host, 5); }, 30000);
                s.Check("welcome_once_back_in_the_lobby", settled, Refusal(j3) + "; " + w.DescribeRoom(host));
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        // ---- wrong version, wrong build, wrong Dolphin ---------------------------------------------------

        public static void MismatchRefused(Scn s)
        {
            using (RigWorld w = new RigWorld(Sim(s, 0)))
            {
                RigStack host = w.AddPlayer("Hana");
                RoomCreated created = host.CreateRoom(new RoomSettings());
                RigStack good = w.AddPlayer("Good");
                JoinFinished jg = w.Join(good, created.Code, 15000);
                s.Check("matching_player_joins", jg != null && jg.Joined, Refusal(jg));

                RigStack p = w.AddPlayer("OldProgram");
                p.Build.Protocol = Proto.ProtocolVersion + 1;
                JoinFinished j = w.Join(p, created.Code, 15000);
                s.Check("other_program_version_refused", j != null && !j.Joined && j.Code == RefuseCode.Version && Plain(j.Text), Refusal(j));

                p = w.AddPlayer("OtherGameFile");
                p.Build.DolSha1 = "00000000000000000000000000000000000000ff";
                j = w.Join(p, created.Code, 15000);
                s.Check("other_game_file_refused", j != null && !j.Joined && j.Code == RefuseCode.Build && Plain(j.Text), Refusal(j));

                p = w.AddPlayer("OtherPatch");
                p.Build.PatchVersion = "1.0.1";
                j = w.Join(p, created.Code, 15000);
                s.Check("other_patch_version_refused", j != null && !j.Joined && j.Code == RefuseCode.Build, Refusal(j));

                p = w.AddPlayer("OtherRevision");
                p.Build.Rev = 1;
                j = w.Join(p, created.Code, 15000);
                s.Check("other_disc_revision_refused", j != null && !j.Joined && j.Code == RefuseCode.Build, Refusal(j));

                p = w.AddPlayer("OtherRegion");
                p.Build.Game = "GM4P01";
                j = w.Join(p, created.Code, 15000);
                s.Check("other_region_refused", j != null && !j.Joined && j.Code == RefuseCode.Build, Refusal(j));

                w.Step(500);
                int refusedConsoles = 0;
                RigStack[] all = w.Stacks;
                for (int i = 2; i < all.Length; i++) if (all[i].GamesStarted > 0 || all[i].InRoom) refusedConsoles++;
                s.Check("refused_players_left_no_trace", host.Snapshot.Members.Length == 2 && refusedConsoles == 0, "room has " + host.Snapshot.Members.Length + " members; refused players in the room or with a console started: " + refusedConsoles);

                // a different Dolphin build is allowed in, flagged, and can be made a reason not to start
                RigStack d = w.AddPlayer("OtherDolphin");
                d.Build.DolphinSha1 = "00000000000000000000000000000000000000ee";
                j = w.Join(d, created.Code, 15000);
                bool settled = j != null && j.Joined && w.WaitUntil(delegate { return w.RoomSettled(host, 3); }, 30000);
                RoomMember member = settled ? host.Snapshot.Find(j.Slot) : null;
                s.Check("other_dolphin_joins_but_is_flagged", settled && member != null && member.DolphinDiffers && !host.Snapshot.Find(good.Slot).DolphinDiffers, Refusal(j) + ", flagged: " + (member != null && member.DolphinDiffers));
                if (settled)
                {
                    RigStack[] m = w.InRoom;
                    for (int i = 0; i < m.Length; i++) m[i].Game.EnterOnlineRace();
                    w.WaitUntil(delegate { return host.Host.WhyNotStart() == null; }, 15000);
                    string open = host.Host.WhyNotStart();
                    RoomSettings strict = new RoomSettings();
                    strict.RequireSameDolphin = true;
                    host.Host.SetSettings(strict);
                    w.Step(1500);
                    string why = host.Host.WhyNotStart();
                    s.Check("same_dolphin_rule_blocks_start", open == null && why == Texts.DifferentDolphin("OtherDolphin"), "without the rule: " + (open ?? "start allowed") + "; with it: " + (why ?? "start allowed"));
                    bool guestsKnow = w.WaitUntil(delegate { RoomSnapshot g = good.Snapshot; return g != null && g.Settings.RequireSameDolphin; }, 3000);
                    s.Check("setting_change_reaches_guests", guestsKnow, "guest sees the rule: " + guestsKnow);
                }
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        // ---- two rooms on one PC -------------------------------------------------------------------------

        public static string BuildTwoRooms(RigWorld w, int perRoom, out RigStack hostA, out RigStack hostB)
        {
            hostA = w.AddPlayer("HostA");
            RoomCreated a = hostA.CreateRoom(new RoomSettings());
            hostB = w.AddPlayer("HostB");
            RoomCreated b = hostB.CreateRoom(new RoomSettings());
            if (a == null || b == null || hostA.JoinWords == null || hostB.JoinWords == null) return "a room has neither a code nor an invite";
            for (int i = 1; i < perRoom; i++)
            {
                JoinFinished ja = w.Join(w.AddPlayer("A" + i), hostA.JoinWords, 15000);
                if (ja == null || !ja.Joined) return "room A: " + Refusal(ja);
                JoinFinished jb = w.Join(w.AddPlayer("B" + i), hostB.JoinWords, 15000);
                if (jb == null || !jb.Joined) return "room B: " + Refusal(jb);
            }
            RigStack ha = hostA, hb = hostB;
            bool settled = w.WaitUntil(delegate
            {
                RoomSnapshot sa = ha.Snapshot, sb = hb.Snapshot;
                if (sa == null || sb == null || sa.Members.Length != perRoom || sb.Members.Length != perRoom) return false;
                if (!sa.AllPairsVerified() || !sb.AllPairsVerified()) return false;
                RigStack[] all = w.Stacks;
                for (int i = 0; i < all.Length; i++)
                {
                    RoomSnapshot g = all[i].Snapshot;
                    if (g == null || g.Members.Length != perRoom) return false;
                }
                return true;
            }, 40000);
            return settled ? null : "the two rooms never settled: A " + w.DescribeRoom(hostA) + " | B " + w.DescribeRoom(hostB);
        }

        public static string StartTwoRooms(RigWorld w, RigStack hostA, RigStack hostB, int perRoom)
        {
            RigStack[] all = w.Stacks;
            for (int i = 0; i < all.Length; i++) all[i].Game.EnterOnlineRace();
            if (!w.WaitUntil(delegate { return hostA.Host.WhyNotStart() == null && hostB.Host.WhyNotStart() == null; }, 20000)) return "a host could not start";
            hostA.Host.Start();
            hostB.Host.Start();
            bool linked = w.WaitUntil(delegate
            {
                for (int i = 0; i < all.Length; i++) if (all[i].Game.TwoWayPeerCount < perRoom - 1) return false;
                return true;
            }, 30000);
            if (!linked) return "the consoles did not all link: " + w.DescribeLinks();
            for (int i = 0; i < all.Length; i++) all[i].Game.BeginRace();
            return null;
        }

        /// <summary>Checks that two rooms ran side by side without one frame crossing. `a` and `b` are the two rooms' players.</summary>
        public static void JudgeTwoRooms(Scn s, RigWorld w, RigStack[] a, RigStack[] b, bool exact)
        {
            RunTotals ta = w.CollectRace(a);
            RunTotals tb = w.CollectRace(b);
            if (exact)
            {
                s.Check("room_a_data_complete", ta.Sent > 0 && ta.Unique == ta.Sent && ta.Duplicates == 0, "sent=" + Num.I(ta.Sent) + " arrived=" + Num.I(ta.Unique) + " duplicates=" + ta.Duplicates);
                s.Check("room_b_data_complete", tb.Sent > 0 && tb.Unique == tb.Sent && tb.Duplicates == 0, "sent=" + Num.I(tb.Sent) + " arrived=" + Num.I(tb.Unique) + " duplicates=" + tb.Duplicates);
            }
            else
            {
                s.Check("room_a_data_flows", ta.Unique > 0 && ta.DeliveryPercent >= 99.0 && ta.Duplicates == 0, Num.F2(ta.DeliveryPercent) + "% of " + Num.I(ta.Sent) + ", duplicates " + ta.Duplicates);
                s.Check("room_b_data_flows", tb.Unique > 0 && tb.DeliveryPercent >= 99.0 && tb.Duplicates == 0, Num.F2(tb.DeliveryPercent) + "% of " + Num.I(tb.Sent) + ", duplicates " + tb.Duplicates);
            }
            // every console knows exactly its own room's consoles, and counted nothing it cannot explain
            int wrongPeers = 0;
            long conflicts = 0, unexpected = 0;
            RigStack[] all = w.Stacks;
            for (int i = 0; i < all.Length; i++)
            {
                FakeDolphin d = all[i].Game;
                if (d.Peers.Length != a.Length - 1) wrongPeers++;
                conflicts += d.AddressConflicts;
                unexpected += d.UnexpectedFrames + d.SpoofedData;
            }
            s.Check("each_console_sees_only_its_own_room", wrongPeers == 0 && conflicts == 0 && unexpected == 0,
                wrongPeers + " consoles with the wrong number of neighbours, " + conflicts + " address conflicts (both rooms use the same seat addresses), " + unexpected + " unexplained frames");
            // Both rooms use the same seat numbers and addresses, so the proof that nothing crossed is the exact
            // counting below: every frame a console received is one its own room's switch delivered or answered.
            NetworkScenarios.Accounting(s, a, "room_a_");
            NetworkScenarios.Accounting(s, b, "room_b_");
        }

        public static void TwoRooms(Scn s)
        {
            WorldOptions o = Sim(s, 0);
            o.OnePc = true;
            using (RigWorld w = new RigWorld(o))
            {
                RigStack hostA, hostB;
                const int perRoom = 4;
                s.Must("two_rooms_of_" + perRoom + "_on_one_address", BuildTwoRooms(w, perRoom, out hostA, out hostB));
                RigStack[] all = w.Stacks;
                HashSet<int> ports = new HashSet<int>();
                bool oneAddress = true;
                for (int i = 0; i < all.Length; i++)
                {
                    ports.Add(all[i].Overlay.LocalEndPoint.Port);
                    if (!all[i].Overlay.LocalEndPoint.Address.Equals(all[0].Overlay.LocalEndPoint.Address)) oneAddress = false;
                }
                s.Check("eight_programs_share_one_address", oneAddress && ports.Count == all.Length, all.Length + " overlay sockets on one address, " + ports.Count + " different ports");
                s.Check("codes_differ", hostA.Created.Code != null && hostA.Created.Code != hostB.Created.Code, "two rooms, two codes");
                s.Must("both_races_started", StartTwoRooms(w, hostA, hostB, perRoom));
                w.Step(s.Options.Full ? 60000 : 8000);
                w.QuietAndDrain(400);
                List<RigStack> a = new List<RigStack>(), b = new List<RigStack>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Name.StartsWith("HostA", StringComparison.Ordinal) || all[i].Name.StartsWith("A", StringComparison.Ordinal)) a.Add(all[i]);
                    else b.Add(all[i]);
                }
                JudgeTwoRooms(s, w, a.ToArray(), b.ToArray(), true);

                // a member of room B closes; room A must not notice
                long revA = hostA.Snapshot.Revision;
                int membersA = hostA.Snapshot.Members.Length;
                hostB.Leave();
                w.Step(3000);
                bool bGone = true;
                for (int i = 0; i < b.Count; i++) if (b[i].InRoom) bGone = false;
                s.Check("closing_room_b_leaves_room_a_alone", bGone && hostA.Snapshot.Members.Length == membersA && hostA.Snapshot.Phase == RoomPhase.Racing, "room B closed: " + bGone + "; room A: " + w.DescribeRoom(hostA));
                string[] secrets = new string[] { hostA.Created.Code, hostA.Created.Invite, hostB.Created.Code, hostB.Created.Invite };
                s.CleanWorld(w, secrets);
            }
        }

        // ---- real packages next to the reference fakes -----------------------------------------------------

        public static void Mixed(Scn s)
        {
            IPackageFactory real = PackageRegistry.Current;
            IPackageFactory reference = PackageRegistry.Reference;
            WorldOptions o = Sim(s, 0);
            o.FactoryFor = delegate(int index) { return index % 2 == 0 ? real : reference; };
            using (RigWorld w = new RigWorld(o))
            {
                s.Info("even players use the packages under test, odd players the rig's reference fakes: they must understand each other on the wire");
                s.Must("mixed_room_of_4", w.BuildRoom(4, new RoomSettings(), false));
                s.Must("mixed_race_started", w.StartRace(0));
                w.Step(5000);
                RigStack[] m = w.InRoom;
                w.QuietAndDrain(400);
                RunTotals t = w.CollectRace(m);
                s.Check("mixed_data_complete", t.Sent > 0 && t.Unique == t.Sent && t.Duplicates == 0, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " duplicates=" + t.Duplicates);
                s.CleanWorld(w, Scn.Secrets(w.HostStack.Created));
            }
            WorldOptions o2 = Sim(s, 1);
            o2.FactoryFor = delegate(int index) { return index % 2 == 0 ? reference : real; };
            using (RigWorld w = new RigWorld(o2))
            {
                s.Must("mixed_room_reference_hosts", w.BuildRoom(4, new RoomSettings(), false));
                s.Must("mixed_race_reference_hosts", w.StartRace(0));
                w.Step(5000);
                RigStack[] m = w.InRoom;
                w.QuietAndDrain(400);
                RunTotals t = w.CollectRace(m);
                s.Check("mixed_data_complete_reference_hosts", t.Sent > 0 && t.Unique == t.Sent && t.Duplicates == 0, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " duplicates=" + t.Duplicates);
            }
        }

        // ---- chaos ---------------------------------------------------------------------------------------

        public static void Chaos(Scn s)
        {
            ChaosRun run = new ChaosRun(s);
            run.Go();
        }
    }
}
