using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Ddo.Ui.SelfTest
{
    /// <summary>
    /// Opt-in tests (-window) that open the real window for a moment. They need a desktop but no
    /// click: the window is opened without taking the focus and closes by itself.
    /// </summary>
    internal static class WindowTests
    {
        public static void AddTo(TestRunner runner)
        {
            runner.Add("window.opens_maps_keys_and_shuts_down", RealWindow);
            // Must stay last: a WPF Application can be created only once in a process.
            runner.Add("window.ui_factory_runs_until_closed", FactoryRun);
        }

        private static void PumpFor(int ms)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < ms)
            {
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(delegate { }));
                Thread.Sleep(10);
            }
        }

        private static void Press(Window window, Key key)
        {
            PresentationSource source = PresentationSource.FromVisual(window);
            KeyEventArgs args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key);
            args.RoutedEvent = Keyboard.PreviewKeyDownEvent;
            window.RaiseEvent(args);
            PumpFor(60);
        }

        private static void RealWindow()
        {
            FakeAppController app = new FakeAppController();
            MainWindow window = new MainWindow(app);
            window.ShowActivated = false;
            window.Show();
            try
            {
                PumpFor(400);
                Check.Equal(Theme.ScreenWidth, window.Shell.ActualWidth, "the picture is laid out 1280 wide");
                Check.Equal(Theme.ScreenHeight, window.Shell.ActualHeight, "and 720 high, whatever the window's size");
                Check.Equal(PageId.MainMenu, window.Shell.CurrentPageId, "the main menu shows");
                List<string> problems = LayoutAudit.Run(window.Shell);
                Check.Equal(0, problems.Count, "the real window lays the menu out like the test picture: " + string.Join(" || ", problems.ToArray()));

                Press(window, Key.Enter);
                Check.Equal(PageId.Online, window.Shell.CurrentPageId, "Enter chooses");
                Press(window, Key.Right);
                Press(window, Key.Enter);
                Check.Equal(PageId.Join, window.Shell.CurrentPageId, "arrows move, Enter chooses");
                Press(window, Key.Space);
                Check.Equal(PageId.Join, window.Shell.CurrentPageId, "Space on the Join page is not Back or anything odd");
                Press(window, Key.Escape);
                Check.Equal(PageId.Online, window.Shell.CurrentPageId, "Esc goes back");
                Press(window, Key.Escape);
                Check.Equal(PageId.MainMenu, window.Shell.CurrentPageId, "Esc goes back again");
                Press(window, Key.Tab);
                Press(window, Key.Tab);
                Check.Equal(0, app.CountCalls("CreateRoom") + app.CountCalls("JoinRoom"), "none of this asked the app for a room");

                window.Width = 900;
                window.Height = 520;
                PumpFor(200);
                Check.Equal(Theme.ScreenWidth, window.Shell.ActualWidth, "a smaller window scales the picture instead of re-flowing it");

                Check.False(window.IsFullscreen, "not full screen at first");
                Press(window, Key.F11);
                PumpFor(300);
                Check.True(window.IsFullscreen, "F11 goes full screen");
                Check.Equal(WindowStyle.None, window.WindowStyle, "without a frame");
                Press(window, Key.F11);
                PumpFor(300);
                Check.False(window.IsFullscreen, "F11 again comes back");
                Check.Equal(WindowStyle.SingleBorderWindow, window.WindowStyle, "with its frame");

                // The game opens. Here the look at Dolphin's controller really runs on another thread.
                RoomBuilder b = new RoomBuilder();
                b.Stages[0] = GameStage.NotRunning;
                AppStatus opening = Scenes.InRoom(b.Build());
                opening.Game = GameProcessState.Starting;
                app.DolphinAnswer = PageTests.DolphinWithoutController();
                app.Set(opening);
                PumpFor(400);
                Check.Equal(PageId.Lobby, window.Shell.CurrentPageId, "the lobby shows");
                Check.Equal(1, app.CountCalls("CheckDolphin"), "the controller is looked up once");
                Check.Equal(1, window.Shell.Toasts.Items.Count, "one toast");
                Check.Equal(UiTexts.NoController(app.DolphinAnswer.Problem), window.Shell.Toasts.Items[0].Text, "that says what to do");
                Check.False(app.ShutdownCalled, "the app is not shut down while the window is open");
            }
            finally
            {
                window.Close();
            }
            PumpFor(100);
            Check.True(app.ShutdownCalled, "closing the window shuts the app down");
            Check.Equal(1, app.CountCalls("Shutdown"), "exactly once");
        }

        private static void FactoryRun()
        {
            FakeAppController app = new FakeAppController();
            DispatcherTimer closer = new DispatcherTimer();
            closer.Interval = TimeSpan.FromMilliseconds(900);
            closer.Tick += delegate
            {
                closer.Stop();
                if (Application.Current != null && Application.Current.MainWindow != null) Application.Current.MainWindow.Close();
            };
            closer.Start();
            int code = UiFactory.Run(app);
            Check.Equal(0, code, "the exit code");
            Check.True(app.ShutdownCalled, "Run returns after the window closed and the app was shut down");
            Check.Equal(1, app.CountCalls("Shutdown"), "exactly once");
        }
    }

    /// <summary>
    /// -demo: the real window on a pretend app that plays along (rooms fill up, a race starts,
    /// someone drops), so the pages can be looked at and driven by hand. Nothing is tested here and
    /// nothing touches the network, the game or the settings on this PC.
    /// </summary>
    internal static class Demo
    {
        private sealed class Due
        {
            public long AtMs;
            public Action Act;
        }

        private static readonly List<Due> schedule = new List<Due>();
        private static readonly Stopwatch watch = Stopwatch.StartNew();
        private static FakeAppController app;
        private static RoomBuilder room;
        private static int seenCalls;

        public static int Run()
        {
            app = new FakeAppController();
            DispatcherTimer timer = new DispatcherTimer();
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += delegate { Tick(); };
            timer.Start();
            return UiFactory.Run(app);
        }

        private static void After(int ms, Action act)
        {
            Due due = new Due();
            due.AtMs = watch.ElapsedMilliseconds + ms;
            due.Act = act;
            schedule.Add(due);
        }

        private static void Tick()
        {
            while (seenCalls < app.Calls.Count)
            {
                React(app.Calls[seenCalls]);
                seenCalls++;
            }
            long now = watch.ElapsedMilliseconds;
            for (int i = 0; i < schedule.Count; i++)
            {
                if (schedule[i].AtMs > now) continue;
                Action act = schedule[i].Act;
                schedule.RemoveAt(i);
                i--;
                act();
            }
        }

        private static void Show()
        {
            app.Set(Scenes.InRoom(room.Build()));
        }

        private static void React(string call)
        {
            if (call.StartsWith("CreateRoom", StringComparison.Ordinal))
            {
                schedule.Clear();
                room = new RoomBuilder();
                room.Players = 1;
                room.Stages[0] = GameStage.NotRunning;
                room.Why = "Waiting for at least one friend to join.";
                After(1200, Show);
                After(3000, delegate { room.Stages[0] = GameStage.Booted; Show(); });
                After(4500, delegate { room.Players = 2; room.Stages[1] = GameStage.Booted; room.Why = "Ben's game is not at Online Race yet."; Show(); app.Say(UiMessageKind.Info, "Ben joined."); });
                After(6500, delegate { room.Stages[0] = GameStage.AskedForAddress; room.Speeds[0] = 100; Show(); });
                After(8000, delegate { room.Players = 3; room.Stages[2] = GameStage.Booted; Show(); app.Say(UiMessageKind.Info, "Cleo joined."); });
                After(10000, delegate { room.Stages[1] = GameStage.AskedForAddress; room.Stages[2] = GameStage.AskedForAddress; room.Speeds[1] = 99; room.Speeds[2] = 97; room.Why = null; Show(); });
            }
            else if (call.StartsWith("JoinRoom", StringComparison.Ordinal) || call.StartsWith("JoinLanRoom", StringComparison.Ordinal))
            {
                schedule.Clear();
                room = new RoomBuilder();
                room.Players = 4;
                room.MySlot = 3;
                room.Stages[3] = GameStage.NotRunning;
                room.Why = "Dev's game is not at Online Race yet.";
                After(1500, Show);
                After(4000, delegate { room.Stages[3] = GameStage.Booted; Show(); });
                After(7000, delegate { room.Stages[3] = GameStage.AskedForAddress; room.Why = null; Show(); });
                After(11000, StartRace);
            }
            else if (call == "CancelJoin")
            {
                schedule.Clear();
            }
            else if (call == "StartMatch")
            {
                StartRace();
            }
            else if (call == "ReturnToLobby")
            {
                schedule.Clear();
                room.Phase = RoomPhase.Lobby;
                room.Players = Math.Max(2, room.Players);
                for (int i = 0; i < room.Players; i++) room.Stages[i] = GameStage.AskedForAddress;
                Show();
            }
            else if (call == "LeaveRoom")
            {
                schedule.Clear();
            }
            else if (call == "BeginConnectionTest")
            {
                After(2200, delegate
                {
                    AppStatus done = Scenes.Copy(app.Status);
                    done.ConnectionTestRunning = false;
                    done.Connection = Scenes.Report(HostAbility.Yes, NatKind.Easy, true, null);
                    app.Set(done);
                });
            }
            else if (call.StartsWith("BeginSetup", StringComparison.Ordinal))
            {
                string[] words = new string[] { "Checking Dolphin...", "Checking your disc image...", "Unpacking the game (the slow part)...",
                    "Adding the Online Race entry...", "Putting your private copy together...", "Getting Dolphin's settings ready..." };
                for (int i = 0; i <= 20; i++)
                {
                    int percent = i * 5;
                    string text = words[Math.Min(words.Length - 1, i / 4)];
                    After(300 + i * 350, delegate { app.Set(Scenes.SettingUp(SetupStep.Extracting, percent, text)); });
                }
                After(300 + 21 * 350, delegate { app.Set(Scenes.Ready()); app.Say(UiMessageKind.Info, "Setup finished."); });
            }
            else if (call == "FindLanRooms")
            {
                After(600, delegate { app.SeeLanRoom(Scenes.LanRoom(1, "Ben", 3, true, null)); });
                After(900, delegate { app.SeeLanRoom(Scenes.LanRoom(2, "Cleo", 8, false, Texts.RefusedFull)); });
            }
        }

        private static void StartRace()
        {
            if (room == null) return;
            schedule.Clear();
            room.Phase = RoomPhase.Linking;
            room.Why = null;
            for (int i = 0; i < room.Players; i++) room.Stages[i] = GameStage.Searching;
            Show();
            After(2500, delegate
            {
                room.Phase = RoomPhase.Racing;
                for (int i = 0; i < room.Players; i++)
                {
                    room.Stages[i] = GameStage.Racing;
                    room.Speeds[i] = 100 - i;
                }
                Show();
                app.Say(UiMessageKind.Info, "The race started.");
            });
            After(9000, delegate
            {
                int last = room.Players - 1;
                if (last == room.MySlot || last == 0) return;
                room.Stages[last] = GameStage.NotRunning;
                Show();
                app.Say(UiMessageKind.Warning, RoomBuilder.ShortNames[last] + " dropped: their game stopped answering.");
            });
        }
    }
}
