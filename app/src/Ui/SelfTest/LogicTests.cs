using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;

namespace Ddo.Ui.SelfTest
{
    /// <summary>Tests of the parts with no pictures in them: steps, repeat timing, code entry, paste cleaning, summaries.</summary>
    internal static class LogicTests
    {
        public static void AddTo(TestRunner runner)
        {
            runner.Add("focus.grid_neighbours", FocusNeighbours);
            runner.Add("focus.nothing_that_way", FocusNothingThatWay);
            runner.Add("focus.in_line_beats_nearer_diagonal", FocusInLineWins);
            runner.Add("focus.falls_back_to_nearest_off_line", FocusOffLine);
            runner.Add("focus.ignores_empty_boxes", FocusIgnoresEmpty);
            runner.Add("pad.first_reading_is_ignored", PadFirstReadingIgnored);
            runner.Add("pad.repeat_after_450_then_every_120", PadRepeatTiming);
            runner.Add("pad.threshold_is_half", PadThreshold);
            runner.Add("pad.nothing_while_window_not_focused", PadNotFocused);
            runner.Add("pad.reset_swallows_held_buttons", PadReset);
            runner.Add("pad.buttons_fire_on_press_only", PadButtons);
            runner.Add("pad.change_of_direction_steps_at_once", PadDirectionChange);
            runner.Add("pad.unplugged_does_nothing", PadUnplugged);
            runner.Add("code.typing_is_forgiving", CodeTyping);
            runner.Add("code.editing_in_the_middle", CodeEditing);
            runner.Add("code.completes_once_at_twelve", CodeCompletes);
            runner.Add("code.overwrite_when_full", CodeOverwrite);
            runner.Add("code.set_text_cleans_and_cuts", CodeSetText);
            runner.Add("paste.code_shapes", PasteCodes);
            runner.Add("paste.code_inside_a_sentence", PasteSentence);
            runner.Add("paste.invites", PasteInvites);
            runner.Add("paste.nothing_and_rubbish", PasteRubbish);
            runner.Add("router.pages_follow_the_app", RouterPages);
            runner.Add("toasts.expire_and_cap", ToastRules);
            runner.Add("path.shorten", PathShorten);
            runner.Add("lobby.tones_and_worst_pair", LobbyWorstPair);
            runner.Add("lobby.connecting_pairs", LobbyConnecting);
            runner.Add("lobby.honest_limit_words", LobbyHonestWords);
            runner.Add("lobby.guide_words", LobbyGuide);
            runner.Add("lobby.guide_waits_for_every_game", GuideLinking);
            runner.Add("lobby.guide_everyone_presses_a_to_enter", GuideRacing);
            runner.Add("lobby.guide_never_starts_the_game_from_the_lobby", GuideInLobby);
            runner.Add("connection.plain_words", ConnectionWords);
            runner.Add("texts.complete_and_honest", TextsHonest);
            runner.Add("xinput.reading_never_throws", XInputSmoke);
        }

        // ---- focus movement ------------------------------------------------------------------------

        private static List<Rect> ThreeByThree()
        {
            List<Rect> rects = new List<Rect>();
            for (int row = 0; row < 3; row++)
            {
                for (int col = 0; col < 3; col++) rects.Add(new Rect(col * 120, row * 70, 100, 50));
            }
            return rects;
        }

        private static void FocusNeighbours()
        {
            List<Rect> all = ThreeByThree();
            Rect centre = all[4];
            List<Rect> others = new List<Rect>(all);
            others.RemoveAt(4);
            // others: 0 1 2 / 3 . 4 / 5 6 7
            Check.Equal(1, FocusGrid.Pick(centre, NavKey.Up, others), "up from the centre");
            Check.Equal(6, FocusGrid.Pick(centre, NavKey.Down, others), "down from the centre");
            Check.Equal(3, FocusGrid.Pick(centre, NavKey.Left, others), "left from the centre");
            Check.Equal(4, FocusGrid.Pick(centre, NavKey.Right, others), "right from the centre");
        }

        private static void FocusNothingThatWay()
        {
            List<Rect> all = ThreeByThree();
            Rect corner = all[0];
            List<Rect> others = new List<Rect>(all);
            others.RemoveAt(0);
            Check.Equal(-1, FocusGrid.Pick(corner, NavKey.Up, others), "nothing above the top-left box");
            Check.Equal(-1, FocusGrid.Pick(corner, NavKey.Left, others), "nothing left of the top-left box");
            Check.Equal(-1, FocusGrid.Pick(corner, NavKey.Accept, others), "Accept is not a direction");
            Check.Equal(-1, FocusGrid.Pick(Rect.Empty, NavKey.Down, others), "no starting box");
            Check.Equal(-1, FocusGrid.Pick(corner, NavKey.Down, null), "no candidates");
        }

        private static void FocusInLineWins()
        {
            Rect from = new Rect(0, 0, 100, 40);
            List<Rect> others = new List<Rect>();
            others.Add(new Rect(130, 50, 100, 40));    // diagonal, close
            others.Add(new Rect(0, 400, 100, 40));     // straight below, far
            Check.Equal(1, FocusGrid.Pick(from, NavKey.Down, others), "the box straight below wins although the diagonal one is nearer");
            // A wide button under a row of small keys: every key goes down to it.
            Rect wide = new Rect(0, 100, 600, 50);
            List<Rect> one = new List<Rect>();
            one.Add(wide);
            Check.Equal(0, FocusGrid.Pick(new Rect(500, 0, 60, 50), NavKey.Down, one), "down from a small key to the wide button under it");
        }

        private static void FocusOffLine()
        {
            Rect from = new Rect(0, 0, 100, 40);
            List<Rect> others = new List<Rect>();
            others.Add(new Rect(600, 300, 100, 40));
            others.Add(new Rect(150, 80, 100, 40));
            Check.Equal(1, FocusGrid.Pick(from, NavKey.Down, others), "nothing straight below: the nearest box below is taken");
            Check.Equal(1, FocusGrid.Pick(from, NavKey.Right, others), "nothing straight right: the nearest box to the right is taken");
        }

        private static void FocusIgnoresEmpty()
        {
            Rect from = new Rect(0, 0, 100, 40);
            List<Rect> others = new List<Rect>();
            others.Add(Rect.Empty);
            others.Add(new Rect(0, 60, 0, 0));
            others.Add(new Rect(0, 200, 100, 40));
            Check.Equal(2, FocusGrid.Pick(from, NavKey.Down, others), "hidden boxes (no size) are skipped");
        }

        // ---- controller repeat timing ------------------------------------------------------------------

        private static PadSample Sample(double x, double y, bool a, bool b)
        {
            PadSample sample = new PadSample();
            sample.Connected = true;
            sample.StickX = x;
            sample.StickY = y;
            sample.A = a;
            sample.B = b;
            return sample;
        }

        private static string Steps(PadRepeater repeater, PadSample sample, bool focused)
        {
            List<NavKey> steps = new List<NavKey>();
            repeater.Update(sample, focused, steps);
            string[] words = new string[steps.Count];
            for (int i = 0; i < steps.Count; i++) words[i] = steps[i].ToString();
            return string.Join(",", words);
        }

        private static void PadFirstReadingIgnored()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            // The player is still holding A from the page before: nothing may happen.
            Check.Equal("", Steps(repeater, Sample(0, 0, true, false), true), "first reading with A held");
            clock.Advance(16);
            Check.Equal("", Steps(repeater, Sample(0, 0, true, false), true), "A still held");
            clock.Advance(16);
            Check.Equal("", Steps(repeater, Sample(0, 0, false, false), true), "A let go");
            clock.Advance(16);
            Check.Equal("Accept", Steps(repeater, Sample(0, 0, true, false), true), "A pressed again");
        }

        private static void PadRepeatTiming()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            Check.Equal(450, PadRepeater.FirstRepeatMs, "first repeat after 0.45 s");
            Check.Equal(120, PadRepeater.NextRepeatMs, "then every 0.12 s");
            Check.Equal("", Steps(repeater, Sample(0, 0, false, false), true), "resting stick primes");
            PadSample down = Sample(0, -1, false, false);
            Check.Equal("Down", Steps(repeater, down, true), "pushing the stick steps at once");
            clock.Advance(449);
            Check.Equal("", Steps(repeater, down, true), "449 ms: not yet");
            clock.Advance(1);
            Check.Equal("Down", Steps(repeater, down, true), "450 ms: first repeat");
            clock.Advance(119);
            Check.Equal("", Steps(repeater, down, true), "119 ms later: not yet");
            clock.Advance(1);
            Check.Equal("Down", Steps(repeater, down, true), "120 ms later: second repeat");
            clock.Advance(120);
            Check.Equal("Down", Steps(repeater, down, true), "and again after 120 ms");
            // Sixty readings a second for two seconds: 1 + 1 + floor((2000-450)/120) steps.
            FakeClock clock2 = new FakeClock();
            PadRepeater repeater2 = new PadRepeater(clock2);
            List<NavKey> all = new List<NavKey>();
            repeater2.Update(Sample(0, 0, false, false), true, all);
            for (int ms = 0; ms <= 2000; ms += 10)
            {
                repeater2.Update(down, true, all);
                clock2.Advance(10);
            }
            Check.Equal(1 + 1 + (2000 - 450) / 120, all.Count, "steps in two seconds of holding the stick");
            Check.Equal("", Steps(repeater, Sample(0, 0, false, false), true), "letting go stops");
            clock.Advance(1000);
            Check.Equal("", Steps(repeater, Sample(0, 0, false, false), true), "and stays stopped");
        }

        private static void PadThreshold()
        {
            Check.Equal(0.5, PadRepeater.Threshold, "threshold");
            Check.Equal(NavKey.None, PadRepeater.DirectionOf(Sample(0.49, -0.49, false, false)), "under half is nothing");
            Check.Equal(NavKey.Right, PadRepeater.DirectionOf(Sample(0.5, 0, false, false)), "half right counts");
            Check.Equal(NavKey.Left, PadRepeater.DirectionOf(Sample(-0.8, 0.3, false, false)), "left");
            Check.Equal(NavKey.Up, PadRepeater.DirectionOf(Sample(0.2, 0.9, false, false)), "stick up is up");
            Check.Equal(NavKey.Down, PadRepeater.DirectionOf(Sample(0.6, -0.7, false, false)), "the stronger axis wins");
            PadSample dpad = Sample(1, 0, false, false);
            dpad.Left = true;
            Check.Equal(NavKey.Left, PadRepeater.DirectionOf(dpad), "the d-pad beats the stick");
        }

        private static void PadNotFocused()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            Steps(repeater, Sample(0, 0, false, false), true);
            // The game window has the focus now; the player drives a kart with this very controller.
            for (int i = 0; i < 200; i++)
            {
                clock.Advance(16);
                Check.Equal("", Steps(repeater, Sample(0, -1, i % 7 == 0, i % 5 == 0), false), "no steps while the window is not focused");
            }
            // Back in our window, still holding down + A from the race: must not act.
            clock.Advance(16);
            Check.Equal("", Steps(repeater, Sample(0, -1, true, false), true), "first reading after focus returns is ignored");
            clock.Advance(16);
            Check.Equal("", Steps(repeater, Sample(0, -1, true, false), true), "held buttons from the race do not fire");
            clock.Advance(450);
            Check.Equal("Down", Steps(repeater, Sample(0, -1, true, false), true), "a direction held on purpose starts repeating after 0.45 s");
        }

        private static void PadReset()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            Steps(repeater, Sample(0, 0, false, false), true);
            Check.Equal("Accept", Steps(repeater, Sample(0, 0, true, false), true), "A chooses");
            // That press opened a new page while A is still down.
            repeater.Reset();
            clock.Advance(16);
            Check.Equal("", Steps(repeater, Sample(0, 0, true, false), true), "the same press does not choose again on the new page");
            clock.Advance(16);
            Check.Equal("", Steps(repeater, Sample(0, 0, false, false), true), "release");
            clock.Advance(16);
            Check.Equal("Accept", Steps(repeater, Sample(0, 0, true, false), true), "a fresh press chooses");
        }

        private static void PadButtons()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            Steps(repeater, Sample(0, 0, false, false), true);
            Check.Equal("Back", Steps(repeater, Sample(0, 0, false, true), true), "B goes back");
            clock.Advance(2000);
            Check.Equal("", Steps(repeater, Sample(0, 0, false, true), true), "holding B does not repeat");
            PadSample xy = Sample(0, 0, false, false);
            xy.X = true;
            xy.Y = true;
            Check.Equal("Extra1,Extra2", Steps(repeater, xy, true), "X and Y are the two extra buttons");
            PadSample all = Sample(0, 1, true, false);
            Check.Equal("Up,Accept", Steps(repeater, all, true), "a direction and A in one reading");
        }

        private static void PadDirectionChange()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            Steps(repeater, Sample(0, 0, false, false), true);
            Check.Equal("Down", Steps(repeater, Sample(0, -1, false, false), true), "down");
            clock.Advance(100);
            Check.Equal("Right", Steps(repeater, Sample(1, 0, false, false), true), "rolling to the right steps right at once");
            clock.Advance(449);
            Check.Equal("", Steps(repeater, Sample(1, 0, false, false), true), "the 0.45 s wait started again");
            clock.Advance(1);
            Check.Equal("Right", Steps(repeater, Sample(1, 0, false, false), true), "repeat");
        }

        private static void PadUnplugged()
        {
            FakeClock clock = new FakeClock();
            PadRepeater repeater = new PadRepeater(clock);
            PadSample none = new PadSample();
            none.A = true;
            none.StickY = 1;
            Check.Equal("", Steps(repeater, none, true), "no controller");
            Check.Equal("", Steps(repeater, none, true), "still none");
            // Plugged in with A already down: primes, does not fire.
            Check.Equal("", Steps(repeater, Sample(0, 0, true, false), true), "just plugged in");
        }

        // ---- code entry ---------------------------------------------------------------------------------

        private static void CodeTyping()
        {
            CodeEntryModel model = new CodeEntryModel();
            Check.True(model.Type('x'), "lower case goes in");
            Check.True(model.Type('o'), "the letter O is read as zero");
            Check.True(model.Type('I'), "the letter I is read as one");
            Check.True(model.Type('l'), "the letter L is read as one");
            Check.True(model.Type('u'), "the letter U is read as V");
            Check.False(model.Type('-'), "a dash is not a code character");
            Check.False(model.Type(' '), "a space is not a code character");
            Check.False(model.Type('!'), "punctuation is not a code character");
            Check.Equal("X011V", model.Text, "what was typed");
            Check.Equal(5, model.Cursor, "cursor after the last character");
            Check.Equal(4, model.Type("9z-9 1?"), "typing a run skips what is not a code character");
            Check.Equal("X011V9Z91", model.Text, "after the run");
            Check.Equal("X011-V9Z9-1", model.Formatted, "shown in groups of four");
            Check.False(model.IsComplete, "nine is not complete");
        }

        private static void CodeEditing()
        {
            CodeEntryModel model = new CodeEntryModel();
            int changes = 0;
            model.Changed += delegate { changes++; };
            model.Type("ABCDEF");
            Check.True(changes > 0, "Changed is raised");
            model.SetCursor(3);
            Check.True(model.Backspace(), "backspace in the middle");
            Check.Equal("ABDEF", model.Text, "C removed");
            Check.Equal(2, model.Cursor, "cursor moved back");
            Check.True(model.Delete(), "delete at the cursor");
            Check.Equal("ABEF", model.Text, "D removed");
            model.Type('7');
            Check.Equal("AB7EF", model.Text, "typing inserts at the cursor");
            Check.Equal(3, model.Cursor, "cursor after the inserted character");
            model.Home();
            Check.False(model.Backspace(), "backspace at the start does nothing");
            model.MoveLeft();
            Check.Equal(0, model.Cursor, "cannot move left of the start");
            model.End();
            Check.Equal(5, model.Cursor, "End");
            Check.False(model.Delete(), "delete at the end does nothing");
            model.MoveRight();
            Check.Equal(5, model.Cursor, "cannot move past the end");
            model.SetCursor(99);
            Check.Equal(5, model.Cursor, "clicking an empty box puts the cursor at the first empty one");
            model.Clear();
            Check.Equal("", model.Text, "cleared");
            Check.Equal(0, model.Cursor, "cursor home after clear");
        }

        private static void CodeCompletes()
        {
            CodeEntryModel model = new CodeEntryModel();
            List<string> done = new List<string>();
            model.Completed += delegate(string code) { done.Add(code); };
            model.Type("XFGV-9Z91-KBX");
            Check.Equal(0, done.Count, "eleven characters: not complete");
            model.Type('x');
            Check.Equal(1, done.Count, "the twelfth character completes the code");
            Check.Equal("XFGV9Z91KBXX", done[0], "the completed code");
            Check.True(model.IsComplete, "complete");
            Check.False(model.Type('A'), "a thirteenth character does not go in");
            Check.Equal(1, done.Count, "and does not complete again");
            model.Backspace();
            model.Type('X');
            Check.Equal(2, done.Count, "fixing the last character completes again");
        }

        private static void CodeOverwrite()
        {
            CodeEntryModel model = new CodeEntryModel();
            List<string> done = new List<string>();
            model.Type("AAAAAAAAAAAA");
            model.Completed += delegate(string code) { done.Add(code); };
            model.SetCursor(2);
            Check.True(model.Type('b'), "typing over a box when the code is full");
            Check.Equal("AABAAAAAAAAA", model.Text, "the box was replaced, nothing shifted");
            Check.Equal(3, model.Cursor, "cursor moved on");
            Check.Equal(1, done.Count, "the corrected code is tried again");
        }

        private static void CodeSetText()
        {
            CodeEntryModel model = new CodeEntryModel();
            List<string> done = new List<string>();
            model.Completed += delegate(string code) { done.Add(code); };
            model.SetText(" xfgv-9z91 ");
            Check.Equal("XFGV9Z91", model.Text, "cleaned");
            Check.Equal(8, model.Cursor, "cursor at the end");
            Check.Equal(0, done.Count, "partial paste does not complete");
            model.SetText("xfgv-9z91-kbxx-and-more");
            Check.Equal(12, model.Count, "never more than twelve");
            Check.Equal(1, done.Count, "a full paste completes");
            model.SetText(null);
            Check.Equal("", model.Text, "null clears");
        }

        // ---- paste cleaning --------------------------------------------------------------------------------

        private static void PasteCodes()
        {
            string code = Scenes.ValidCode();
            PasteResult a = PasteCleaner.Clean(RoomCode.Format(code));
            Check.Equal(PasteKind.Code, a.Kind, "code with dashes");
            Check.Equal(code, a.Text, "dashes removed");
            PasteResult b = PasteCleaner.Clean("  " + RoomCode.Format(code).ToLowerInvariant().Replace("-", " ") + "\r\n");
            Check.Equal(PasteKind.Code, b.Kind, "lower case, spaces, line end");
            Check.Equal(code, b.Text, "cleaned to the same code");
            PasteResult c = PasteCleaner.Clean("xfgv-9z");
            Check.Equal(PasteKind.PartialCode, c.Kind, "part of a code");
            Check.Equal("XFGV9Z", c.Text, "the part");
            // Twelve characters with wrong check bits are still handed over: the page then says "check the code".
            PasteResult d = PasteCleaner.Clean("AAAA-AAAA-AAAB");
            Check.Equal(PasteKind.Code, d.Kind, "twelve characters are a code, right or wrong");
        }

        private static void PasteSentence()
        {
            string code = Scenes.ValidCode();
            string dashed = RoomCode.Format(code);
            PasteResult a = PasteCleaner.Clean("hey the room code is " + dashed.ToLowerInvariant() + " see you there!!");
            Check.Equal(PasteKind.Code, a.Kind, "a code inside a chat message");
            Check.Equal(code, a.Text, "found it");
            PasteResult b = PasteCleaner.Clean("Code: " + dashed.Replace("-", " ") + " (8 pm)");
            Check.Equal(PasteKind.Code, b.Kind, "groups separated by spaces inside a sentence");
            Check.Equal(code, b.Text, "found it");
            PasteResult c = PasteCleaner.Clean("room=" + code + ";");
            Check.Equal(PasteKind.Code, c.Kind, "stuck to other characters");
            Check.Equal(code, c.Text, "found it");
        }

        private static void PasteInvites()
        {
            JoinTarget target;
            Check.True(Invite.TryDecode(Scenes.Invite, out target), "the worked example invite is valid");
            PasteResult a = PasteCleaner.Clean(Scenes.Invite);
            Check.Equal(PasteKind.Invite, a.Kind, "a plain invite");
            Check.Equal(Scenes.Invite, a.Text, "unchanged");
            string half = Scenes.Invite.Substring(0, 18) + "\r\n" + Scenes.Invite.Substring(18);
            PasteResult b = PasteCleaner.Clean("Join my room: " + half + "   bring snacks");
            Check.Equal(PasteKind.Invite, b.Kind, "an invite broken over two lines inside a message");
            Check.Equal(Scenes.Invite, b.Text, "put back together");
            PasteResult c = PasteCleaner.Clean("ddo1:" + Scenes.Invite.Substring(5).ToLowerInvariant());
            Check.Equal(PasteKind.Invite, c.Kind, "lower case invite");
            PasteResult d = PasteCleaner.Clean(Scenes.Invite.Substring(0, Scenes.Invite.Length - 6));
            Check.Equal(PasteKind.BadInvite, d.Kind, "a cut-off invite is called damaged, not treated as a code");
        }

        private static void PasteRubbish()
        {
            Check.Equal(PasteKind.Nothing, PasteCleaner.Clean(null).Kind, "null");
            Check.Equal(PasteKind.Nothing, PasteCleaner.Clean("").Kind, "empty");
            Check.Equal(PasteKind.Nothing, PasteCleaner.Clean("  \r\n\t ").Kind, "white space");
            Check.Equal(PasteKind.Nothing, PasteCleaner.Clean("!!! ??? ---").Kind, "no code characters at all");
            Check.Equal(PasteKind.NoCodeFound, PasteCleaner.Clean("This is a long sentence that has nothing to do with any room at all.").Kind, "a sentence without a code");
            string huge = new string('Z', 200000);
            Check.Equal(PasteKind.NoCodeFound, PasteCleaner.Clean(huge).Kind, "a huge paste is handled");
        }

        // ---- which page shows -------------------------------------------------------------------------------

        private static void RouterPages()
        {
            Check.Equal(PageId.MainMenu, Router.Resolve(null, PageId.Join), "no status");
            Check.Equal(PageId.Setup, Router.Resolve(Scenes.NeedsSetup(), PageId.Settings), "needs setup");
            Check.Equal(PageId.Setup, Router.Resolve(Scenes.SettingUp(SetupStep.CheckingDolphin, 3, "x"), PageId.MainMenu), "setting up");
            Check.Equal(PageId.Join, Router.Resolve(Scenes.Ready(), PageId.Join), "ready keeps the page the player chose");
            Check.Equal(PageId.MainMenu, Router.Resolve(Scenes.Ready(), PageId.Lobby), "ready never shows a room page");
            Check.Equal(PageId.Busy, Router.Resolve(Scenes.Creating(), PageId.Online), "creating");
            Check.Equal(PageId.Busy, Router.Resolve(Scenes.Joining(), PageId.Join), "joining");
            RoomBuilder b = new RoomBuilder();
            Check.Equal(PageId.Lobby, Router.Resolve(Scenes.InRoom(b.Build()), PageId.Join), "in a room: lobby");
            b.Phase = RoomPhase.Linking;
            Check.Equal(PageId.InGame, Router.Resolve(Scenes.InRoom(b.Build()), PageId.Join), "linking: the match page");
            b.Phase = RoomPhase.Racing;
            Check.Equal(PageId.InGame, Router.Resolve(Scenes.InRoom(b.Build()), PageId.Join), "racing: the match page");
            Check.Equal(PageId.MainMenu, Router.BackOf(PageId.Online), "back from Online Race");
            Check.Equal(PageId.Online, Router.BackOf(PageId.Join), "back from Join");
            Check.Equal(PageId.MainMenu, Router.BackOf(PageId.Settings), "back from Settings");
            Check.Equal(PageId.MainMenu, Router.BackOf(PageId.ConnectionTest), "back from Connection Test");
            Check.Equal(PageId.Lobby, Router.BackOf(PageId.Lobby), "the lobby has no parent page");
            Check.False(Router.IsLocal(PageId.Lobby), "the lobby is not a page the player walks to");
        }

        private static void ToastRules()
        {
            ToastQueue queue = new ToastQueue();
            queue.Add(UiMessageKind.Info, "Ben joined.", 0);
            queue.Add(UiMessageKind.Error, "Lost the host.", 0);
            queue.Add(UiMessageKind.Info, "", 0);
            queue.Add(UiMessageKind.Info, null, 0);
            Check.Equal(2, queue.Items.Count, "empty sentences are not shown");
            Check.False(queue.Tick(3999), "nothing runs out before 4 s");
            Check.True(queue.Tick(4000), "an info toast runs out after 4 s");
            Check.Equal(1, queue.Items.Count, "the error stays");
            Check.Equal("Lost the host.", queue.Items[0].Text, "the error is the one left");
            Check.True(queue.Tick(10000), "an error runs out after 10 s");
            Check.Equal(0, queue.Items.Count, "all gone");
            for (int i = 0; i < 9; i++) queue.Add(UiMessageKind.Info, "Player " + i + " joined.", 100);
            Check.Equal(ToastQueue.MaxVisible, queue.Items.Count, "never more than four at once");
            Check.Equal("Player 8 joined.", queue.Items[queue.Items.Count - 1].Text, "the newest is kept");
            queue.Add(UiMessageKind.Info, "Player 6 joined.", 2000);
            Check.Equal(ToastQueue.MaxVisible, queue.Items.Count, "the same sentence again does not stack");
            Check.Equal("Player 6 joined.", queue.Items[queue.Items.Count - 1].Text, "it moves to the end");
            Check.Equal(6000L, queue.Items[queue.Items.Count - 1].ExpiresAtMs, "and stays longer");
            Check.Equal(7000, ToastQueue.DurationOf(UiMessageKind.Warning), "warnings stay 7 s");
        }

        private static void PathShorten()
        {
            Check.Equal("", PathText.Shorten(null, 40), "null");
            Check.Equal("C:\\a\\b.exe", PathText.Shorten("C:\\a\\b.exe", 40), "short paths are left alone");
            string longPath = "C:\\Users\\someone\\A Very Long Folder Name\\Another Long Folder\\Dolphin-x64\\Dolphin.exe";
            string shortened = PathText.Shorten(longPath, 40);
            Check.True(shortened.Length <= 40, "fits the limit: " + shortened);
            Check.True(shortened.StartsWith("C:\\...", StringComparison.Ordinal), "keeps the drive: " + shortened);
            Check.True(shortened.EndsWith("\\Dolphin-x64\\Dolphin.exe", StringComparison.Ordinal), "keeps the end, cut at a folder: " + shortened);
            string noSlash = PathText.Shorten(new string('a', 200), 30);
            Check.True(noSlash.Length <= 31, "a name without folders is cut too: " + noSlash.Length);
        }

        // ---- lobby summary -------------------------------------------------------------------------------

        private static void LobbyWorstPair()
        {
            for (int d = Proto.MinInputDelay; d <= Proto.MaxInputDelay; d++)
            {
                Check.Equal(Tone.Good, LobbyView.ToneOfRtt(Proto.RttGreenMs(d), d), "green up to the green limit");
                Check.Equal(Tone.Fair, LobbyView.ToneOfRtt(Proto.RttGreenMs(d) + 1, d), "amber above it");
                Check.Equal(Tone.Fair, LobbyView.ToneOfRtt(Proto.RttAmberMs(d), d), "amber up to the amber limit");
                Check.Equal(Tone.Poor, LobbyView.ToneOfRtt(Proto.RttAmberMs(d) + 1, d), "red above it");
                Check.Equal(Tone.Dim, LobbyView.ToneOfRtt(-1, d), "not measured");
            }

            RoomBuilder b = new RoomBuilder();
            b.Players = 4;
            b.MySlot = 1;
            b.Rtt = delegate(int x, int y) { return x == 1 && y == 3 ? 95 : 9; };
            b.Path = delegate(int x, int y) { return x == 1 && y == 3 ? LinkPath.ViaHost : LinkPath.Direct; };
            b.Speeds[2] = 71;
            b.Speeds[0] = 100;
            LobbySummary s = LobbyView.Build(b.Build(), 1, GameProcessState.Running);
            Check.Equal(4, s.Players, "players");
            Check.Equal("Ann", s.HostName, "host name");
            Check.Equal(95, s.WorstRttMs, "worst pair figure");
            Check.Equal(1, s.WorstSlotA, "worst pair, first slot");
            Check.Equal(3, s.WorstSlotB, "worst pair, second slot");
            Check.Equal(Tone.Poor, s.LinkTone, "the room's tone is the worst pair's");
            Check.True(s.LimitExceeded, "beyond what the game tolerates");
            Check.Contains(s.LimitText, "Ben and Dev", "the worst pair is called out by name");
            Check.Contains(s.LimitText, "95 ms", "with its figure");
            Check.Contains(s.LinkHeadline, "through the host", "and its path");
            Check.Equal(Tone.Good, s.Cards[0].LinkTone, "Ann's own links are all quick");
            Check.Equal(Tone.Poor, s.Cards[1].LinkTone, "Ben has the slow link");
            Check.Equal(Tone.Poor, s.Cards[3].LinkTone, "Dev has the slow link");
            Check.Contains(s.Cards[3].LinkText, "via host", "Dev's card says the link goes through the host");
            Check.True(s.Cards[1].IsMe && !s.Cards[0].IsMe, "which card is mine");
            Check.True(s.Cards[0].IsHost && !s.Cards[1].IsHost, "which card is the host's");
            Check.False(s.Cards[4].Present, "slot five is an open seat");
            Check.Equal(Tone.Poor, s.Cards[2].SpeedTone, "a game at 71% is red");
            Check.Equal(Tone.Good, s.Cards[0].SpeedTone, "a game at 100% is green");
            Check.Equal("", s.Cards[1].SpeedText, "no figure yet: nothing shown");

            RoomBuilder amber = new RoomBuilder();
            amber.Players = 3;
            amber.Rtt = delegate(int x, int y) { return x == 0 && y == 2 ? Proto.RttGreenMs(Proto.DefaultInputDelay) + 5 : 9; };
            LobbySummary t = LobbyView.Build(amber.Build(), 0, GameProcessState.Running);
            Check.Equal(Tone.Fair, t.LinkTone, "amber room");
            Check.False(t.LimitExceeded, "amber is a caution, not a warning");
            Check.Contains(t.LimitText, "Ann and Cleo", "names in the caution");

            RoomBuilder alone = new RoomBuilder();
            alone.Players = 1;
            LobbySummary u = LobbyView.Build(alone.Build(), 0, GameProcessState.Starting);
            Check.Equal(UiTexts.LinksAlone, u.LinkHeadline, "alone in the room");
            Check.Equal(UiTexts.LinkAlone, u.Cards[0].LinkText, "the card says it is waiting for others");
            Check.Equal(8, LobbyView.Build(null, 0, GameProcessState.NotRunning).Cards.Length, "no room: eight empty cards");
        }

        private static void LobbyConnecting()
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = 3;
            b.Path = delegate(int x, int y) { return x == 1 && y == 2 ? LinkPath.None : LinkPath.Direct; };
            LobbySummary s = LobbyView.Build(b.Build(), 0, GameProcessState.Running);
            Check.Equal(1, s.UnverifiedPairs, "one pair not connected");
            Check.Equal(Texts.StillConnecting("Ben", "Cleo"), s.LinkHeadline, "named in the same words the start button uses");
            Check.Equal(Tone.Fair, s.Cards[1].LinkTone, "Ben is still connecting");
            Check.Equal(UiTexts.LinkConnectingTo(1), s.Cards[2].LinkText, "Cleo's card");
            Check.Equal(Tone.Good, s.Cards[0].LinkTone, "Ann is connected to both");

            b.Path = delegate(int x, int y) { return LinkPath.None; };
            LobbySummary none = LobbyView.Build(b.Build(), 0, GameProcessState.Running);
            Check.Equal(3, none.UnverifiedPairs, "nobody connected yet");
            Check.Equal(UiTexts.LinksConnectingMany(3), none.LinkHeadline, "several pairs");
            Check.Equal("", none.LimitText, "no verdict about speed before anything is measured");
            Check.False(none.LimitExceeded, "and no warning");
        }

        private static void LobbyHonestWords()
        {
            string poor = UiTexts.LimitPoor("Ann", "Ben", 95, 3);
            Check.Contains(poor, "longer button delay", "says what helps");
            Check.False(UiTexts.LimitPoor("Ann", "Ben", 195, Proto.MaxInputDelay).Contains("longer button delay"), "but not when it is the longest already");
            Check.Contains(poor, "slow motion", "says what will happen");
            string good = UiTexts.LimitGood(3);
            Check.Contains(good, "70 ms", "says what the limit is");
            Check.False(good.ToLowerInvariant().Contains("will work"), "no promise");
            Check.False(good.ToLowerInvariant().Contains("guarantee"), "no guarantee");
        }

        private static void LobbyGuide()
        {
            AppStatus status = Scenes.Ready();
            status.Game = GameProcessState.ExitedUnexpectedly;
            Check.Equal(UiTexts.GuideExited, LobbyView.Guide(status), "game closed");
            status.Game = GameProcessState.Starting;
            Check.Equal(UiTexts.GuideStarting, LobbyView.Guide(status), "starting");
            status.Game = GameProcessState.Running;
            status.Stage = GameStage.Booted;
            Check.Equal(UiTexts.GuideBooted, LobbyView.Guide(status), "in the menus: told to choose ONLINE RACE");
            status.Stage = GameStage.AskedForAddress;
            Check.Equal(UiTexts.GuideWaiting, LobbyView.Guide(status), "ready");
            status.Stage = GameStage.Racing;
            Check.Equal(UiTexts.GuideAheadGuest, LobbyView.Guide(status), "no picture of the room yet: treated as the lobby");
            status.Game = GameProcessState.NotRunning;
            status.Stage = GameStage.NotRunning;
            Check.Equal(UiTexts.GuideNotRunning, LobbyView.Guide(status), "not running");
            Check.Equal("", LobbyView.Guide(null), "no status");
        }

        /// <summary>What the player in this seat is told; one stage per player, in the order of the seats.</summary>
        private static string GuideWith(RoomPhase phase, int mySlot, params GameStage[] stages)
        {
            RoomBuilder b = new RoomBuilder();
            b.Players = stages.Length;
            b.MySlot = mySlot;
            b.Phase = phase;
            for (int i = 0; i < stages.Length; i++) b.Stages[i] = stages[i];
            return LobbyView.Guide(Scenes.InRoom(b.Build()));
        }

        /// <summary>The same with every game at one stage.</summary>
        private static string GuideFor(RoomPhase phase, int players, int mySlot, GameStage everyone)
        {
            GameStage[] stages = new GameStage[players];
            for (int i = 0; i < players; i++) stages[i] = everyone;
            return GuideWith(phase, mySlot, stages);
        }

        private static void CheckGuestWaits(string guest, string at)
        {
            Check.Contains(guest, "Don't press A or START", "a guest keeps off both buttons that begin the session" + at);
            Check.Contains(guest, "the host does that", "and knows who begins" + at);
            Check.Contains(guest, "\"Awaiting entries\", press A once", "and is told about the one press that is theirs" + at);
        }

        /// <summary>
        /// In the game, START (or A) on the "N games are connected" screen begins with whoever is there at
        /// that moment and leaves the rest out, and a game counts as linked as soon as it has heard ONE
        /// other. So the host is told to wait for the full number until every game in the room is linked.
        /// </summary>
        private static void GuideLinking()
        {
            const GameStage asked = GameStage.AskedForAddress;
            const GameStage looking = GameStage.Searching;
            const GameStage linked = GameStage.Linked;
            GameStage[][] notYet = new GameStage[][]
            {
                new GameStage[] { asked, asked, asked, asked },
                new GameStage[] { looking, looking, looking, looking },
                new GameStage[] { linked, linked, looking, asked },
                new GameStage[] { looking, linked, linked, linked },
                new GameStage[] { linked, linked, linked, looking }
            };
            for (int i = 0; i < notYet.Length; i++)
            {
                string at = " (case " + i + ")";
                string host = GuideWith(RoomPhase.Linking, 0, notYet[i]);
                Check.Contains(host, "Wait until your game says that 4 games are connected", "the host is given the number to wait for" + at);
                Check.Contains(host, "Only then press START", "and when to press START" + at);
                Check.False(host.Contains("race settings"), "not told to go ahead yet" + at + ": " + host);
                CheckGuestWaits(GuideWith(RoomPhase.Linking, 2, notYet[i]), at);
            }

            string go = GuideFor(RoomPhase.Linking, 4, 0, linked);
            Check.Contains(go, "Everyone's game is linked", "now it is time");
            Check.Contains(go, "says that 4 games are connected, press START", "though the number on the game's own screen decides");
            Check.Contains(go, "nobody else", "and one person presses");
            CheckGuestWaits(GuideFor(RoomPhase.Linking, 4, 2, linked), " (everyone linked)");
            Check.Contains(GuideFor(RoomPhase.Linking, 8, 0, linked), "8 games are connected", "the room's own number, eight");
            Check.Contains(GuideFor(RoomPhase.Linking, 2, 0, linked), "2 games are connected", "the room's own number, two");

            // A match can start without somebody who is not ready. Their game may still come, or never.
            string without = GuideWith(RoomPhase.Linking, 0, linked, linked, linked, GameStage.Booted);
            Check.Contains(without, "Dev's game is not there yet", "who is missing");
            Check.Contains(without, "4 games are connected", "the number with everybody");
            Check.Contains(without, "when it says 3", "and the number without Dev");
            string withoutTwo = GuideWith(RoomPhase.Linking, 0, linked, looking, GameStage.NotRunning, GameStage.Booted);
            Check.Contains(withoutTwo, "2 games are not there yet", "how many are missing");
            Check.Contains(withoutTwo, "when it says 2", "and the number without them");
            Check.Contains(GuideWith(RoomPhase.Linking, 0, looking, GameStage.Booted), "Wait until your game says that 2 games are connected",
                "one game alone cannot race");
            Check.Equal(UiTexts.GuideBooted, GuideWith(RoomPhase.Linking, 1, linked, GameStage.Booted, linked),
                "a game that is back in its menus still has to choose ONLINE RACE");
        }

        /// <summary>
        /// The room says "racing" once START was pressed in the game. The host picks the settings, and then
        /// every player enters the race for themselves with A on the "Awaiting entries" screen: whoever
        /// keeps their hands off is left out when the game's 15 seconds are up.
        /// </summary>
        private static void GuideRacing()
        {
            GameStage[] stages = new GameStage[] { GameStage.Linked, GameStage.Racing };
            for (int i = 0; i < stages.Length; i++)
            {
                string at = " (stage " + stages[i] + ")";
                string host = GuideFor(RoomPhase.Racing, 4, 0, stages[i]);
                Check.Contains(host, "Pick the race settings in the game", "the host's next step" + at);
                Check.Contains(host, "\"Awaiting entries\", every player presses A once", "and everybody enters, the host too" + at);
                Check.False(host.Contains("START"), "START was pressed already" + at + ": " + host);
                string guest = GuideFor(RoomPhase.Racing, 4, 3, stages[i]);
                Check.Contains(guest, "The host picks the race settings", "a guest leaves the settings alone" + at);
                Check.Contains(guest, "\"Awaiting entries\"", "a guest knows the screen to wait for" + at);
                Check.Contains(guest, "press A once", "and presses A there" + at);
            }

            const GameStage racing = GameStage.Racing;
            string alone = GuideWith(RoomPhase.Racing, 0, racing, GameStage.NotRunning, GameStage.NotRunning, GameStage.Booted);
            Check.Contains(alone, "Back to lobby", "nobody left to race with: the way out");
            Check.False(alone.Contains("race settings"), "and no settings for one game: " + alone);

            // A game that is still looking for the others was left out at START - or it is on its way and the
            // room was early (a game's packets alone do not say for sure that START was pressed). The host must
            // not begin with two of four games because of that.
            const GameStage looking = GameStage.Searching;
            string early = GuideWith(RoomPhase.Racing, 0, racing, racing, looking, looking);
            Check.Contains(early, "2 games are not connected yet", "how many are missing");
            Check.Contains(early, "wait until it says 4 games are connected", "no START before the full number");
            string one = GuideWith(RoomPhase.Racing, 0, racing, racing, looking, racing);
            Check.Contains(one, "Cleo's game is not connected yet", "who is missing");
            Check.Contains(one, "Back to lobby", "and how they get in once the race is on");
            Check.Equal(UiTexts.GuideRacingHost, GuideWith(RoomPhase.Racing, 0, racing, racing, GameStage.NotRunning, racing), "a closed game is not waited for");
            for (int slot = 0; slot < 2; slot++)
            {
                GameStage[] mine = new GameStage[] { racing, racing, racing, racing };
                mine[slot] = looking;
                string wait = GuideWith(RoomPhase.Racing, slot, mine);
                Check.Contains(wait, "Your game is not connected with the others yet", "my own game (seat " + slot + ")");
                Check.Contains(wait, "Leave it on its waiting screen", "what to do now (seat " + slot + ")");
                Check.Contains(wait, "Back to lobby", "and if they are racing already (seat " + slot + ")");
            }

            // My own game closed and was opened again while the others race: it cannot get in now.
            string left = GuideWith(RoomPhase.Racing, 1, racing, GameStage.Booted, racing, racing);
            Check.Contains(left, "without your game", "said plainly");
            Check.Contains(left, "Back to lobby", "and how to get back in");
            Check.Contains(GuideWith(RoomPhase.Racing, 0, GameStage.Booted, racing, racing), "When they have finished, press Back to lobby", "the host lets the others finish first");
        }

        /// <summary>
        /// The app holds a game's address for 20 seconds only, so in a slow lobby the games find each
        /// other before anybody pressed START RACE. That is no reason to start in the game.
        /// </summary>
        private static void GuideInLobby()
        {
            Check.Contains(GuideFor(RoomPhase.Lobby, 3, 0, GameStage.AskedForAddress), "press START RACE in this window", "the host's next step is in the app");
            Check.Equal(UiTexts.GuideWaiting, GuideFor(RoomPhase.Lobby, 3, 1, GameStage.AskedForAddress), "a guest waits");
            GameStage[] stages = new GameStage[] { GameStage.Searching, GameStage.Linked, GameStage.Racing };
            for (int i = 0; i < stages.Length; i++)
            {
                string at = " (stage " + stages[i] + ")";
                string host = GuideFor(RoomPhase.Lobby, 3, 0, stages[i]);
                Check.Contains(host, "Don't press anything in it yet", "nothing to press in the game" + at);
                Check.Contains(host, "press START RACE in this window", "the app comes first" + at);
                Check.False(host.Contains("race settings"), "no race settings in the lobby" + at + ": " + host);
                string guest = GuideFor(RoomPhase.Lobby, 3, 1, stages[i]);
                Check.Contains(guest, "Don't press anything in it yet", "the same for a guest" + at);
                Check.False(guest.Contains("START RACE"), "who has no START RACE" + at);
                Check.Contains(guest, "choose ONLINE RACE again", "a game that gave up is back at its title screen" + at);
            }
        }

        // ---- connection test ---------------------------------------------------------------------------------

        private static void ConnectionWords()
        {
            ConnectionView idle = ConnectionView.Build(null, false);
            Check.Equal(UiTexts.TestIdle, idle.Headline, "not tested yet");
            Check.Contains(idle.Lines[0], "Google and Cloudflare", "says who is asked before the test runs");
            ConnectionView running = ConnectionView.Build(null, true);
            Check.Equal(UiTexts.TestRunning, running.Headline, "running");

            ConnectionView yes = ConnectionView.Build(Scenes.Report(HostAbility.Yes, NatKind.Easy, true, null), false);
            Check.Equal("Good. Friends can connect to you directly.", yes.Headline, "the good result in plain words");
            Check.Equal(Tone.Good, yes.Tone, "green");
            Check.True(yes.Lines.Contains(UiTexts.TestUpnpYes), "says the router opened the port");
            Check.True(yes.Lines.Contains(UiTexts.TestDistanceTip), "says the test is not about speed");

            ConnectionView hard = ConnectionView.Build(Scenes.Report(HostAbility.Unlikely, NatKind.Difficult, false, null), false);
            Check.True(hard.Headline.StartsWith("Difficult router.", StringComparison.Ordinal), "the difficult result in plain words");
            Check.Equal(Tone.Fair, hard.Tone, "amber");
            Check.True(hard.Lines.Contains(UiTexts.TestNatDifficult), "explains the router kind");
            Check.True(hard.Lines.Contains(UiTexts.TestUpnpNo), "says the port was not opened");

            ConnectionView home = ConnectionView.Build(Scenes.Report(HostAbility.HomeNetworkOnly, NatKind.NoAnswer, false, null), false);
            Check.Equal(UiTexts.TestHomeOnly, home.Headline, "home network only");
            Check.Equal(Tone.Poor, home.Tone, "red");

            ConnectionView own = ConnectionView.Build(Scenes.Report(HostAbility.Probably, NatKind.Easy, false, "The tester's own headline.",
                "one", "two", "three", "four", "five"), false);
            Check.Equal("The tester's own headline.", own.Headline, "the tester's headline is passed through");
            Check.Equal(4 + 2, own.Lines.Count, "at most four of the tester's details, then the two tips");
        }

        // ---- the strings ---------------------------------------------------------------------------------

        private static void TextsHonest()
        {
            FieldInfo[] fields = typeof(UiTexts).GetFields(BindingFlags.Public | BindingFlags.Static);
            Check.True(fields.Length > 150, "all sentences live in UiTexts (" + fields.Length + " found)");
            string[] promises = new string[] { "guarantee", "lag-free", "lag free", "no lag", "anywhere in the world", "across the country",
                "long distance", "long-distance", "flawless", "perfectly" };
            string[] notOurs = new string[] { "nintendo", "192.168.", "10.0.0.", "127.0.0.1" };
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType != typeof(string)) continue;
                string value = (string)fields[i].GetValue(null);
                string name = fields[i].Name;
                Check.False(string.IsNullOrEmpty(value), name + " has words");
                Check.Equal(value.Trim(), name == "Dot" ? value.Trim() : value, name + " has no stray spaces at the ends");
                string lower = value.ToLowerInvariant();
                for (int p = 0; p < promises.Length; p++)
                {
                    Check.False(lower.Contains(promises[p]), name + " promises nothing about distance or quality ('" + promises[p] + "')");
                }
                for (int p = 0; p < notOurs.Length; p++)
                {
                    Check.False(lower.Contains(notOurs[p]), name + " names no company and no address ('" + notOurs[p] + "')");
                }
            }
            Check.Contains(UiTexts.Honest1, "early version", "the main menu says how far this has been tested");
            Check.Contains(UiTexts.Honest2, "longer button delay", "and what to do about distance");
            Check.Contains(UiTexts.Honest3, "not inside the game's own menus", "and where rooms live");
            Check.Contains(UiTexts.CodeRevealsAddress, "internet address", "the code's privacy cost is stated");
            Check.Equal("Good. Friends can connect to you directly.", UiTexts.TestYes, "connection test, good");
            Check.True(UiTexts.TestUnlikely.StartsWith("Difficult router.", StringComparison.Ordinal), "connection test, difficult");
        }

        private static void XInputSmoke()
        {
            // Only checks that asking Windows for the controller never throws, with or without one plugged in.
            XInputPad pad = new XInputPad(new FakeClock());
            for (int i = 0; i < 5; i++)
            {
                PadSample sample = pad.Read();
                Check.True(sample.StickX >= -1.0001 && sample.StickX <= 1.0001, "stick X is within -1..1");
                Check.True(sample.StickY >= -1.0001 && sample.StickY <= 1.0001, "stick Y is within -1..1");
            }
        }
    }
}
