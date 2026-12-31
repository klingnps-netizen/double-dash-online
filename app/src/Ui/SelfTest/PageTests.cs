using System;
using System.Collections.Generic;

namespace Ddo.Ui.SelfTest
{
    /// <summary>
    /// Drives whole pages against the fake app: the same steps a controller, keyboard or mouse
    /// would send, then a look at what the page shows and what it asked the app to do.
    /// </summary>
    internal static class PageTests
    {
        public static void AddTo(TestRunner runner)
        {
            runner.Add("menu.pad_walks_in_and_back", MenuWalk);
            runner.Add("menu.mouse_and_keyboard", MenuMouseAndKeyboard);
            runner.Add("menu.quit", MenuQuit);
            runner.Add("nav.every_button_reachable_on_every_page", EveryButtonReachable);
            runner.Add("nav.tab_visits_everything", TabVisitsEverything);
            runner.Add("online.create_room", OnlineCreate);
            runner.Add("online.name_with_on_screen_keyboard", OnlineNameKeyboard);
            runner.Add("join.typing_joins_when_complete", JoinTyping);
            runner.Add("join.on_screen_keys_with_pad", JoinPadKeys);
            runner.Add("join.wrong_code_is_said_plainly", JoinWrongCode);
            runner.Add("join.refused_keeps_the_code", JoinRefused);
            runner.Add("join.paste_code_invite_and_rubbish", JoinPaste);
            runner.Add("join.cancel_while_joining", JoinCancel);
            runner.Add("join.home_network_rooms", JoinLanRooms);
            runner.Add("lobby.host_start_gate", LobbyStartGate);
            runner.Add("lobby.copy_code_and_invite", LobbyCopy);
            runner.Add("lobby.guest_sees_no_host_controls", LobbyGuest);
            runner.Add("lobby.host_settings", LobbyHostSettings);
            runner.Add("lobby.leaving_asks_first", LobbyLeave);
            runner.Add("lobby.eight_long_names_shown_in_full", LobbyLongNames);
            runner.Add("lobby.warns_beyond_the_game_limit", LobbyWarning);
            runner.Add("lobby.says_when_no_controller_is_set_up", LobbyNoController);
            runner.Add("ingame.shows_who_is_racing", InGameRows);
            runner.Add("ingame.drops_are_listed_and_back_is_safe", InGameHistory);
            runner.Add("setup.first_run_flow", SetupFlow);
            runner.Add("setup.problems_in_plain_words", SetupProblems);
            runner.Add("setup.drop_a_file", SetupDrop);
            runner.Add("setup.says_when_no_controller_is_set_up", SetupNoController);
            runner.Add("test.connection_test_flow", ConnectionTestFlow);
            runner.Add("settings.everything_saves", SettingsFlow);
            runner.Add("settings.paths", SettingsPaths);
            runner.Add("shell.toasts_come_and_go", ShellToasts);
            runner.Add("shell.status_bursts_are_merged", ShellCoalesce);
            runner.Add("shell.dialog_closes_when_the_page_is_forced", ShellOverlayDropped);
            runner.Add("shell.detach_stops_listening", ShellDetach);
            runner.Add("shell.hints_follow_the_input_device", ShellHints);
        }

        // ---- main menu ------------------------------------------------------------------------------

        private static void MenuWalk()
        {
            Stage s = new Stage();
            Check.Equal(PageId.MainMenu, s.PageNow, "starts on the main menu when setup is done");
            Check.Equal(UiTexts.MenuOnlineRace, s.FocusedText, "ONLINE RACE has the highlight first");
            s.Pad(NavKey.Accept);
            Check.Equal(PageId.Online, s.PageNow, "A opens Online Race");
            Check.Equal(UiTexts.CreateRoom, s.FocusedText, "Create a Room has the highlight");
            s.Pad(NavKey.Right);
            Check.Equal(UiTexts.JoinRoom, s.FocusedText, "right moves to Join a Room");
            s.Pad(NavKey.Accept);
            Check.Equal(PageId.Join, s.PageNow, "A opens Join");
            s.Pad(NavKey.Back);
            Check.Equal(PageId.Online, s.PageNow, "B goes back to Online Race");
            s.Pad(NavKey.Back);
            Check.Equal(PageId.MainMenu, s.PageNow, "B goes back to the main menu");
            s.Pad(NavKey.Back);
            Check.Equal(PageId.MainMenu, s.PageNow, "B on the main menu does nothing");
            Check.Equal(0, s.QuitCalls, "and does not quit");
            Check.Equal(0, s.App.CountCalls("CreateRoom") + s.App.CountCalls("JoinRoom"), "nothing was asked of the app");
        }

        private static void MenuMouseAndKeyboard()
        {
            Stage s = new Stage();
            MainMenuPage menu = s.Page<MainMenuPage>();
            s.MouseHover(menu.SettingsButton);
            Check.True(menu.SettingsButton.IsFocusedNow, "the mouse moves the same highlight");
            Check.False(menu.OnlineButton.IsFocusedNow, "only one thing is highlighted");
            s.Key(NavKey.Accept);
            Check.Equal(PageId.Settings, s.PageNow, "Enter chooses what the mouse pointed at");
            s.Key(NavKey.Back);
            Check.Equal(PageId.MainMenu, s.PageNow, "Esc goes back");
            s.MouseClick(s.Page<MainMenuPage>().TestButton);
            Check.Equal(PageId.ConnectionTest, s.PageNow, "a click opens Connection Test");
            Check.Equal(InputKind.Mouse, s.Shell.LastInput, "the hint bar knows the mouse is in use");
        }

        private static void MenuQuit()
        {
            Stage s = new Stage();
            s.Click(s.Page<MainMenuPage>().QuitButton);
            Check.Equal(1, s.QuitCalls, "Quit closes the window");
        }

        // ---- reachability -----------------------------------------------------------------------------

        private sealed class NamedStage
        {
            public string Name;
            public Stage Stage;
        }

        private static List<NamedStage> AllScenes()
        {
            List<NamedStage> list = new List<NamedStage>();
            Add(list, "main menu", new Stage());
            Stage online = new Stage();
            online.Click(online.Page<MainMenuPage>().OnlineButton);
            Add(list, "online", online);
            Stage join = new Stage();
            join.Shell.Go(PageId.Join);
            join.Pump();
            join.App.SeeLanRoom(Scenes.LanRoom(1, "Ben", 3, true, null));
            join.App.SeeLanRoom(Scenes.LanRoom(2, "Cleo", 8, false, Texts.RefusedFull));
            join.App.SeeLanRoom(Scenes.LanRoom(3, "Dev", 1, true, null));
            join.Pump();
            Add(list, "join", join);
            Add(list, "joining", new Stage(Scenes.Joining()));
            RoomBuilder host = new RoomBuilder();
            host.Players = 8;
            Add(list, "lobby host", new Stage(Scenes.InRoom(host.Build())));
            RoomBuilder guest = new RoomBuilder();
            guest.Players = 5;
            guest.MySlot = 3;
            Add(list, "lobby guest", new Stage(Scenes.InRoom(guest.Build())));
            RoomBuilder racing = new RoomBuilder();
            racing.Players = 4;
            racing.Phase = RoomPhase.Racing;
            Add(list, "racing host", new Stage(Scenes.InRoom(racing.Build())));
            racing.MySlot = 2;
            Add(list, "racing guest", new Stage(Scenes.InRoom(racing.Build())));
            Add(list, "setup", new Stage(Scenes.NeedsSetup()));
            Add(list, "setup running", new Stage(Scenes.SettingUp(SetupStep.Patching, 60, "Adding the Online Race entry to the game...")));
            Stage test = new Stage();
            test.Shell.Go(PageId.ConnectionTest);
            test.Pump();
            Add(list, "connection test", test);
            Stage settings = new Stage();
            settings.Shell.Go(PageId.Settings);
            settings.Pump();
            Add(list, "settings", settings);
            Stage confirm = new Stage(Scenes.InRoom(host.Build()));
            confirm.Key(NavKey.Back);
            Add(list, "confirm dialog", confirm);
            Stage keyboard = new Stage();
            keyboard.Shell.Go(PageId.Online);
            keyboard.Pump();
            keyboard.Click(keyboard.Page<OnlinePage>().NameButton);
            Add(list, "keyboard dialog", keyboard);
            return list;
        }

        private static void Add(List<NamedStage> list, string name, Stage stage)
        {
            NamedStage named = new NamedStage();
            named.Name = name;
            named.Stage = stage;
            list.Add(named);
        }

        private static List<INavItem> Usable(Stage s)
        {
            NavSurface top = s.Shell.Top;
            INavItem before = top.Scope.Current;
            List<INavItem> usable = new List<INavItem>();
            for (int i = 0; i < top.Scope.Items.Count; i++)
            {
                INavItem item = top.Scope.Items[i];
                top.Scope.Focus(item);
                if (top.Scope.Current == item) usable.Add(item);
            }
            if (before != null) top.Scope.Focus(before);
            return usable;
        }

        private static string NameOf(INavItem item)
        {
            NavButton button = item as NavButton;
            return button == null ? item.GetType().Name : "'" + button.Text + "'";
        }

        private static void EveryButtonReachable()
        {
            NavKey[] directions = new NavKey[] { NavKey.Up, NavKey.Down, NavKey.Left, NavKey.Right };
            List<NamedStage> scenes = AllScenes();
            int buttons = 0;
            for (int n = 0; n < scenes.Count; n++)
            {
                Stage s = scenes[n].Stage;
                s.Pump();
                NavSurface top = s.Shell.Top;
                top.Scope.EnsureValid();
                INavItem start = top.Scope.Current;
                List<INavItem> usable = Usable(s);
                if (usable.Count == 0) continue;
                Check.NotNull(start, scenes[n].Name + ": something has the highlight");
                List<INavItem> reached = new List<INavItem>();
                Queue<INavItem> todo = new Queue<INavItem>();
                reached.Add(start);
                todo.Enqueue(start);
                while (todo.Count > 0)
                {
                    INavItem at = todo.Dequeue();
                    for (int d = 0; d < directions.Length; d++)
                    {
                        top.Scope.Focus(at);
                        top.Scope.Move(directions[d]);
                        INavItem next = top.Scope.Current;
                        if (next != null && !reached.Contains(next))
                        {
                            reached.Add(next);
                            todo.Enqueue(next);
                        }
                    }
                }
                for (int i = 0; i < usable.Count; i++)
                {
                    Check.True(reached.Contains(usable[i]),
                        scenes[n].Name + ": " + NameOf(usable[i]) + " can be reached with the stick from " + NameOf(start));
                }
                // And the way back: from every button the first one can be reached again.
                for (int i = 0; i < usable.Count; i++)
                {
                    List<INavItem> seen = new List<INavItem>();
                    Queue<INavItem> walk = new Queue<INavItem>();
                    seen.Add(usable[i]);
                    walk.Enqueue(usable[i]);
                    bool home = usable[i] == start;
                    while (walk.Count > 0 && !home)
                    {
                        INavItem at = walk.Dequeue();
                        for (int d = 0; d < directions.Length && !home; d++)
                        {
                            top.Scope.Focus(at);
                            top.Scope.Move(directions[d]);
                            INavItem next = top.Scope.Current;
                            if (next == start) home = true;
                            else if (next != null && !seen.Contains(next))
                            {
                                seen.Add(next);
                                walk.Enqueue(next);
                            }
                        }
                    }
                    Check.True(home, scenes[n].Name + ": from " + NameOf(usable[i]) + " the stick can get back to " + NameOf(start));
                }
                buttons += usable.Count;
            }
            Check.True(buttons > 100, "the walk covered the buttons of every page (" + buttons + ")");
        }

        private static void TabVisitsEverything()
        {
            List<NamedStage> scenes = AllScenes();
            for (int n = 0; n < scenes.Count; n++)
            {
                Stage s = scenes[n].Stage;
                List<INavItem> usable = Usable(s);
                if (usable.Count == 0) continue;
                NavSurface top = s.Shell.Top;
                INavItem start = top.Scope.Current;
                List<INavItem> seen = new List<INavItem>();
                for (int i = 0; i < usable.Count; i++)
                {
                    s.Tab(1);
                    INavItem now = top.Scope.Current;
                    Check.False(seen.Contains(now), scenes[n].Name + ": Tab does not visit " + NameOf(now) + " twice in one round");
                    seen.Add(now);
                }
                Check.True(top.Scope.Current == start, scenes[n].Name + ": a full round of Tab ends where it started");
                s.Tab(-1);
                Check.True(top.Scope.Current == seen[Math.Max(0, seen.Count - 2)],
                    scenes[n].Name + ": Shift+Tab goes the other way");
            }
        }

        // ---- online race --------------------------------------------------------------------------------

        private static void OnlineCreate()
        {
            Stage s = new Stage();
            s.Pad(NavKey.Accept);
            s.Pad(NavKey.Accept);
            Check.Equal("CreateRoom:Ann", s.App.LastCall, "Create a Room asks the app, with the player's name");
            Check.Equal(PageId.Busy, s.PageNow, "a waiting page shows");
            BusyPage busy = s.Page<BusyPage>();
            Check.Equal(UiTexts.CreatingTitle, busy.TitleText, "it says the room is being created");
            Check.False(busy.CancelButton.CanFocus, "creating cannot be cancelled, so no Cancel is offered");
            s.Pad(NavKey.Accept);
            s.Pad(NavKey.Back);
            Check.Equal(1, s.App.Calls.Count, "pressing buttons while creating asks nothing more");
            RoomBuilder b = new RoomBuilder();
            b.Players = 1;
            s.Set(Scenes.InRoom(b.Build()));
            Check.Equal(PageId.Lobby, s.PageNow, "the lobby opens when the room exists");
            Check.Equal("XFGV-9Z91-KBXX", s.Page<LobbyPage>().CodeShown, "with the room code shown");
        }

        private static void OnlineNameKeyboard()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Online);
            s.Pump();
            OnlinePage page = s.Page<OnlinePage>();
            Check.Equal("Ann", page.NameButton.ValueText, "the name row shows the current name");
            s.Click(page.NameButton);
            TextEntryOverlay keyboard = s.Overlay<TextEntryOverlay>();
            Check.Equal("Ann", keyboard.CurrentText, "the keyboard starts with the current name");
            Check.True(s.Shell.WantsText, "typing goes to the name while the keyboard is open");
            s.Pad(NavKey.Extra1);
            s.Pad(NavKey.Extra1);
            Check.Equal("A", keyboard.CurrentText, "X deletes");
            Check.Equal("Q", s.FocusedText, "the highlight starts on Q");
            s.Pad(NavKey.Accept);
            s.Pad(NavKey.Right);
            s.Pad(NavKey.Accept);
            Check.Equal("AQW", keyboard.CurrentText, "A types the highlighted key");
            s.Pad(NavKey.Back);
            Check.IsNull(s.Shell.CurrentOverlay, "B closes the keyboard");
            Check.Equal(0, s.App.CountCalls("SaveSettings"), "and saves nothing");
            Check.Equal("Ann", page.NameButton.ValueText, "the name is unchanged");

            s.Click(page.NameButton);
            keyboard = s.Overlay<TextEntryOverlay>();
            s.Edit(EditKey.Backspace);
            s.Edit(EditKey.Backspace);
            s.Edit(EditKey.Backspace);
            s.Type("Maximilian the Great and then some");
            Check.Equal(Proto.MaxNameLength, keyboard.CurrentText.Length, "a name stops at 20 characters");
            Check.Equal(UiTexts.KbDone, s.FocusedText, "after typing, Enter means Done");
            s.Key(NavKey.Accept);
            Check.IsNull(s.Shell.CurrentOverlay, "Done closes the keyboard");
            Check.Equal("Maximilian the Great", s.App.GetSettings().PlayerName, "the name was saved");
            Check.Equal("Maximilian the Great", page.NameButton.ValueText, "and shows on the page");
            s.Click(page.CreateButton);
            Check.Equal("CreateRoom:Maximilian the Great", s.App.LastCall, "the new name is used for the room");
        }

        // ---- join ---------------------------------------------------------------------------------------

        private static Stage OnJoinPage()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Join);
            s.Pump();
            Check.Equal(PageId.Join, s.PageNow, "the Join page is showing");
            return s;
        }

        private static void JoinTyping()
        {
            Stage s = OnJoinPage();
            JoinPage page = s.Page<JoinPage>();
            Check.Equal(1, s.App.CountCalls("FindLanRooms"), "opening the page looks for rooms on the home network");
            Check.Equal(UiTexts.CodeProgress(0), page.StatusText, "says what a code looks like");
            s.Type("xfgv-9z91 kbx");
            Check.Equal("XFGV9Z91KBX", page.Model.Text, "dashes and spaces are skipped, letters made capital");
            Check.Equal("XFGV9Z91KBX", page.Boxes.ShownText, "the boxes show it");
            Check.Equal("1 more character.", page.StatusText, "counts down");
            Check.Equal(0, s.App.CountCalls("JoinRoom"), "eleven characters do not join");
            Check.Equal(UiTexts.JoinNow, s.FocusedText, "after typing, Enter means Join");
            s.Key(NavKey.Accept);
            Check.Equal(0, s.App.CountCalls("JoinRoom"), "Join with a code that is too short does not join");
            Check.Equal("1 more character.", page.ErrorText, "and says how many are missing");
            s.Type("x");
            Check.Equal("JoinRoom:XFGV-9Z91-KBXX|Ann", s.App.LastCall, "the twelfth character joins by itself");
            Check.Equal(PageId.Busy, s.PageNow, "the waiting page shows");
            Check.Equal(UiTexts.JoiningTitle, s.Page<BusyPage>().TitleText, "it says Joining");
        }

        private static void JoinPadKeys()
        {
            Stage s = OnJoinPage();
            JoinPage page = s.Page<JoinPage>();
            Check.Equal(32, page.Keys.Count, "the on-screen grid has all 32 code characters");
            string code = Scenes.ValidCode();
            for (int i = 0; i < code.Length; i++)
            {
                NavButton key = null;
                for (int k = 0; k < page.Keys.Count; k++)
                {
                    if (page.Keys[k].Text == code.Substring(i, 1)) key = page.Keys[k];
                }
                Check.NotNull(key, "there is a key for " + code[i]);
                s.Point(key);
                s.Pad(NavKey.Accept);
                if (i == 5)
                {
                    s.Pad(NavKey.Extra1);
                    Check.Equal(5, page.Model.Count, "X deletes the last character");
                    s.Pad(NavKey.Accept);
                    Check.Equal(6, page.Model.Count, "and the key types it again");
                }
            }
            Check.Equal("JoinRoom:" + RoomCode.Format(code) + "|Ann", s.App.LastCall, "the last key joins");
            // Walking the grid with the stick: the first key and its neighbours.
            Stage t = OnJoinPage();
            JoinPage grid = t.Page<JoinPage>();
            t.Point(grid.Keys[0]);
            t.Pad(NavKey.Right);
            Check.Equal("1", t.FocusedText, "right of 0 is 1");
            t.Pad(NavKey.Down);
            Check.Equal("9", t.FocusedText, "under 1 is 9 (eight keys in a row)");
            t.Pad(NavKey.Left);
            Check.Equal("8", t.FocusedText, "left of 9 is 8");
            t.Pad(NavKey.Up);
            Check.Equal("0", t.FocusedText, "above 8 is 0");
        }

        private static string WrongCode()
        {
            string good = Scenes.ValidCode();
            for (int i = 0; i < Base32.Alphabet.Length; i++)
            {
                string candidate = good.Substring(0, 11) + Base32.Alphabet[i];
                JoinTarget target;
                if (!RoomCode.TryDecode(candidate, out target)) return candidate;
            }
            throw new CheckFailedException("could not make a code with wrong check bits");
        }

        private static void JoinWrongCode()
        {
            Stage s = OnJoinPage();
            JoinPage page = s.Page<JoinPage>();
            string wrong = WrongCode();
            s.Type(wrong);
            Check.Equal(0, s.App.CountCalls("JoinRoom"), "a mistyped code is caught before anything is sent");
            Check.Equal(Texts.BadCode, page.ErrorText, "and the page says to check the code");
            Check.Equal(Texts.BadCode, page.StatusText, "right under the boxes");
            Check.Equal(PageId.Join, s.PageNow, "still on the Join page");
            s.Edit(EditKey.Backspace);
            Check.IsNull(page.ErrorText, "editing clears the message");
            s.Type(Scenes.ValidCode().Substring(11));
            Check.Equal(1, s.App.CountCalls("JoinRoom"), "the corrected code joins");
        }

        private static void JoinRefused()
        {
            Stage s = OnJoinPage();
            JoinPage page = s.Page<JoinPage>();
            s.Type(Scenes.ValidCode());
            Check.Equal(PageId.Busy, s.PageNow, "joining");
            s.Say(UiMessageKind.Error, Texts.RefusedFull);
            s.Set(Scenes.Ready());
            Check.Equal(PageId.Join, s.PageNow, "back on the Join page");
            Check.Equal(Texts.RefusedFull, page.ErrorText, "the reason is under the boxes");
            Check.Equal(Scenes.ValidCode(), page.Model.Text, "the code is still there");
            Check.Equal(1, s.Shell.Toasts.Items.Count, "and it was shown as a toast as well");

            // The other order: the app goes back to Ready first and explains afterwards.
            Stage t = OnJoinPage();
            JoinPage page2 = t.Page<JoinPage>();
            t.Type(Scenes.ValidCode());
            t.Set(Scenes.Ready());
            t.Say(UiMessageKind.Error, Texts.RefusedClosed);
            Check.Equal(Texts.RefusedClosed, page2.ErrorText, "the reason shows in that order too");
        }

        private static void JoinPaste()
        {
            Stage s = OnJoinPage();
            s.App.AutoPhases = false;
            JoinPage page = s.Page<JoinPage>();
            string code = Scenes.ValidCode();

            s.Clipboard.Text = null;
            s.Edit(EditKey.Paste);
            Check.Equal(UiTexts.PasteNothing, page.ErrorText, "an empty clipboard is said plainly");

            s.Clipboard.Text = "see you at eight, bring the good controller please";
            s.Edit(EditKey.Paste);
            Check.Equal(UiTexts.PasteNoCode, page.ErrorText, "text without a code");
            Check.Equal(0, s.App.CountCalls("JoinRoom"), "nothing was sent");

            s.Clipboard.Text = "xfgv-9z";
            s.Edit(EditKey.Paste);
            Check.Equal("XFGV9Z", page.Model.Text, "part of a code is put in the boxes");
            Check.IsNull(page.ErrorText, "without complaint");

            s.Clipboard.Text = "ok the code is " + RoomCode.Format(code).ToLowerInvariant() + " hurry up";
            s.Edit(EditKey.Paste);
            Check.Equal(code, page.Model.Text, "a code inside a message is found");
            Check.Equal("JoinRoom:" + RoomCode.Format(code) + "|Ann", s.App.LastCall, "and joined");

            s.Clipboard.Text = Scenes.Invite.Substring(0, 20) + "\n" + Scenes.Invite.Substring(20);
            s.Pad(NavKey.Extra2);
            Check.Equal("JoinRoom:" + Scenes.Invite + "|Ann", s.App.LastCall, "Y pastes; a long invite joins as it is");
            Check.Equal(UiTexts.InviteRead, page.StatusText, "the page says the invite was read");

            s.Clipboard.Text = Scenes.Invite.Substring(0, 22);
            s.Click(page.PasteButton);
            Check.Equal(Texts.BadInvite, page.ErrorText, "a damaged invite is said plainly");
            Check.Equal(2, s.App.CountCalls("JoinRoom"), "and not sent");
        }

        private static void JoinCancel()
        {
            Stage s = OnJoinPage();
            s.Type(Scenes.ValidCode());
            BusyPage busy = s.Page<BusyPage>();
            Check.True(busy.CancelButton.CanFocus, "joining can be cancelled");
            s.Pad(NavKey.Back);
            Check.Equal(1, s.App.CountCalls("CancelJoin"), "B cancels the join");
            Check.Equal(PageId.Join, s.PageNow, "back on the Join page");
            s.Edit(EditKey.Backspace);
            s.Type(Scenes.ValidCode().Substring(11));
            s.Key(NavKey.Accept);
            Check.Equal(2, s.App.CountCalls("CancelJoin"), "the Cancel button does the same");
            Check.Equal(PageId.Join, s.PageNow, "and the Join page is back again");
        }

        private static void JoinLanRooms()
        {
            Stage s = OnJoinPage();
            JoinPage page = s.Page<JoinPage>();
            Check.Equal(UiTexts.LanSearching, page.LanStatusText, "looking");
            Check.False(page.LanButtons[0].CanFocus, "no room buttons yet");
            s.App.SeeLanRoom(Scenes.LanRoom(77, "Ben", 3, true, null));
            s.App.SeeLanRoom(Scenes.LanRoom(78, "Cleo", 8, false, Texts.RefusedFull));
            s.Pump();
            Check.Equal("Ben's room", page.LanButtons[0].Text, "a room on the home network shows up");
            Check.Equal("3/8", page.LanButtons[0].ValueText, "with its player count");
            Check.True(page.LanButtons[0].CanFocus, "it can be chosen");
            Check.False(page.LanButtons[1].CanFocus, "a full room cannot be chosen");
            Check.Equal(Texts.RefusedFull, page.LanButtons[1].SubText, "and says why");
            s.App.SeeLanRoom(Scenes.LanRoom(77, "Ben", 4, true, null));
            s.Pump();
            Check.Equal("4/8", page.LanButtons[0].ValueText, "the same room again updates its row");
            Check.False(page.LanButtons[2].CanFocus, "it is not listed twice");
            s.Click(page.LanButtons[0]);
            Check.Equal("JoinLanRoom:77|Ann", s.App.LastCall, "choosing it joins without a code");

            Stage t = OnJoinPage();
            JoinPage empty = t.Page<JoinPage>();
            t.Advance(Proto.LanSearchMs + 299);
            Check.Equal(UiTexts.LanSearching, empty.LanStatusText, "still looking");
            t.Advance(1);
            Check.Equal(UiTexts.LanNone, empty.LanStatusText, "nothing found is said plainly");
        }

        // ---- lobby --------------------------------------------------------------------------------------

        private static void LobbyStartGate()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 3;
            b.Stages[2] = GameStage.Booted;
            b.Why = "Cleo's game is not at Online Race yet.";
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            Check.False(page.StartButton.CanFocus, "Start cannot be chosen while something is missing");
            Check.Equal(b.Why, page.WhyText, "the reason is right beside it");
            s.Key(NavKey.Accept);
            Check.Equal(0, s.App.CountCalls("StartMatch"), "nothing starts");
            b.Stages[2] = GameStage.AskedForAddress;
            b.Why = null;
            s.Set(Scenes.InRoom(b.Build()));
            Check.True(page.StartButton.CanFocus, "Start can be chosen when everyone is ready");
            Check.Equal(UiTexts.ReadyToStart, page.WhyText, "and the page says so");
            s.Click(page.StartButton);
            Check.Equal("StartMatch", s.App.LastCall, "Start asks the app to start the match");

            // Cleo stays away: after a while the room lets the host start all the same, and goes on naming Cleo.
            b.Stages[2] = GameStage.Booted;
            b.Why = Texts.WaitingForOnlineRace("Cleo");
            AppStatus without = Scenes.InRoom(b.Build());
            without.WhyNotStart = null;
            s.Set(without);
            Check.True(page.StartButton.CanFocus, "Start can be chosen without Cleo");
            Check.Contains(page.WhyText, b.Why, "the page still says who is missing");
            Check.Contains(page.WhyText, "You can start without them", "and that the host need not wait");
            Check.Contains(s.AllText(), UiTexts.RoomOf("Ann", 3, 8), "the page says whose room it is and how full");
        }

        private static void LobbyCopy()
        {
            RoomBuilder b = new RoomBuilder();
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            Check.Equal("XFGV-9Z91-KBXX", page.CodeShown, "the code is shown in three groups");
            s.Click(page.CopyCodeButton);
            Check.Equal("XFGV-9Z91-KBXX", s.Clipboard.Text, "Copy code puts the code on the clipboard");
            Check.Equal(UiTexts.CodeCopied, s.Shell.Toasts.Items[0].Text, "and says so");
            s.Click(page.CopyInviteButton);
            Check.Equal(Scenes.Invite, s.Clipboard.Text, "Copy invite puts the long invite on the clipboard");
            s.Clipboard.Text = "";
            s.Pad(NavKey.Extra1);
            Check.Equal("XFGV-9Z91-KBXX", s.Clipboard.Text, "X copies the code");
            s.Pad(NavKey.Extra2);
            Check.Equal(Scenes.Invite, s.Clipboard.Text, "Y copies the invite");
            s.Edit(EditKey.Copy);
            Check.Equal("XFGV-9Z91-KBXX", s.Clipboard.Text, "Ctrl+C copies the code");
            s.Clipboard.Broken = true;
            s.Click(page.CopyCodeButton);
            Check.Equal(UiTexts.CopyFailed, s.Shell.Toasts.Items[s.Shell.Toasts.Items.Count - 1].Text, "a busy clipboard is said plainly");

            // A room without an internet code (home network only): no code, invite only.
            RoomBuilder lan = new RoomBuilder();
            lan.Code = "";
            Stage t = new Stage(Scenes.InRoom(lan.Build()));
            LobbyPage page2 = t.Page<LobbyPage>();
            Check.False(page2.CopyCodeButton.CanFocus, "no code: no Copy code");
            Check.True(page2.CopyInviteButton.CanFocus, "the invite is still offered");
            Check.Contains(t.AllText(), UiTexts.NoRoomCodeHost, "and the page says why");
        }

        private static void LobbyGuest()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.MySlot = 2;
            b.Why = Texts.StillConnecting("Ben", "Dev");
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            Check.False(page.StartButton.CanFocus, "a guest has no Start");
            Check.False(page.DelayButton.CanFocus, "no host settings");
            Check.False(page.AutoToggle.CanFocus, "no host settings");
            Check.False(page.CopyInviteButton.CanFocus, "a guest has no invite to copy");
            Check.True(page.CopyCodeButton.CanFocus, "but can copy the code");
            Check.Equal(UiTexts.HostWaitingOn(b.Why), page.WhyText, "a guest sees what the host is waiting for");
            Check.Equal(UiTexts.LeaveRoom, page.LeaveButton.Text, "a guest leaves");
            Check.True(page.RestartButton.CanFocus, "and can restart their own game");
            s.Click(page.RestartButton);
            Check.Equal("RestartGame", s.App.LastCall, "Restart game asks the app");
            b.Why = null;
            s.Set(Scenes.InRoom(b.Build()));
            Check.Equal(UiTexts.GuestWaiting, page.WhyText, "all ready: waiting for the host");
            s.Pad(NavKey.Extra2);
            Check.IsNull(s.Clipboard.Text, "Y copies nothing for a guest");
            string text = s.AllText();
            Check.Contains(text, UiTexts.TagHost, "the host is marked");
            Check.Contains(text, UiTexts.TagYou, "the player's own card is marked");
        }

        private static void LobbyHostSettings()
        {
            RoomBuilder b = new RoomBuilder();
            b.Settings.DuplicateSend = true;
            b.Settings.AutoStart = false;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            Check.Equal(UiTexts.DelayName(3), page.DelayButton.ValueText, "Button delay shows the room's setting");
            Check.False(page.AutoToggle.IsOn, "Auto start shows the room's setting");
            s.Click(page.AutoToggle);
            Check.NotNull(s.App.LastRoomSettings, "flipping a switch asks the app");
            Check.True(s.App.LastRoomSettings.AutoStart, "auto start on");
            Check.True(s.App.LastRoomSettings.DuplicateSend, "the other settings are kept");
            Check.False(b.Settings.AutoStart, "the snapshot itself is not edited");
            s.Click(page.DelayButton);
            Check.Equal(4, s.App.LastRoomSettings.InputDelayFrames, "one step longer");
            Check.True(s.App.LastRoomSettings.DuplicateSend, "the other settings are kept");
            b.Settings.InputDelayFrames = 4;
            s.Set(Scenes.InRoom(b.Build()));
            Check.Equal(UiTexts.DelayName(4), page.DelayButton.ValueText, "and shown");
            s.Click(page.DelayButton);
            Check.Equal(2, s.App.LastRoomSettings.InputDelayFrames, "after the longest comes the shortest");
            // The room's answer is what the switches show afterwards.
            b.Settings.AutoStart = true;
            b.Settings.DuplicateSend = true;
            s.Set(Scenes.InRoom(b.Build()));
            Check.True(page.AutoToggle.IsOn, "the switches follow the room");
        }

        private static void LobbyLeave()
        {
            RoomBuilder b = new RoomBuilder();
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Pad(NavKey.Back);
            ConfirmOverlay ask = s.Overlay<ConfirmOverlay>();
            Check.Equal(UiTexts.Stay, s.FocusedText, "the safe answer has the highlight");
            Check.Contains(s.AllText(), UiTexts.ConfirmCloseTitle, "a host is asked about closing the room");
            s.Pad(NavKey.Accept);
            Check.IsNull(s.Shell.CurrentOverlay, "Stay closes the question");
            Check.Equal(0, s.App.CountCalls("LeaveRoom"), "and nothing happens");
            s.Pad(NavKey.Back);
            s.Pad(NavKey.Back);
            Check.IsNull(s.Shell.CurrentOverlay, "B also answers no");
            Check.Equal(0, s.App.CountCalls("LeaveRoom"), "and nothing happens");
            s.Click(s.Page<LobbyPage>().LeaveButton);
            ask = s.Overlay<ConfirmOverlay>();
            s.Pad(NavKey.Right);
            Check.Equal(UiTexts.ConfirmCloseYes, s.FocusedText, "right moves to the other answer");
            s.Pad(NavKey.Accept);
            Check.Equal("LeaveRoom", s.App.LastCall, "yes leaves");
            Check.Equal(PageId.MainMenu, s.PageNow, "and the menu is back");

            b.MySlot = 1;
            Stage g = new Stage(Scenes.InRoom(b.Build()));
            g.Key(NavKey.Back);
            Check.Contains(g.AllText(), UiTexts.ConfirmLeaveTitle, "a guest is asked about leaving");
        }

        private static void LobbyLongNames()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 8;
            b.Long = true;
            b.MySlot = 4;
            for (int i = 0; i < 8; i++) b.Speeds[i] = 100 - i * 4;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            for (int i = 0; i < 8; i++)
            {
                Check.Equal(20, RoomBuilder.LongNames[i].Length, "test name " + i + " has 20 characters");
                Check.Equal(RoomBuilder.LongNames[i], page.Cards[i].NameText, "card " + (i + 1) + " shows the whole name");
            }
            List<string> problems = LayoutAudit.Run(s.Shell);
            Check.Equal(0, problems.Count, "no text is cut off or overlapping: " + string.Join(" || ", problems.ToArray()));
        }

        private static void LobbyWarning()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.Rtt = delegate(int x, int y) { return x == 0 && y == 2 ? 140 : 12; };
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            LobbyPage page = s.Page<LobbyPage>();
            Check.Contains(page.LimitText, "Ann and Cleo are 140 ms apart", "the slow pair is named with its figure");
            Check.Contains(page.LimitText, "longer button delay", "and the page says what helps");
            Check.Contains(page.LinkHeadline, "140 ms", "the headline has the figure");
            Check.True(page.Summary.LimitExceeded, "flagged as beyond the limit");
            b.Rtt = null;
            s.Set(Scenes.InRoom(b.Build()));
            Check.False(page.Summary.LimitExceeded, "no warning when every link is quick");
            Check.Contains(page.LimitText, "within the", "says the room is within the limit");
        }

        /// <summary>A Dolphin that can be used, with something to say about its controller.</summary>
        internal static DolphinInfo DolphinWithoutController()
        {
            DolphinInfo info = new DolphinInfo();
            info.Ok = true;
            info.ExePath = "C:\\Games\\Dolphin-x64\\Dolphin.exe";
            info.Version = "2612";
            info.HasXlinkAdapter = true;
            info.Problem = "No controller is set up in Dolphin, so the game will use the keyboard. Open Dolphin, choose Controllers and set up Port 1.";
            return info;
        }

        private static AppStatus WithGame(RoomBuilder b, GameProcessState game)
        {
            AppStatus status = Scenes.InRoom(b.Build());
            status.Game = game;
            return status;
        }

        private static void LobbyNoController()
        {
            const string advice = "Then press Restart game.";
            RoomBuilder b = new RoomBuilder();
            b.Stages[0] = GameStage.NotRunning;
            Stage s = new Stage(WithGame(b, GameProcessState.NotRunning));
            DolphinInfo none = DolphinWithoutController();
            s.App.DolphinAnswer = none;
            Check.False(s.AllText().Contains(none.Problem), "nothing to say before the game opens");
            s.Ui.HoldBackground = true;
            s.Set(WithGame(b, GameProcessState.Starting));
            Check.Equal(0, s.App.CountCalls("CheckDolphin"), "looking takes place in the background, not in the window's turn");
            s.Ui.HoldBackground = false;
            s.Ui.ReleaseBackground();
            s.Pump();
            Check.Equal(1, s.App.CountCalls("CheckDolphin:(usual places)"), "the Dolphin in use was asked about");
            Check.Equal(1, s.Shell.Toasts.Items.Count, "one toast");
            Check.Equal(UiMessageKind.Warning, s.Shell.Toasts.Items[0].Kind, "a warning");
            Check.Contains(s.Shell.Toasts.Items[0].Text, none.Problem, "in the engine's words");
            Check.Contains(s.Shell.Toasts.Items[0].Text, advice, "with the next step");
            Check.Equal(0, LayoutAudit.Run(s.Shell).Count, "it fits: " + string.Join(" || ", LayoutAudit.Run(s.Shell).ToArray()));

            // The game window covers this one when it opens, so the toast alone would be missed.
            s.Set(WithGame(b, GameProcessState.Running));
            s.Advance(20000);
            Check.Equal(0, s.Shell.Toasts.Items.Count, "the toast has run out");
            Check.Contains(s.AllText(), none.Problem, "the lobby still says it");
            Check.Contains(s.AllText(), advice, "with the next step");
            Check.Equal(1, s.App.CountCalls("CheckDolphin"), "asked once per start of the game");

            // Set up in Dolphin, then Restart game: the settings are copied at every start.
            s.App.DolphinAnswer = null;
            s.Set(WithGame(b, GameProcessState.Stopping));
            s.Set(WithGame(b, GameProcessState.Starting));
            Check.Equal(2, s.App.CountCalls("CheckDolphin"), "a new start, a new look");
            Check.False(s.AllText().Contains(advice), "nothing to say any more");
            Check.Equal(UiTexts.PadBelongsToGame, s.Shell.Toasts.Items[0].Text, "with a controller: who owns it now");
            Check.Equal(UiMessageKind.Info, s.Shell.Toasts.Items[0].Kind, "is only information");
        }

        // ---- match page -----------------------------------------------------------------------------------

        private static void InGameRows()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 3;
            b.Phase = RoomPhase.Linking;
            b.Stages[0] = GameStage.Linked;
            b.Stages[1] = GameStage.Searching;
            b.Stages[2] = GameStage.Searching;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            InGamePage page = s.Page<InGamePage>();
            Check.Equal(UiTexts.LinkingTitle, page.TitleText, "linking");
            Check.Contains(page.RowText(1), "Ben", "Ben's row");
            Check.Contains(page.RowText(1), UiTexts.StageSearching, "Ben is looking for the others");
            Check.Contains(page.RowText(0), UiTexts.StageLinked, "Ann is linked");
            Check.IsNull(page.RowText(3), "no row for an empty seat");
            b.Phase = RoomPhase.Racing;
            for (int i = 0; i < 3; i++)
            {
                b.Stages[i] = GameStage.Racing;
                b.Speeds[i] = 100 - 12 * i;
            }
            s.Set(Scenes.InRoom(b.Build()));
            Check.Equal(UiTexts.RacingTitle, page.TitleText, "racing");
            Check.Contains(page.RowText(2), UiTexts.StageRacing, "Cleo is racing");
            Check.Contains(page.RowText(2), "76%", "with her game speed");
            Check.True(page.BackToLobbyButton.CanFocus, "the host can bring everyone back");
            s.Click(page.BackToLobbyButton);
            Check.Equal(UiTexts.KeepRacing, s.FocusedText, "ending the race asks first, with the safe answer highlighted");
            s.Pad(NavKey.Accept);
            Check.Equal(0, s.App.CountCalls("ReturnToLobby"), "Keep racing changes nothing");
            s.Click(page.BackToLobbyButton);
            s.Pad(NavKey.Right);
            s.Pad(NavKey.Accept);
            Check.Equal("ReturnToLobby", s.App.LastCall, "End the race asks the app to bring everyone back");
            s.Click(page.RestartGameButton);
            Check.Contains(s.AllText(), UiTexts.ConfirmRestartTitle, "restarting the game during a race asks first");
            s.Pad(NavKey.Back);
            Check.Equal(0, s.App.CountCalls("RestartGame"), "no is no");
            AppStatus crashed = Scenes.InRoom(b.Build());
            crashed.Game = GameProcessState.ExitedUnexpectedly;
            crashed.Stage = GameStage.NotRunning;
            s.Set(crashed);
            Check.Contains(s.AllText(), UiTexts.GuideExited, "a game that closed by itself is said plainly");
            s.Click(page.RestartGameButton);
            Check.Equal("RestartGame", s.App.LastCall, "with the game gone there is nothing to ask: Restart restarts");
            b.Phase = RoomPhase.Lobby;
            s.Set(Scenes.InRoom(b.Build()));
            Check.Equal(PageId.Lobby, s.PageNow, "the lobby shows again when the room says so");

            b.Phase = RoomPhase.Racing;
            b.MySlot = 1;
            Stage g = new Stage(Scenes.InRoom(b.Build()));
            InGamePage guest = g.Page<InGamePage>();
            Check.False(guest.BackToLobbyButton.CanFocus, "a guest cannot send everyone back");
            Check.Contains(g.AllText(), UiTexts.NoteGuest, "and is told the host can");
        }

        private static void InGameHistory()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.Phase = RoomPhase.Racing;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            InGamePage page = s.Page<InGamePage>();
            Check.Contains(s.AllText(), UiTexts.NothingYet, "nothing to report at first");
            s.Pad(NavKey.Back);
            Check.IsNull(s.Shell.CurrentOverlay, "B does nothing during a match");
            Check.Equal(PageId.InGame, s.PageNow, "still on the match page");
            Check.Equal(0, s.App.Calls.Count, "nothing was asked of the app");
            s.Say(UiMessageKind.Warning, "Dev dropped: their game stopped answering.");
            Check.Contains(s.AllText(), "Dev dropped: their game stopped answering.", "who dropped and why is listed");
            Check.Equal(1, s.Shell.History.Count, "one entry");
            for (int i = 0; i < 30; i++)
            {
                s.Advance(50);
                s.Say(UiMessageKind.Info, "Event number " + i + ".");
            }
            Check.True(s.Shell.History.Count <= 20, "the list does not grow without end");
            Check.Equal(4, page.HistoryLinesShown, "the four newest are shown");
            Check.Contains(s.AllText(), "Event number 29.", "the newest is among them");
            List<string> problems = LayoutAudit.Run(s.Shell);
            Check.Equal(0, problems.Count, "the list fits: " + string.Join(" || ", problems.ToArray()));
            s.Click(page.LeaveButton);
            Check.NotNull(s.Shell.CurrentOverlay, "leaving a match asks first");
            s.Pad(NavKey.Right);
            s.Pad(NavKey.Accept);
            Check.Equal("LeaveRoom", s.App.LastCall, "yes leaves");
            // A new room starts with an empty list.
            s.Set(Scenes.InRoom(b.Build()));
            Check.Equal(0, s.Shell.History.Count, "a new room starts with nothing to report");
            // Messages outside a room are toasts only.
            Stage m = new Stage();
            m.Say(UiMessageKind.Info, "Connection test finished.");
            Check.Equal(0, m.Shell.History.Count, "menu messages are not match history");
        }

        // ---- setup ----------------------------------------------------------------------------------------

        private static void FreshSettings(FakeAppController app)
        {
            app.SetSettingsQuietly(new AppSettings());
        }

        private static void SetupFlow()
        {
            Stage s = new Stage(Scenes.NeedsSetup(), FreshSettings);
            SetupPage page = s.Page<SetupPage>();
            Check.Equal("CheckDolphin:(usual places)", s.App.Calls[0], "Dolphin is looked for in the usual places");
            Check.Equal(UiTexts.SetupDolphinFound("2612"), page.DolphinStatusText, "found, with its version");
            Check.Equal(UiTexts.SetupDiscNone, page.DiscStatusText, "asks for the disc image");
            Check.False(page.StartButton.CanFocus, "Start is not offered yet");
            Check.Equal(UiTexts.SetupNeedBoth, page.BuildText, "and says what is missing");
            Check.Equal(UiTexts.SetupDiscChoose, s.FocusedText, "the next thing to do has the highlight");

            s.Files.Answer = null;
            s.Key(NavKey.Accept);
            Check.Equal(1, s.Files.Asked.Count, "the file dialog was opened");
            Check.Equal(0, s.App.CountCalls("CheckDisc"), "closing the dialog changes nothing");

            s.Ui.HoldBackground = true;
            s.Files.Answer = "D:\\Discs\\Double Dash.rvz";
            s.Key(NavKey.Accept);
            Check.Equal(UiTexts.SetupDiscChecking, page.DiscStatusText, "checking the file is said while it runs");
            Check.False(page.ChooseDiscButton.CanFocus, "no second file while one is being checked");
            s.Ui.HoldBackground = false;
            s.Ui.ReleaseBackground();
            s.Pump();
            Check.Equal("CheckDisc:D:\\Discs\\Double Dash.rvz", s.App.LastCall, "the app checked the file");
            Check.Equal(UiTexts.SetupDiscGood, page.DiscStatusText, "the right game");
            Check.Equal(UiTexts.SetupStart, s.FocusedText, "Start has the highlight now");
            Check.Equal(UiTexts.SetupStartHint, page.BuildText, "and the page says what Start does");

            s.Key(NavKey.Accept);
            Check.Equal("BeginSetup:C:\\Games\\Dolphin-x64\\Dolphin.exe|D:\\Discs\\Double Dash.rvz", s.App.LastCall, "Start hands both paths to the app");
            Check.Equal(2, page.ProgressPercent, "progress shows");
            Check.False(page.StartButton.CanFocus, "no second Start while it runs");
            Check.False(page.ChooseDiscButton.CanFocus, "no other file while it runs");
            s.Set(Scenes.SettingUp(SetupStep.Extracting, 55, "Unpacking the game (this is the slow part)..."));
            Check.Equal(55, page.ProgressPercent, "progress follows the app");
            Check.Equal("Unpacking the game (this is the slow part)...", page.BuildText, "with the app's words");
            Check.Contains(s.AllText(), "55%", "and the figure");
            s.Set(Scenes.SettingUp(SetupStep.Extracting, 250, "x"));
            Check.Equal(100, page.ProgressPercent, "a silly figure is kept inside 0..100");

            s.Pad(NavKey.Back);
            Check.Equal(UiTexts.KeepGoing, s.FocusedText, "B asks before stopping, with the safe answer highlighted");
            s.Pad(NavKey.Accept);
            Check.Equal(0, s.App.CountCalls("CancelSetup"), "Keep going keeps going");
            s.Click(page.CancelButton);
            s.Pad(NavKey.Right);
            s.Pad(NavKey.Accept);
            Check.Equal("CancelSetup", s.App.LastCall, "Stop setup asks the app to stop");
            Check.Equal(UiTexts.SetupCancelled, page.BuildText, "and the page says nothing was left half done");
            Check.True(page.StartButton.CanFocus, "Start is offered again");

            s.Key(NavKey.Accept);
            s.Set(Scenes.Ready());
            Check.Equal(PageId.MainMenu, s.PageNow, "when setup is done the main menu opens");
        }

        private static void SetupProblems()
        {
            DolphinInfo missing = new DolphinInfo();
            missing.Problem = "Dolphin was not found. Choose Dolphin.exe.";
            Stage s = new Stage(Scenes.NeedsSetup(), delegate(FakeAppController app)
            {
                app.SetSettingsQuietly(new AppSettings());
                app.DolphinAnswer = missing;
            });
            SetupPage page = s.Page<SetupPage>();
            Check.Equal(missing.Problem, page.DolphinStatusText, "the app's own words about Dolphin are shown");
            Check.Equal(UiTexts.SetupDolphinChoose, s.FocusedText, "choosing Dolphin is the next thing to do");
            s.App.DolphinAnswer = null;
            s.Files.Answer = "E:\\Emu\\Dolphin.exe";
            s.Key(NavKey.Accept);
            Check.Equal("CheckDolphin:E:\\Emu\\Dolphin.exe", s.App.LastCall, "the chosen file is checked");
            Check.Equal(UiTexts.SetupDolphinFound("2612"), page.DolphinStatusText, "found");
            Check.Equal(UiTexts.SetupDiscChoose, s.FocusedText, "on to the disc");

            DiscInfo wrong = new DiscInfo();
            wrong.Path = "D:\\Discs\\pal.iso";
            wrong.Problem = "This is the European version. The app needs the USA version, revision 0.";
            s.App.DiscAnswer = wrong;
            s.Files.Answer = wrong.Path;
            s.Key(NavKey.Accept);
            Check.Equal(wrong.Problem, page.DiscStatusText, "the wrong disc is explained in the app's words");
            Check.False(page.StartButton.CanFocus, "and Start stays off");
            DiscInfo silent = new DiscInfo();
            s.App.DiscAnswer = silent;
            s.Key(NavKey.Accept);
            Check.Equal(UiTexts.SetupDiscBad, page.DiscStatusText, "a refusal without words still gets a plain sentence");

            s.App.DiscAnswer = null;
            s.Key(NavKey.Accept);
            Check.True(page.StartButton.CanFocus, "a good disc turns Start on");
            s.Set(Scenes.SetupFailed("There is not enough free space on this drive. About 1.5 GB is needed."));
            Check.Equal("There is not enough free space on this drive. About 1.5 GB is needed.", page.BuildText, "a failed setup says why");
            Check.Equal(UiTexts.SetupRetry, page.StartButton.Text, "and offers to try again");
            List<string> problems = LayoutAudit.Run(s.Shell);
            Check.Equal(0, problems.Count, "the failure text fits: " + string.Join(" || ", problems.ToArray()));
        }

        private static void SetupDrop()
        {
            Stage s = new Stage(Scenes.NeedsSetup(), FreshSettings);
            SetupPage page = s.Page<SetupPage>();
            s.Shell.DropFile("D:\\Downloads\\mkdd.iso");
            s.Pump();
            Check.Equal("CheckDisc:D:\\Downloads\\mkdd.iso", s.App.LastCall, "a dropped file is checked as the disc image");
            Check.Equal(UiTexts.SetupDiscGood, page.DiscStatusText, "and accepted");
            s.Shell.DropFile("E:\\Emu\\Dolphin.exe");
            s.Pump();
            Check.Equal("CheckDolphin:E:\\Emu\\Dolphin.exe", s.App.LastCall, "a dropped .exe is taken as Dolphin");
            Stage menu = new Stage();
            menu.Shell.DropFile("D:\\Downloads\\mkdd.iso");
            menu.Pump();
            Check.Equal(0, menu.App.CountCalls("CheckDisc"), "dropping a file on the menu checks nothing");
            Check.Equal(UiTexts.DropNotHere, menu.Shell.Toasts.Items[0].Text, "and says where to drop it");

            // Settings known from before: both are checked without asking.
            Stage known = new Stage(Scenes.NeedsSetup());
            SetupPage again = known.Page<SetupPage>();
            Check.Equal(1, known.App.CountCalls("CheckDolphin:C:\\Games"), "the saved Dolphin is checked");
            Check.Equal(1, known.App.CountCalls("CheckDisc:D:\\Discs"), "the saved disc image is checked");
            Check.True(again.StartButton.CanFocus, "and Start is ready");
        }

        private static void SetupNoController()
        {
            DolphinInfo none = DolphinWithoutController();
            Stage s = new Stage(Scenes.NeedsSetup(), delegate(FakeAppController app) { app.DolphinAnswer = none; });
            SetupPage page = s.Page<SetupPage>();
            Check.Equal(UiTexts.SetupDolphinFound("2612"), page.DolphinStatusText, "this Dolphin can be used");
            Check.Contains(s.AllText(), none.Problem, "but the player is told about the controller");
            Check.True(page.StartButton.CanFocus, "setup does not wait for it");
            Check.Equal(0, LayoutAudit.Run(s.Shell).Count, "it fits: " + string.Join(" || ", LayoutAudit.Run(s.Shell).ToArray()));
            // The player sets one up in Dolphin while this page is open.
            s.Advance(3000);
            Check.Contains(s.AllText(), none.Problem, "still none");
            s.App.DolphinAnswer = null;
            s.Advance(3000);
            Check.False(s.AllText().Contains(none.Problem), "noticed without a click");
            Check.Equal(UiTexts.SetupStart, s.FocusedText, "and the highlight stays where it was");
            int asked = s.App.CountCalls("CheckDolphin");
            for (int i = 0; i < 5; i++) s.Advance(3000);
            Check.Equal(asked, s.App.CountCalls("CheckDolphin"), "nothing is looked at again once all is well");

            // Settings page: a Dolphin without a controller is saved, with the same remark.
            Stage t = new Stage();
            t.Shell.Go(PageId.Settings);
            t.Pump();
            t.App.DolphinAnswer = none;
            t.Files.Answer = none.ExePath;
            t.Click(t.Page<SettingsPage>().DolphinButton);
            Check.Equal(1, t.App.CountCalls("SaveSettings"), "saved");
            Check.Equal(2, t.Shell.Toasts.Items.Count, "two toasts");
            Check.Equal(none.Problem, t.Shell.Toasts.Items[1].Text, "the second one is about the controller");
        }

        // ---- connection test --------------------------------------------------------------------------------

        private static void ConnectionTestFlow()
        {
            Stage s = new Stage();
            s.Click(s.Page<MainMenuPage>().TestButton);
            ConnectionTestPage page = s.Page<ConnectionTestPage>();
            Check.Equal(UiTexts.TestIdle, page.HeadlineText, "not tested yet");
            Check.Equal(UiTexts.TestRun, s.FocusedText, "Run has the highlight");
            Check.Equal(0, s.App.CountCalls("BeginConnectionTest"), "opening the page tests nothing by itself");
            s.Pad(NavKey.Accept);
            Check.Equal("BeginConnectionTest", s.App.LastCall, "Run asks the app");
            Check.Equal(UiTexts.TestRunning, page.HeadlineText, "running");
            Check.False(page.RunButton.CanFocus, "no second run while one is going");
            Check.Equal(UiTexts.Back, s.FocusedText, "the highlight moved to Back");
            AppStatus done = Scenes.Ready();
            done.Connection = Scenes.Report(HostAbility.Yes, NatKind.Easy, true, null);
            s.Set(done);
            Check.Equal("Good. Friends can connect to you directly.", page.HeadlineText, "the good result");
            Check.Equal(UiTexts.TestRunAgain, page.RunButton.Text, "the test can be run again");
            done = Scenes.Ready();
            done.Connection = Scenes.Report(HostAbility.Unlikely, NatKind.Difficult, false, null);
            s.Set(done);
            Check.True(page.HeadlineText.StartsWith("Difficult router.", StringComparison.Ordinal), "the difficult result");
            Check.True(page.LineCount >= 3, "with an explanation");
            s.Pad(NavKey.Back);
            Check.Equal(PageId.MainMenu, s.PageNow, "B goes back");
            s.Click(s.Page<MainMenuPage>().OnlineButton);
            Check.Contains(s.AllText(), "Difficult router.", "Online Race repeats the result next to Create a Room");
        }

        // ---- settings ---------------------------------------------------------------------------------------

        private static void SettingsFlow()
        {
            Stage s = new Stage();
            s.Click(s.Page<MainMenuPage>().SettingsButton);
            SettingsPage page = s.Page<SettingsPage>();
            Check.Equal("Ann", page.NameButton.ValueText, "name");
            Check.Contains(page.DolphinButton.ValueText, "Dolphin.exe", "Dolphin path");
            Check.Contains(page.DiscButton.ValueText, ".rvz", "disc image path");
            Check.True(page.GameFullscreenToggle.IsOn, "full screen game is on by default");
            Check.True(page.DupToggle.IsOn, "send twice is on by default");

            s.Click(page.GameFullscreenToggle);
            Check.False(s.App.GetSettings().Fullscreen, "full screen game saved as off");
            Check.False(page.GameFullscreenToggle.IsOn, "and shown as off");
            s.Click(page.DupToggle);
            Check.False(s.App.GetSettings().DuplicateSend, "send twice saved as off");
            Check.Equal(2, s.App.CountCalls("SaveSettings"), "each change is saved straight away");

            Check.False(page.WindowFullscreenToggle.IsOn, "the window is not full screen");
            s.Click(page.WindowFullscreenToggle);
            Check.True(s.Fullscreen, "the switch makes the window full screen");
            Check.True(page.WindowFullscreenToggle.IsOn, "and shows it");
            s.Fullscreen = false;
            s.Advance(16);
            Check.False(page.WindowFullscreenToggle.IsOn, "F11 behind the page's back is followed");
            Check.Equal(2, s.App.CountCalls("SaveSettings"), "the window's own full screen is not an app setting");

            s.Click(page.LogsButton);
            Check.Equal("OpenLogsFolder", s.App.LastCall, "the logs folder opens through the app");

            s.Click(page.NameButton);
            TextEntryOverlay keyboard = s.Overlay<TextEntryOverlay>();
            s.Edit(EditKey.Backspace);
            s.Edit(EditKey.Backspace);
            s.Edit(EditKey.Backspace);
            s.Clipboard.Text = " Bartholomew\tJenkins\r\n";
            s.Edit(EditKey.Paste);
            s.Key(NavKey.Accept);
            Check.Equal("BartholomewJenkins", s.App.GetSettings().PlayerName, "a pasted name is cleaned and saved");
            Check.Equal(s.App.GetSettings().PlayerName, page.NameButton.ValueText, "and shown");
            Check.NotNull(keyboard, "the keyboard was used");

            s.Click(page.NameButton);
            s.Edit(EditKey.Backspace);
            for (int i = 0; i < 30; i++) s.Edit(EditKey.Backspace);
            s.Click(s.Overlay<TextEntryOverlay>().DoneButton);
            Check.Equal(Texts.CleanName(""), s.App.GetSettings().PlayerName, "an empty name becomes the default name");
            s.Pad(NavKey.Back);
            Check.Equal(PageId.MainMenu, s.PageNow, "B goes back to the menu");
            Check.Contains(s.AllText(), UiTexts.PlayingAs(Texts.CleanName("")), "the menu shows the name in use");
        }

        private static void SettingsPaths()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Settings);
            s.Pump();
            SettingsPage page = s.Page<SettingsPage>();

            DolphinInfo bad = new DolphinInfo();
            bad.Problem = "That is not Dolphin.";
            s.App.DolphinAnswer = bad;
            s.Files.Answer = "C:\\Windows\\notepad.exe";
            s.Click(page.DolphinButton);
            Check.Equal(0, s.App.CountCalls("SaveSettings"), "a wrong file is not saved");
            Check.Equal("That is not Dolphin.", s.Shell.Toasts.Items[0].Text, "and the reason is shown");
            s.App.DolphinAnswer = null;
            s.Files.Answer = "E:\\Emu\\Dolphin.exe";
            s.Click(page.DolphinButton);
            Check.Equal("E:\\Emu\\Dolphin.exe", s.App.GetSettings().DolphinPath, "a good Dolphin is saved");
            Check.Contains(page.DolphinButton.ValueText, "E:\\Emu", "and shown");

            s.Files.Answer = "F:\\Other\\Double Dash.iso";
            s.Click(page.DiscButton);
            ConfirmOverlay ask = s.Overlay<ConfirmOverlay>();
            Check.Contains(s.AllText(), UiTexts.ConfirmDiscTitle, "changing the disc asks first, because it rebuilds the game copy");
            Check.Equal(0, s.App.CountCalls("BeginSetup"), "nothing is rebuilt before the answer");
            s.Pad(NavKey.Right);
            s.Pad(NavKey.Accept);
            Check.Equal(1, s.App.CountCalls("BeginSetup:E:\\Emu\\Dolphin.exe|F:\\Other\\Double Dash.iso"), "yes starts the setup with the new file");
            Check.Equal(PageId.Setup, s.PageNow, "and the setup page shows its progress");
            Check.NotNull(ask, "the question was shown");

            Stage t = new Stage();
            t.Shell.Go(PageId.Settings);
            t.Pump();
            DiscInfo wrong = new DiscInfo();
            wrong.Problem = "This file is not a GameCube disc image.";
            t.App.DiscAnswer = wrong;
            t.Files.Answer = "F:\\Other\\holiday.mp4";
            t.Click(t.Page<SettingsPage>().DiscButton);
            Check.IsNull(t.Shell.CurrentOverlay, "a wrong file asks nothing");
            Check.Equal(wrong.Problem, t.Shell.Toasts.Items[0].Text, "it says what is wrong");
            Check.Equal(0, t.App.CountCalls("BeginSetup"), "and rebuilds nothing");
        }

        // ---- the shell --------------------------------------------------------------------------------------

        private static void ShellToasts()
        {
            RoomBuilder b = new RoomBuilder();
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Say(UiMessageKind.Info, "Cleo joined.");
            Check.Contains(s.AllText(), "Cleo joined.", "a join shows as a toast");
            s.Advance(3999);
            Check.Equal(1, s.Shell.Toasts.Items.Count, "it stays for four seconds");
            s.Advance(1);
            Check.Equal(0, s.Shell.Toasts.Items.Count, "then it goes");
            Check.False(s.AllText().Contains("Cleo joined."), "and is off the screen");
            for (int i = 0; i < 7; i++) s.Say(UiMessageKind.Warning, "Player " + i + " left: the connection was lost for too long.");
            Check.Equal(ToastQueue.MaxVisible, s.Shell.Toasts.Items.Count, "at most four toasts at once");
            List<string> problems = LayoutAudit.Run(s.Shell);
            Check.Equal(0, problems.Count, "four long toasts fit: " + string.Join(" || ", problems.ToArray()));
            s.Say(UiMessageKind.Info, "");
            s.Say(UiMessageKind.Info, null);
            Check.Equal(ToastQueue.MaxVisible, s.Shell.Toasts.Items.Count, "empty messages show nothing");
        }

        private static void ShellCoalesce()
        {
            Stage s = new Stage();
            RoomBuilder b = new RoomBuilder();
            for (int i = 0; i < 50; i++)
            {
                b.Players = 1 + i % 8;
                s.App.Set(Scenes.InRoom(b.Build()));
            }
            Check.Equal(1, s.Ui.Pending, "fifty status events before the window gets a turn make one refresh");
            s.Pump();
            Check.Equal(PageId.Lobby, s.PageNow, "and it shows the newest state");
            Check.Equal(2, s.Page<LobbyPage>().Summary.Players, "the newest player count");
            s.App.Set(Scenes.Ready());
            Check.Equal(1, s.Ui.Pending, "the next event is queued again");
            s.Pump();
            Check.Equal(PageId.MainMenu, s.PageNow, "and applied");
        }

        private static void ShellOverlayDropped()
        {
            RoomBuilder b = new RoomBuilder();
            b.MySlot = 1;
            Stage s = new Stage(Scenes.InRoom(b.Build()));
            s.Key(NavKey.Back);
            Check.NotNull(s.Shell.CurrentOverlay, "the leave question is open");
            // The host closes the room while the question is still on screen.
            s.Say(UiMessageKind.Warning, Texts.RefusedClosed);
            s.Set(Scenes.Ready());
            Check.IsNull(s.Shell.CurrentOverlay, "the question goes away with the room");
            Check.Equal(PageId.MainMenu, s.PageNow, "the menu shows");
            s.Key(NavKey.Accept);
            Check.Equal(0, s.App.CountCalls("LeaveRoom"), "and the old answer cannot be given any more");
            Check.Equal(PageId.Online, s.PageNow, "Enter chose the menu's own button");
            // Walking somewhere is refused while the app is not Ready.
            Stage setup = new Stage(Scenes.NeedsSetup());
            setup.Shell.Go(PageId.Settings);
            setup.Pump();
            Check.Equal(PageId.Setup, setup.PageNow, "no other page can be opened during setup");
        }

        private static void ShellDetach()
        {
            Stage s = new Stage();
            s.Shell.Detach();
            RoomBuilder b = new RoomBuilder();
            s.App.Set(Scenes.InRoom(b.Build()));
            s.App.Say(UiMessageKind.Info, "late");
            s.Pump();
            Check.Equal(PageId.MainMenu, s.PageNow, "a closed window ignores the app");
            Check.Equal(0, s.Shell.Toasts.Items.Count, "and shows no toasts");
            s.Shell.Detach();
        }

        private static void ShellHints()
        {
            Stage s = new Stage();
            s.Shell.Go(PageId.Join);
            s.Pump();
            s.Key(NavKey.Down);
            string keyboard = s.AllText();
            Check.Contains(keyboard, UiTexts.KeyCtrlV, "keyboard hints name keys");
            Check.Contains(keyboard, UiTexts.KeyEsc, "keyboard hints name Esc");
            s.Pad(NavKey.Down);
            Check.Equal(InputKind.Pad, s.Shell.LastInput, "the last device used is remembered");
            string pad = s.AllText();
            Check.False(pad.Contains(UiTexts.KeyCtrlV), "controller hints do not name keyboard keys");
            Check.Contains(pad, UiTexts.HintPaste, "but still say what the button does");
            Check.Contains(pad, UiTexts.Version(Proto.AppVersion), "the version is in the corner");
            s.Type("\b\r\n\u001bxf");
            Check.Equal("XF", s.Page<JoinPage>().Model.Text, "control characters are never typed");
        }
    }
}
