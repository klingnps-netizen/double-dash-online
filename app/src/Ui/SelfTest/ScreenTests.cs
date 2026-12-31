using System;
using System.Collections.Generic;
using System.IO;

namespace Ddo.Ui.SelfTest
{
    /// <summary>
    /// Builds every page in every state worth looking at, renders each to a PNG file in
    /// out/Ui/screens/ and audits its layout (nothing cut off, off screen, clipped or overlapping).
    /// </summary>
    internal static class ScreenTests
    {
        public static void AddTo(TestRunner runner)
        {
            runner.Add("screen.00_old_pictures_cleared", ClearOld);
            runner.Add("screen.setup_first_run", SetupFirstRun);
            runner.Add("screen.setup_dolphin_missing", SetupDolphinMissing);
            runner.Add("screen.setup_ready_to_start", SetupReady);
            runner.Add("screen.setup_no_controller", SetupNoController);
            runner.Add("screen.setup_progress", SetupProgressScene);
            runner.Add("screen.setup_failed", SetupFailedScene);
            runner.Add("screen.setup_stop_question", SetupStopQuestion);
            runner.Add("screen.main_menu", MainMenu);
            runner.Add("screen.main_menu_controller", MainMenuPad);
            runner.Add("screen.online_race", Online);
            runner.Add("screen.online_name_keyboard", OnlineKeyboard);
            runner.Add("screen.join_empty", JoinEmpty);
            runner.Add("screen.join_partial_with_home_rooms", JoinPartial);
            runner.Add("screen.join_wrong_code", JoinWrong);
            runner.Add("screen.busy_creating", BusyCreating);
            runner.Add("screen.busy_joining", BusyJoining);
            runner.Add("screen.lobby_host_alone", LobbyAlone);
            runner.Add("screen.lobby_host_two", LobbyTwo);
            runner.Add("screen.lobby_host_eight_long_names", LobbyEightLong);
            runner.Add("screen.lobby_guest_eight", LobbyGuestEight);
            runner.Add("screen.lobby_slow_pair_warning", LobbySlowPair);
            runner.Add("screen.lobby_still_connecting", LobbyConnecting);
            runner.Add("screen.lobby_invite_only", LobbyInviteOnly);
            runner.Add("screen.lobby_games_ahead_of_the_room", LobbyGamesAhead);
            runner.Add("screen.lobby_no_controller", LobbyNoController);
            runner.Add("screen.lobby_start_without_a_player", LobbyStartWithout);
            runner.Add("screen.lobby_leave_question_and_toasts", LobbyLeaveAndToasts);
            runner.Add("screen.match_linking", MatchLinking);
            runner.Add("screen.match_everyone_linked", MatchLinked);
            runner.Add("screen.match_racing_with_drops", MatchRacing);
            runner.Add("screen.match_guest_eight_long_names", MatchGuestLong);
            runner.Add("screen.connection_test_idle", TestIdle);
            runner.Add("screen.connection_test_running", TestRunning);
            runner.Add("screen.connection_test_good", TestGood);
            runner.Add("screen.connection_test_difficult", TestDifficult);
            runner.Add("screen.connection_test_home_only", TestHomeOnly);
            runner.Add("screen.settings", Settings);
            runner.Add("screen.settings_long_paths", SettingsLongPaths);
            runner.Add("screen.audit_catches_a_cut_off_text", AuditCatchesProblems);
        }

        private static void ClearOld()
        {
            // Old pictures must not be mistaken for this run's.
            string folder = Stage.ScreensFolder;
            Directory.CreateDirectory(folder);
            string[] old = Directory.GetFiles(folder, "*.png");
            for (int i = 0; i < old.Length; i++) File.Delete(old[i]);
            Check.Equal(0, Directory.GetFiles(folder, "*.png").Length, "the screens folder starts empty");
        }

        // ---- setup ------------------------------------------------------------------------------------

        private static void Fresh(FakeAppController app)
        {
            app.SetSettingsQuietly(new AppSettings());
        }

        private static void SetupFirstRun()
        {
            Stage s = new Stage(Scenes.NeedsSetup(), Fresh);
            s.Shoot("setup_first_run");
        }

        private static void SetupDolphinMissing()
        {
            Stage s = new Stage(Scenes.NeedsSetup(), delegate(FakeAppController app)
            {
                app.SetSettingsQuietly(new AppSettings());
                DolphinInfo missing = new DolphinInfo();
                missing.Problem = "Dolphin was not found in the usual places. Choose Dolphin.exe from the folder where you unpacked Dolphin.";
                app.DolphinAnswer = missing;
            });
            DiscInfo wrong = new DiscInfo();
            wrong.Problem = "This is the European version of the game. This app needs the USA version, revision 0 (game ID GM4E01).";
            s.App.DiscAnswer = wrong;
            s.Shell.DropFile("D:\\My Games\\GameCube\\Some Other Folder With A Long Name\\Mario Kart Double Dash (Europe) (En,Fr,De,Es,It).iso");
            s.Shoot("setup_dolphin_missing_wrong_disc");
        }

        private static void SetupReady()
        {
            Stage s = new Stage(Scenes.NeedsSetup());
            s.Shoot("setup_ready_to_start");
        }

        private static void SetupNoController()
        {
            Stage s = new Stage(Scenes.NeedsSetup(), delegate(FakeAppController app) { app.DolphinAnswer = PageTests.DolphinWithoutController(); });
            s.Shoot("setup_no_controller");
        }

        private static void SetupProgressScene()
        {
            Stage s = new Stage(Scenes.SettingUp(SetupStep.Extracting, 37, "Unpacking your disc image. This is the slow part - a few minutes on most PCs."));
            s.Shoot("setup_progress");
        }

        private static void SetupFailedScene()
        {
            Stage s = new Stage(Scenes.SetupFailed("Setup could not finish: there is not enough free space on this drive. About 1.5 GB is needed. Free some space and try again."));
            s.Shoot("setup_failed");
        }

        private static void SetupStopQuestion()
        {
            Stage s = new Stage(Scenes.SettingUp(SetupStep.Patching, 82, "Adding the Online Race entry to your copy of the game..."));
            s.Pad(NavKey.Back);
            s.Shoot("setup_stop_question");
        }

        // ---- menus ------------------------------------------------------------------------------------

        private static void MainMenu()
        {
            Stage s = new Stage();
            s.Shoot("main_menu");
        }

        private static void MainMenuPad()
        {
            Stage s = new Stage(null, delegate(FakeAppController app)
            {
                AppSettings settings = app.GetSettings();
                settings.PlayerName = RoomBuilder.LongNames[0];
                app.SetSettingsQuietly(settings);
            });
            s.Pad(NavKey.Down);
            s.Shoot("main_menu_controller_long_name");
        }

        private static void Online()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Online);
            s.Pump();
            s.Shoot("online_race");
            AppStatus tested = Scenes.Ready();
            tested.Connection = Scenes.Report(HostAbility.HomeNetworkOnly, NatKind.NoAnswer, false, null);
            AppSettings settings = s.App.GetSettings();
            settings.PlayerName = RoomBuilder.LongNames[4];
            s.App.SetSettingsQuietly(settings);
            s.Set(tested);
            s.Pad(NavKey.Right);
            s.Shoot("online_race_cannot_host_long_name");
        }

        private static void OnlineKeyboard()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Online);
            s.Pump();
            s.Click(s.Page<OnlinePage>().NameButton);
            for (int i = 0; i < 3; i++) s.Edit(EditKey.Backspace);
            s.Type(RoomBuilder.LongNames[0]);
            s.Shoot("online_name_keyboard_widest_name");
        }

        private static Stage JoinStage()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Join);
            s.Pump();
            return s;
        }

        private static void JoinEmpty()
        {
            Stage s = JoinStage();
            s.Shoot("join_empty_searching");
            s.Advance(Proto.LanSearchMs + 400);
            s.Pad(NavKey.Down);
            s.Shoot("join_empty_none_found_controller");
        }

        private static void JoinPartial()
        {
            Stage s = JoinStage();
            s.App.SeeLanRoom(Scenes.LanRoom(1, RoomBuilder.LongNames[0], 3, true, null));
            s.App.SeeLanRoom(Scenes.LanRoom(2, RoomBuilder.LongNames[1], 8, false, Texts.RefusedFull));
            s.App.SeeLanRoom(Scenes.LanRoom(3, "Dev", 1, false, Texts.RefusedClosed));
            s.Type("XFGV9Z");
            s.Shoot("join_partial_with_home_rooms");
        }

        private static void JoinWrong()
        {
            Stage s = JoinStage();
            s.Type("WWWW-WWWW-WWW");
            s.Type("W");
            JoinPage page = s.Page<JoinPage>();
            if (page.ErrorText == null)
            {
                // That happened to be a valid code; this one is refused by the host instead.
                s.Say(UiMessageKind.Error, Texts.RefusedBuild);
                s.Set(Scenes.Ready());
            }
            s.Shoot("join_wrong_code");
            Stage t = JoinStage();
            t.Type(Scenes.ValidCode());
            t.Say(UiMessageKind.Error, Texts.RefusedBuild);
            t.Set(Scenes.Ready());
            t.Shoot("join_refused_longest_reason");
        }

        private static void BusyCreating()
        {
            Stage s = new Stage(Scenes.Creating());
            s.Advance(700);
            s.Shoot("busy_creating");
        }

        private static void BusyJoining()
        {
            Stage s = new Stage(Scenes.Joining());
            s.Advance(300);
            s.Pad(NavKey.Down);
            s.Shoot("busy_joining");
        }

        // ---- lobby ------------------------------------------------------------------------------------

        private static void LobbyAlone()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 1;
            b.Stages[0] = GameStage.NotRunning;
            b.Why = "Waiting for at least one friend to join.";
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Shoot("lobby_host_alone_game_starting");
        }

        private static void LobbyTwo()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 2;
            b.Speeds[0] = 100;
            b.Speeds[1] = 99;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Point(s.Page<LobbyPage>().StartButton);
            s.Shoot("lobby_host_two_ready");
        }

        private static RoomBuilder EightLong()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 8;
            b.Long = true;
            for (int i = 0; i < 8; i++)
            {
                b.Speeds[i] = 100 - i * 5;
                b.OtherDolphin[i] = i == 3 || i == 6;
            }
            b.Stages[5] = GameStage.Booted;
            b.Stages[7] = GameStage.NotRunning;
            b.Rtt = delegate(int x, int y) { return 6 + x * 3 + y * 2; };
            b.Path = delegate(int x, int y) { return y == 6 ? LinkPath.ViaHost : (y == 1 ? LinkPath.Lan : LinkPath.Direct); };
            b.Why = RoomBuilder.LongNames[5] + "'s game is not at Online Race yet, and " + RoomBuilder.LongNames[7] + "'s game is not running.";
            return b;
        }

        private static void LobbyEightLong()
        {
            Stage s = new Stage(Scenes.InRoom(EightLong().Build()));
            s.Shoot("lobby_host_eight_long_names");
        }

        private static void LobbyGuestEight()
        {
            RoomBuilder b = EightLong();
            b.MySlot = 5;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Pad(NavKey.Down);
            s.Shoot("lobby_guest_eight_long_names_controller");
        }

        private static void LobbySlowPair()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 8;
            b.Long = true;
            b.Rtt = delegate(int x, int y) { return x == 0 && y == 4 ? 187 : (y == 6 ? 33 : 11); };
            b.Path = delegate(int x, int y) { return x == 0 && y == 4 ? LinkPath.ViaHost : LinkPath.Direct; };
            for (int i = 0; i < 8; i++) b.Speeds[i] = i == 2 ? 64 : 100;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            Check.True(page.Summary.LimitExceeded, "the scene is beyond the limit");
            s.Shoot("lobby_slow_pair_warning_widest_names");
        }

        private static void LobbyConnecting()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 5;
            b.Long = true;
            b.Path = delegate(int x, int y) { return y == 4 ? LinkPath.None : LinkPath.Direct; };
            b.Rtt = delegate(int x, int y) { return 27; };
            b.Stages[4] = GameStage.NotRunning;
            b.Why = Texts.StillConnecting(RoomBuilder.LongNames[0], RoomBuilder.LongNames[4]);
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Shoot("lobby_still_connecting_amber");
            b.Path = delegate(int x, int y) { return x == 0 && y == 4 ? LinkPath.None : LinkPath.Direct; };
            s.Set(Scenes.InRoom(b.Build()));
            s.Shoot("lobby_one_pair_connecting_widest_names");
        }

        private static void LobbyInviteOnly()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 3;
            b.Code = "";
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Shoot("lobby_host_invite_only");
            b.MySlot = 2;
            Stage g = new Stage(Scenes.InRoom(b.Build()));
            g.Shoot("lobby_guest_invite_only");
        }

        private static void LobbyGamesAhead()
        {
            // A slow lobby: the games were held for 20 seconds, then found each other by themselves.
            RoomBuilder b = new RoomBuilder();
            b.Players = 3;
            for (int i = 0; i < 3; i++) b.Stages[i] = GameStage.Racing;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Shoot("lobby_games_ahead_host");
            b.MySlot = 1;
            Stage g = new Stage(Scenes.InRoom(b.Build()));
            g.Shoot("lobby_games_ahead_guest");
        }

        private static void LobbyNoController()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 3;
            b.Stages[0] = GameStage.NotRunning;
            AppStatus before = Scenes.InRoom(b.Build());
            before.Game = GameProcessState.NotRunning;
            Stage s = new Stage(before);
            s.App.DolphinAnswer = PageTests.DolphinWithoutController();
            AppStatus opening = Scenes.InRoom(b.Build());
            opening.Game = GameProcessState.Starting;
            s.Set(opening);
            s.Shoot("lobby_no_controller_game_opens");
            s.Advance(20000);
            b.Stages[0] = GameStage.Booted;
            s.Set(Scenes.InRoom(b.Build()));
            s.Shoot("lobby_no_controller_host");
            b.Phase = RoomPhase.Linking;
            for (int i = 0; i < 3; i++) b.Stages[i] = GameStage.Searching;
            s.Set(Scenes.InRoom(b.Build()));
            s.Shoot("match_no_controller_host");
        }

        private static void LobbyStartWithout()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.Stages[3] = GameStage.Booted;
            b.Why = Texts.WaitingForOnlineRace("Dev");
            AppStatus status = Scenes.InRoom(b.Build());
            status.WhyNotStart = null;
            Stage s = new Stage(status);
            s.Shoot("lobby_start_without_a_player");
        }

        private static void LobbyLeaveAndToasts()
        {
            RoomBuilder b = EightLong();
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Say(UiMessageKind.Info, RoomBuilder.LongNames[0] + " joined.");
            s.Say(UiMessageKind.Warning, RoomBuilder.LongNames[4] + " left: their connection was lost for too long.");
            s.Say(UiMessageKind.Error, "Your game closed by itself. Press Restart game to open it again.");
            s.Say(UiMessageKind.Info, "Room code copied. Paste it to your friends.");
            s.Shoot("lobby_four_toasts");
            s.Pad(NavKey.Back);
            s.Shoot("lobby_close_question");
            RoomBuilder g = new RoomBuilder();
            g.Players = 2;
            g.MySlot = 1;
            Stage guest = new Stage(Scenes.InRoom(g.Build()));
            guest.Key(NavKey.Back);
            guest.Key(NavKey.Right);
            guest.Shoot("lobby_leave_question");
        }

        // ---- match --------------------------------------------------------------------------------------

        private static void MatchLinking()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.Phase = RoomPhase.Linking;
            b.Stages[0] = GameStage.Linked;
            b.Stages[1] = GameStage.Searching;
            b.Stages[2] = GameStage.Searching;
            b.Stages[3] = GameStage.Booted;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Shoot("match_linking_host");
            RoomBuilder w = EightLong();
            w.Phase = RoomPhase.Linking;
            for (int i = 0; i < 8; i++) w.Stages[i] = GameStage.Linked;
            w.Stages[4] = GameStage.Booted;
            Stage h = new Stage(Scenes.InRoom(w.Build()));
            h.Shoot("match_linking_host_without_a_long_name");
            RoomBuilder e = EightLong();
            e.Phase = RoomPhase.Linking;
            e.MySlot = 3;
            for (int i = 0; i < 8; i++) e.Stages[i] = i < 5 ? GameStage.Linked : GameStage.Searching;
            Stage g = new Stage(Scenes.InRoom(e.Build()));
            g.Shoot("match_linking_guest_eight_long_names");
        }

        private static void MatchLinked()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.Phase = RoomPhase.Linking;
            for (int i = 0; i < 4; i++) b.Stages[i] = GameStage.Linked;
            b.Stages[3] = GameStage.Searching;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Shoot("match_one_still_looking_host");
            b.Stages[3] = GameStage.Linked;
            s.Set(Scenes.InRoom(b.Build()));
            s.Shoot("match_everyone_linked_host");
            // Somebody pressed START in the game: the race menus.
            b.Phase = RoomPhase.Racing;
            for (int i = 0; i < 4; i++) b.Stages[i] = GameStage.Racing;
            s.Set(Scenes.InRoom(b.Build()));
            s.Shoot("match_settings_host");
            b.MySlot = 2;
            Stage g = new Stage(Scenes.InRoom(b.Build()));
            g.Shoot("match_settings_guest");
            // The room calls the race on while two games are still looking for the others.
            b.Stages[2] = GameStage.Searching;
            b.Stages[3] = GameStage.Searching;
            g.Set(Scenes.InRoom(b.Build()));
            g.Shoot("match_two_not_connected_guest");
            b.MySlot = 0;
            s.Set(Scenes.InRoom(b.Build()));
            s.Shoot("match_two_not_connected_host");
            b.MySlot = 2;
            b.Stages[3] = GameStage.Racing;
            // This player's game was closed and opened again: the race goes on without it.
            b.Stages[2] = GameStage.Booted;
            g.Set(Scenes.InRoom(b.Build()));
            g.Shoot("match_guest_left_out");
        }

        private static void MatchRacing()
        {
            RoomBuilder b = EightLong();
            b.Phase = RoomPhase.Racing;
            for (int i = 0; i < 8; i++) b.Stages[i] = GameStage.Racing;
            b.Stages[6] = GameStage.NotRunning;
            b.Why = null;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Say(UiMessageKind.Info, "The race started.");
            s.Advance(4100);
            s.Say(UiMessageKind.Warning, RoomBuilder.LongNames[6] + " dropped: their game stopped answering for 6 seconds.");
            s.Advance(8000);
            s.Say(UiMessageKind.Error, RoomBuilder.LongNames[0] + "'s game is running at 61% speed, which slows the race for everyone.");
            s.Advance(11000);
            s.Say(UiMessageKind.Warning, RoomBuilder.LongNames[4] + " dropped: the connection to them was lost for too long.");
            s.Advance(8000);
            s.Shoot("match_racing_eight_long_names_with_drops");
        }

        private static void MatchGuestLong()
        {
            RoomBuilder b = EightLong();
            b.Phase = RoomPhase.Racing;
            b.MySlot = 4;
            for (int i = 0; i < 8; i++) b.Stages[i] = GameStage.Racing;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Say(UiMessageKind.Warning, RoomBuilder.LongNames[1] + " dropped: their game stopped answering.");
            s.Pad(NavKey.Right);
            s.Shoot("match_guest_eight_long_names");
            AppStatus crashed = Scenes.InRoom(b.Build());
            crashed.Game = GameProcessState.ExitedUnexpectedly;
            crashed.Stage = GameStage.NotRunning;
            s.Set(crashed);
            s.Shoot("match_guest_own_game_closed");
        }

        // ---- connection test ------------------------------------------------------------------------------

        private static Stage TestStage(AppStatus status)
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.ConnectionTest);
            s.Pump();
            if (status != null) s.Set(status);
            return s;
        }

        private static void TestIdle()
        {
            TestStage(null).Shoot("connection_test_idle");
        }

        private static void TestRunning()
        {
            AppStatus status = Scenes.Ready();
            status.ConnectionTestRunning = true;
            TestStage(status).Shoot("connection_test_running");
        }

        private static void TestGood()
        {
            AppStatus status = Scenes.Ready();
            status.Connection = Scenes.Report(HostAbility.Yes, NatKind.Easy, true, null);
            Stage s = TestStage(status);
            Check.Equal("Good. Friends can connect to you directly.", s.Page<ConnectionTestPage>().HeadlineText, "the headline");
            s.Shoot("connection_test_good");
        }

        private static void TestDifficult()
        {
            AppStatus status = Scenes.Ready();
            status.Connection = Scenes.Report(HostAbility.Unlikely, NatKind.Difficult, false, null);
            TestStage(status).Shoot("connection_test_difficult");
            // The tester's own sentences, as long as they may get.
            AppStatus own = Scenes.Ready();
            own.Connection = Scenes.Report(HostAbility.Probably, NatKind.Easy, false,
                "Probably fine. Most friends will be able to connect to you, but a few with difficult routers may not.",
                "Your router is the easy kind: it keeps the same way in for every friend, so most of them can find it.",
                "Your router did not open the port by itself. If a friend cannot join, forward UDP port 47820 to this PC.",
                "Both test servers answered, and they agree about how your connection looks from outside.",
                "The answers took about a quarter of a second, which is normal for this kind of test.");
            TestStage(own).Shoot("connection_test_tester_sentences");
        }

        private static void TestHomeOnly()
        {
            AppStatus status = Scenes.Ready();
            status.Connection = Scenes.Report(HostAbility.HomeNetworkOnly, NatKind.NoAnswer, false, null);
            Stage s = TestStage(status);
            s.Pad(NavKey.Right);
            s.Shoot("connection_test_home_only");
        }

        // ---- settings -------------------------------------------------------------------------------------

        private static void Settings()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Settings);
            s.Pump();
            s.Shoot("settings");
        }

        private static void SettingsLongPaths()
        {
            Stage s = new Stage(null, delegate(FakeAppController app)
            {
                AppSettings settings = new AppSettings();
                settings.PlayerName = RoomBuilder.LongNames[0];
                settings.DolphinPath = "D:\\Program Files (x86)\\Emulators And Other Things\\GameCube And Wii\\Dolphin Emulator 2612 Portable\\Dolphin-x64\\Dolphin.exe";
                settings.DiscImagePath = "\\\\HOME-SERVER\\Shared Media\\Disc Images\\GameCube\\Racing Games\\Mario Kart - Double Dash!! (USA) (Rev 0) [verified good dump].rvz";
                settings.Fullscreen = false;
                settings.DuplicateSend = false;
                app.SetSettingsQuietly(settings);
            });
            s.Shell.Go(PageId.Settings);
            s.Pump();
            s.Pad(NavKey.Down);
            s.Pad(NavKey.Down);
            s.Shoot("settings_long_paths_controller");
        }

        // ---- the audit itself ---------------------------------------------------------------------------------

        private static void AuditCatchesProblems()
        {
            // A check that cannot fail proves nothing: break a page on purpose and expect the audit to object.
            RoomBuilder b = new RoomBuilder();
            b.Players = 8;
            b.Long = true;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            Check.True(LayoutAudit.CountText(s.Shell) > 40, "the audit sees the page's text");
            Check.Equal(0, LayoutAudit.Run(s.Shell).Count, "the unbroken page passes");
            LobbyPage page = s.Page<LobbyPage>();
            page.Cards[0].NameBlock.FontSize = 40;
            page.Cards[0].NameBlock.TextWrapping = System.Windows.TextWrapping.NoWrap;
            List<string> cut = LayoutAudit.Run(s.Shell);
            Check.True(cut.Count > 0, "a name that is too wide for its card is caught");
            Check.Contains(string.Join("|", cut.ToArray()), "WWWW", "and named");

            Stage t = new Stage();
            MainMenuPage menu = t.Page<MainMenuPage>();
            menu.QuitButton.Margin = new System.Windows.Thickness(0, 0, -900, 0);
            menu.QuitButton.Width = 600;
            List<string> off = LayoutAudit.Run(t.Shell);
            Check.True(off.Count > 0, "a button pushed off the screen is caught");

            Stage u = new Stage();
            MainMenuPage menu2 = u.Page<MainMenuPage>();
            double step = menu2.SettingsButton.TransformToAncestor(u.Shell).Transform(new System.Windows.Point(0, 0)).Y
                - menu2.TestButton.TransformToAncestor(u.Shell).Transform(new System.Windows.Point(0, 0)).Y;
            System.Windows.Thickness was = menu2.SettingsButton.Margin;
            menu2.SettingsButton.Margin = new System.Windows.Thickness(was.Left, was.Top - step, was.Right, was.Bottom);
            List<string> over = LayoutAudit.Run(u.Shell);
            Check.True(over.Count > 0, "text printed over other text is caught");

            int pictures = Directory.GetFiles(Stage.ScreensFolder, "*.png").Length;
            Check.True(pictures >= 40, "every scene left a picture in out/Ui/screens (" + pictures + ")");
        }
    }
}
