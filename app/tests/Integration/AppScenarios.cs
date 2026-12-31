using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using Ddo.App;

namespace Ddo.Tests.Integration
{
    /// <summary>
    /// The app's controller (src/App/AppController.cs) under test: two of them in this process,
    /// wired exactly as DoubleDashOnline.exe wires them - real overlay, real Dolphin port, real frame
    /// switch, real room host and client, real loopback sockets - with two stand-ins: the engine
    /// (StandInEngine: no disc, no Dolphin; "starting the game" starts one of the rig's fake consoles)
    /// and the window (the test calls IAppController itself). See AppSeats.cs. Races, and everything
    /// that can go wrong in one, are in RaceScenarios.cs.
    /// </summary>
    public static class AppScenarios
    {
        public static void Register()
        {
            RigMain.AddExtra("app_controller_host_and_guest", HostAndGuest, true);
            RigMain.AddExtra("app_controller_refusals_and_cancel", RefusalsAndCancel, true);
        }

        // =============================================================================================
        //  stand-ins
        // =============================================================================================

        /// <summary>A copy of the app whose game is one of the rig's fake consoles, with the game's own race ring carried as it is.</summary>
        private sealed class Seat : AppSeat<FakeDolphin>
        {
            public Seat(string name, string address, string peers, string publicAddress, bool noGame)
                : base(name, address, Switches(peers, publicAddress, noGame), Console, null, null)
            {
            }

            private static string[] Switches(string peers, string publicAddress, bool noGame)
            {
                List<string> args = new List<string>();
                args.Add("--test-plain-ring");
                if (peers != null) { args.Add("--test-peers"); args.Add(peers); }
                if (publicAddress != null) { args.Add("--test-public"); args.Add(publicAddress); }
                if (noGame) args.Add("--no-game");
                return args.ToArray();
            }

            private static FakeDolphin Console(ITransport cable, IPEndPoint app, GameLaunch launch, Func<long> nowUs)
            {
                FakeGameOptions o = new FakeGameOptions();
                o.Slot = launch.Slot;
                return new FakeDolphin(cable, app, o, nowUs);
            }
        }

        private static bool Wait(Func<bool> done, int ms) { return AppTest.Wait(done, ms); }
        private static string YesNo(bool b) { return AppTest.YesNo(b); }

        // =============================================================================================
        //  scenarios
        // =============================================================================================

        private static void HostAndGuest(Scn s)
        {
            int world = RigWorld.NextLoopbackOffset();
            string annsPc = RigAddress.Loopback(0, world).ToString();
            string bensPc = RigAddress.Loopback(1, world).ToString();
            Seat host = new Seat("Ann", annsPc, bensPc, "203.0.113.9", false);
            Seat guest = new Seat("Ben", bensPc, annsPc, null, false);
            try
            {
                s.Check("starts_at_the_main_menu", host.Status.Phase == AppPhase.Ready && guest.Status.Phase == AppPhase.Ready,
                    "host " + host.Status.Phase + ", guest " + guest.Status.Phase);

                // ---- create -------------------------------------------------------------------------
                host.App.CreateRoom("Ann");
                s.Check("create_goes_through_creating_or_straight_in", host.Status.Phase == AppPhase.Creating || host.Status.Phase == AppPhase.InRoom, host.Status.Phase.ToString());
                bool created = Wait(delegate { return host.Status.Phase == AppPhase.InRoom && host.Status.Room != null; }, 8000);
                AppStatus hs = host.Status;
                s.Check("host_is_in_its_room", created && hs.IsHost && hs.MySlot == 0 && hs.Room != null && hs.Room.Members.Length == 1,
                    "phase " + hs.Phase + ", host " + YesNo(hs.IsHost) + ", slot " + hs.MySlot);
                s.Check("host_has_a_code_and_an_invite", !string.IsNullOrEmpty(hs.RoomCode) && hs.RoomCode.Length == 14 && !string.IsNullOrEmpty(hs.Invite)
                    && hs.Invite.StartsWith(Invite.Prefix, StringComparison.Ordinal),
                    "code " + YesNo(!string.IsNullOrEmpty(hs.RoomCode)) + ", invite " + YesNo(!string.IsNullOrEmpty(hs.Invite)));
                s.Check("connection_report_kept", hs.Connection != null && !hs.ConnectionTestRunning, hs.Connection == null ? "none" : hs.Connection.Nat.ToString());
                s.Check("host_game_started_for_slot_0", Wait(delegate { return host.Engine.Launches == 1 && host.Engine.GameState == GameProcessState.Running; }, 4000)
                    && host.Engine.LastSlot == 0 && host.Engine.LastAddress == annsPc,
                    "launches " + host.Engine.Launches + ", slot " + host.Engine.LastSlot + ", state " + host.Engine.GameState);
                s.Check("host_stage_booted", Wait(delegate { return host.Status.Stage == GameStage.Booted && host.Status.Game == GameProcessState.Running; }, 4000),
                    host.Status.Stage + " / " + host.Status.Game);
                s.Check("alone_host_cannot_start", host.Status.WhyNotStart == Texts.WaitingForFriend, host.Status.WhyNotStart ?? "(null)");
                host.App.StartMatch();
                s.Check("start_alone_says_why", Wait(delegate { return host.Heard(Texts.WaitingForFriend); }, 1000) && host.Status.Room.Phase == RoomPhase.Lobby, "");

                // ---- the home-network list ------------------------------------------------------------
                guest.App.FindLanRooms();
                bool seen = Wait(delegate { return guest.LanRoomOf("Ann") != null; }, 3000);
                LanRoomEntry entry = guest.LanRoomOf("Ann") ?? new LanRoomEntry();
                s.Check("guest_sees_the_room_on_the_home_network", seen && entry.Players == 1 && entry.Joinable,
                    seen ? "Ann " + entry.Players + "/" + entry.MaxPlayers + " joinable " + YesNo(entry.Joinable) : "not found");

                // ---- join by the typed code ------------------------------------------------------------
                string code = hs.RoomCode ?? "";
                guest.App.JoinRoom(code, "Ben");
                bool joined = Wait(delegate { return guest.Status.Phase == AppPhase.InRoom && guest.Members == 2 && host.Members == 2; }, 12000);
                AppStatus gs = guest.Status;
                s.Check("guest_joined_by_code", joined && !gs.IsHost && gs.MySlot == 1, "phase " + gs.Phase + ", slot " + gs.MySlot + ", members " + guest.Members + "/" + host.Members);
                s.Check("guest_gets_no_code_or_invite_of_its_own", gs.RoomCode == null && gs.Invite == null && gs.WhyNotStart == null, "");
                s.Check("code_address_was_never_contacted", guest.Net.RefusedSends >= 1, guest.Net.RefusedSends + " datagrams for the code's internet address were stopped at this PC");
                s.Check("host_told_ben_joined", Wait(delegate { return host.Heard(Texts.Joined("Ben")); }, 3000), "");
                s.Check("join_text_remembered_name_saved", guest.Engine.SettingsStore.Load().LastJoinText == code && guest.Engine.SettingsStore.Load().PlayerName == "Ben", "");
                s.Check("guest_game_started_for_slot_1", Wait(delegate { return guest.Engine.Launches == 1 && guest.Engine.GameState == GameProcessState.Running; }, 4000)
                    && guest.Engine.LastSlot == 1 && guest.Engine.LastAddress == bensPc, "launches " + guest.Engine.Launches + ", slot " + guest.Engine.LastSlot);
                s.Check("links_verified_both_ways", Wait(delegate { RoomSnapshot r = host.Status.Room; return r != null && r.Members.Length == 2 && r.AllPairsVerified(); }, 8000), "");
                s.Check("host_waits_for_online_race", Wait(delegate { string w = host.Status.WhyNotStart; return w != null && w.IndexOf("Online Race", StringComparison.Ordinal) >= 0; }, 5000),
                    host.Status.WhyNotStart ?? "(null)");

                // ---- both choose Online Race: the barrier holds, then the host starts -------------------
                host.Engine.Game.EnterOnlineRace();
                guest.Engine.Game.EnterOnlineRace();
                s.Check("both_wait_at_the_barrier", Wait(delegate { return host.Status.Stage == GameStage.AskedForAddress && guest.Status.Stage == GameStage.AskedForAddress; }, 6000),
                    host.Status.Stage + " / " + guest.Status.Stage);
                s.Check("no_address_before_the_start", !host.Engine.Game.HasAddress && !guest.Engine.Game.HasAddress, "");
                s.Check("start_becomes_possible", Wait(delegate { return host.Status.WhyNotStart == null; }, 6000), host.Status.WhyNotStart ?? "(null)");
                host.ClearMessages();
                guest.ClearMessages();
                host.App.StartMatch();
                s.Check("room_leaves_the_lobby", Wait(delegate { RoomSnapshot r = guest.Status.Room; return r != null && r.Phase != RoomPhase.Lobby && r.Match == 1; }, 5000), "");
                s.Check("both_games_get_their_address", Wait(delegate { return host.Engine.Game.HasAddress && guest.Engine.Game.HasAddress; }, 6000), "");
                s.Check("games_link_up", Wait(delegate { return host.Status.Stage >= GameStage.Linked && guest.Status.Stage >= GameStage.Linked; }, 15000),
                    host.Status.Stage + " / " + guest.Status.Stage);
                s.Check("host_told_to_press_start_guest_told_to_wait", host.Heard(AppTexts.HostPressesStart) && guest.Heard(AppTexts.GuestWaitsForStart), "");
                host.Engine.Game.BeginRace();
                guest.Engine.Game.BeginRace();
                s.Check("room_reaches_racing", Wait(delegate
                {
                    RoomSnapshot r = host.Status.Room;
                    return r != null && r.Phase == RoomPhase.Racing && host.Status.Stage == GameStage.Racing && guest.Status.Stage == GameStage.Racing;
                }, 12000), host.Status.Stage + " / " + guest.Status.Stage);
                long before = guest.Engine.Game.FramesReceived;
                Thread.Sleep(1000);
                s.AtLeast("race_frames_arrive", guest.Engine.Game.FramesReceived - before, 40, "frames in one second");

                // ---- the guest's game closes by itself; Restart game brings a fresh one ------------------
                guest.Engine.Crash();
                s.Check("guest_sees_why_its_game_closed", Wait(delegate { AppStatus x = guest.Status; return x.Game == GameProcessState.ExitedUnexpectedly && x.GameProblem == "The game closed by itself."; }, 3000),
                    guest.Status.Game + " / " + (guest.Status.GameProblem ?? "(null)"));
                s.Check("crashed_game_is_not_restarted_behind_the_players_back", guest.Engine.Launches == 1, "launches " + guest.Engine.Launches);
                guest.App.RestartGame();
                s.Check("restart_starts_a_fresh_game", Wait(delegate { return guest.Engine.Launches == 2 && guest.Engine.GameState == GameProcessState.Running && guest.Status.GameProblem == null; }, 5000),
                    "launches " + guest.Engine.Launches + ", state " + guest.Engine.GameState);

                // ---- back to the lobby: the barrier holds again -------------------------------------------
                host.App.ReturnToLobby();
                s.Check("back_in_the_lobby", Wait(delegate { RoomSnapshot a = host.Status.Room; RoomSnapshot b = guest.Status.Room; return a != null && b != null && a.Phase == RoomPhase.Lobby && b.Phase == RoomPhase.Lobby; }, 6000), "");
                guest.App.ReturnToLobby();
                s.Check("guest_cannot_use_host_buttons", Wait(delegate { return guest.Heard(AppTexts.HostOnly); }, 1000), "");

                // ---- Restart game while one is running: stop first, never two at once ---------------------
                int stopsBefore = host.Engine.Stops;
                host.App.RestartGame();
                s.Check("restart_stops_then_starts", Wait(delegate { return host.Engine.Launches == 2 && host.Engine.GameState == GameProcessState.Running; }, 5000)
                    && host.Engine.Stops == stopsBefore + 1, "launches " + host.Engine.Launches + ", stops " + host.Engine.Stops);
                s.Equal("never_two_games_at_once", 0, host.Engine.LaunchesWhileAlive + guest.Engine.LaunchesWhileAlive);

                // ---- a launch that fails (the game's port is taken) is shown, not retried in a loop --------
                guest.Engine.FailNextLaunch = true;
                guest.App.RestartGame();
                s.Check("failed_start_is_shown", Wait(delegate { AppStatus x = guest.Status; return x.Game == GameProcessState.ExitedUnexpectedly && x.GameProblem == Texts.XlinkRunning; }, 5000),
                    guest.Status.Game + " / " + (guest.Status.GameProblem ?? "(null)"));
                int launchesAfterFail = guest.Engine.Launches;
                Thread.Sleep(700);
                s.Equal("failed_start_is_not_retried_in_a_loop", launchesAfterFail, guest.Engine.Launches);
                guest.App.RestartGame();
                s.Check("next_restart_works", Wait(delegate { return guest.Engine.GameState == GameProcessState.Running && guest.Status.GameProblem == null; }, 5000), guest.Engine.GameState.ToString());

                // ---- the guest leaves ---------------------------------------------------------------------
                host.ClearMessages();
                guest.ClearMessages();
                guest.App.LeaveRoom();
                s.Check("guest_is_out_at_once", Wait(delegate { return guest.Status.Phase == AppPhase.Ready && guest.Status.Room == null; }, 2000), guest.Status.Phase.ToString());
                s.Check("guest_game_stopped", Wait(delegate { return guest.Engine.GameState == GameProcessState.NotRunning && guest.Engine.Game == null; }, 4000), guest.Engine.GameState.ToString());
                s.Check("guest_not_told_what_it_did_itself", !guest.Heard(Texts.YouLeft), "");
                s.Check("host_told_ben_left", Wait(delegate { return host.Members == 1 && host.Heard(Texts.Left("Ben")); }, 5000), "members " + host.Members);

                // ---- back in by invite; then the host closes the app --------------------------------------
                guest.App.JoinRoom(host.Status.Invite, "Ben");
                s.Check("guest_joined_by_invite", Wait(delegate { return guest.Status.Phase == AppPhase.InRoom && guest.Members == 2 && host.Members == 2; }, 12000),
                    "phase " + guest.Status.Phase + ", members " + guest.Members);
                s.Check("game_started_again_after_rejoin", Wait(delegate { return guest.Engine.GameState == GameProcessState.Running; }, 5000), guest.Engine.GameState.ToString());
                guest.ClearMessages();
                host.App.Shutdown();
                s.Check("host_shutdown_stops_its_game_and_engine", host.Engine.Disposed && host.Engine.GameState == GameProcessState.NotRunning, "");
                s.Check("guest_told_the_host_closed", Wait(delegate { return guest.Status.Phase == AppPhase.Ready && guest.Heard(UiMessageKind.Warning, Texts.HostClosed); }, 12000),
                    "phase " + guest.Status.Phase);
                s.Check("guest_game_stopped_when_the_room_closed", Wait(delegate { return guest.Engine.GameState == GameProcessState.NotRunning; }, 4000), guest.Engine.GameState.ToString());
                host.App.Shutdown();        // a second call does nothing
                host.App.CreateRoom("Ann"); // and nothing works after it
                Thread.Sleep(200);
                s.Check("nothing_happens_after_shutdown", host.App.Status.Phase != AppPhase.InRoom, host.App.Status.Phase.ToString());
                s.Equal("no_datagram_left_this_pc_host", 0, host.Net.RefusedSends);
                s.Check("logs_hold_no_address_or_code", !host.Engine.MemoryLog.Contains(annsPc) && !guest.Engine.MemoryLog.Contains(annsPc)
                    && !host.Engine.MemoryLog.Contains(bensPc) && !guest.Engine.MemoryLog.Contains(bensPc)
                    && !host.Engine.MemoryLog.Contains("203.0.113") && !guest.Engine.MemoryLog.Contains("203.0.113")
                    && (code.Length == 0 || (!host.Engine.MemoryLog.Contains(code) && !guest.Engine.MemoryLog.Contains(code)))
                    && !guest.Engine.MemoryLog.Contains("DDO1:"), "");
                s.Check("logs_hold_no_player_name_in_the_online_channel", !OnlineLogHas(host.Engine.MemoryLog, "Ann") && !OnlineLogHas(host.Engine.MemoryLog, "Ben")
                    && !OnlineLogHas(guest.Engine.MemoryLog, "Ann") && !OnlineLogHas(guest.Engine.MemoryLog, "Ben"), "");
            }
            finally
            {
                guest.Dispose();
                host.Dispose();
            }
        }

        private static bool OnlineLogHas(MemoryLog log, string word)
        {
            string[] lines = log.Snapshot();
            for (int i = 0; i < lines.Length; i++)
            {
                // MemoryLog lines are "online|source|text" or "app|source|text" (LogFormat.Line).
                if (lines[i].StartsWith("online|", StringComparison.Ordinal) && lines[i].IndexOf(word, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        private static void RefusalsAndCancel(Scn s)
        {
            int world = RigWorld.NextLoopbackOffset();
            string annsPc = RigAddress.Loopback(0, world).ToString();
            string bensPc = RigAddress.Loopback(1, world).ToString();
            Seat host = new Seat("Ann", annsPc, bensPc, null, true);
            Seat guest = new Seat("Ben", bensPc, annsPc, null, true);
            Seat fresh = null;
            try
            {
                // ---- wrong moment, wrong text ---------------------------------------------------------
                guest.App.StartMatch();
                guest.App.ReturnToLobby();
                guest.App.RestartGame();
                guest.App.LeaveRoom();
                s.Check("room_buttons_outside_a_room_say_so", guest.Heard(AppTexts.NotInRoom) && guest.Status.Phase == AppPhase.Ready, "");
                guest.ClearMessages();
                guest.App.JoinRoom("hello there", "Ben");
                s.Check("nonsense_is_a_bad_code", guest.Heard(UiMessageKind.Error, Texts.BadCode) && guest.Status.Phase == AppPhase.Ready, "");
                guest.ClearMessages();
                guest.App.JoinRoom("", "Ben");
                s.Check("blank_asks_for_a_code", guest.Heard(UiMessageKind.Error, Texts.EnterCode), "");
                guest.ClearMessages();
                string homeCode = RoomCode.Format(RoomCode.Encode(new IPEndPoint(IPAddress.Parse("192.168.1.20"), 47820), 77));
                guest.App.JoinRoom(homeCode, "Ben");
                s.Check("typed_code_for_a_home_address_is_refused", guest.Heard(UiMessageKind.Error, Texts.BadCode) && guest.Status.Phase == AppPhase.Ready, "");
                s.Equal("nothing_was_sent_for_it", 0, guest.Net.RefusedSends);

                // ---- a host with no internet address: invite only -------------------------------------
                host.App.CreateRoom("Ann");
                s.Check("room_without_internet_address", Wait(delegate { return host.Status.Phase == AppPhase.InRoom && host.Status.Room != null; }, 8000), host.Status.Phase.ToString());
                s.Check("no_code_but_an_invite", host.Status.RoomCode == null && !string.IsNullOrEmpty(host.Status.Invite), "code " + YesNo(host.Status.RoomCode != null));
                s.Check("no_game_switch_means_no_game", host.Engine.Launches == 0 && Wait(delegate { return host.Engine.MemoryLog.Contains(AppTexts.GameNotStartedInTest); }, 2000), "launches " + host.Engine.Launches);
                host.App.CreateRoom("Ann");
                s.Check("second_create_is_refused", Wait(delegate { return host.Heard(AppTexts.AlreadyInRoom); }, 1000), "");

                // ---- cancel a join that nobody answers --------------------------------------------------
                guest.ClearMessages();
                string nobody = RoomCode.Format(RoomCode.Encode(new IPEndPoint(IPAddress.Parse("203.0.113.50"), 47820), 4000));
                guest.App.JoinRoom(nobody, "Ben");
                s.Check("joining", guest.Status.Phase == AppPhase.Joining, guest.Status.Phase.ToString());
                guest.App.JoinRoom(nobody, "Ben");
                s.Check("second_join_while_joining_is_refused", guest.Heard(AppTexts.Busy), "");
                guest.ClearMessages();
                Thread.Sleep(600);
                guest.App.CancelJoin();
                s.Check("cancel_returns_at_once", guest.Status.Phase == AppPhase.Ready, guest.Status.Phase.ToString());
                Thread.Sleep(800);
                s.Check("cancel_shows_no_error", guest.Messages.Length == 0 && guest.Status.Phase == AppPhase.Ready, guest.Messages.Length + " messages");

                // ---- a join that nobody answers, left alone ----------------------------------------------
                guest.App.JoinRoom(nobody, "Ben");
                bool gaveUp = Wait(delegate { return guest.Status.Phase == AppPhase.Ready; }, Proto.JoinTimeoutMs + 4000);
                s.Check("no_answer_ends_with_a_sentence", gaveUp && guest.Messages.Length == 1 && guest.Messages[0].Kind == UiMessageKind.Error,
                    gaveUp ? (guest.Messages.Length > 0 ? guest.Messages[0].Text : "no message") : "still " + guest.Status.Phase);
                s.AtLeast("its_datagrams_were_stopped_at_this_pc", guest.Net.RefusedSends, 2, "refused sends");

                // ---- join by the room on the home network; a guest with different game files is refused ---
                guest.ClearMessages();
                guest.App.FindLanRooms();
                bool seen = Wait(delegate { return guest.LanRoomOf("Ann") != null; }, 3000);
                s.Check("lan_room_listed", seen, "");
                if (seen) guest.App.JoinLanRoom(guest.LanRoomOf("Ann"), "Ben");
                s.Check("joined_from_the_home_network_list", Wait(delegate { return guest.Status.Phase == AppPhase.InRoom && host.Members == 2; }, 12000), guest.Status.Phase.ToString());
                LanRoomEntry gone = new LanRoomEntry();
                gone.Id = 987654;
                fresh = new Seat("Cy", RigAddress.Loopback(2, world).ToString(), annsPc, null, true);
                fresh.App.JoinLanRoom(gone, "Cy");
                s.Check("unknown_lan_room_says_so", fresh.Heard(UiMessageKind.Error, AppTexts.LanRoomGone), "");

                // ---- settings: the host's "send twice" choice is remembered --------------------------------
                RoomSettings rs = host.Status.Room.Settings.Clone();
                rs.DuplicateSend = false;
                host.App.SetRoomSettings(rs);
                s.Check("room_setting_reaches_the_guest", Wait(delegate { RoomSnapshot r = guest.Status.Room; return r != null && !r.Settings.DuplicateSend; }, 4000), "");
                s.Check("room_setting_remembered", !host.Engine.SettingsStore.Load().DuplicateSend, "");

                // ---- the guest's app goes away without a word: the host notices -----------------------------
                host.ClearMessages();
                guest.App.Shutdown();
                s.Check("host_sees_the_guest_go", Wait(delegate { return host.Members == 1; }, 12000), "members " + host.Members);
                s.Check("shutdown_said_goodbye", host.Heard(Texts.Left("Ben")), "the host heard: " + (host.Messages.Length > 0 ? host.Messages[host.Messages.Length - 1].Text : "nothing"));
            }
            finally
            {
                if (fresh != null) fresh.Dispose();
                guest.Dispose();
                host.Dispose();
            }
        }
    }
}
