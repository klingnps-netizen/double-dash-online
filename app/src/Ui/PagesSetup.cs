using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace Ddo.Ui
{
    /// <summary>
    /// First-run setup: find Dolphin, pick or drop the player's own disc image, then build the
    /// private patched copy with a progress bar. Problems are said in plain words where they happen.
    /// </summary>
    internal sealed class SetupPage : UiPage
    {
        private readonly Ellipse dolphinDot;
        private readonly TextBlock dolphinStatus;
        private readonly TextBlock dolphinPath;
        private readonly TextBlock controllerNote;
        private readonly NavButton chooseDolphin;
        private readonly Ellipse discDot;
        private readonly TextBlock discStatus;
        private readonly TextBlock discPathText;
        private readonly NavButton chooseDisc;
        private readonly TextBlock buildText;
        private readonly ProgressStrip strip;
        private readonly TextBlock percentText;
        private readonly NavButton start;
        private readonly NavButton cancel;
        private readonly NavButton quit;

        private DolphinInfo dolphin;
        private DiscInfo disc;
        private string discPath;
        private bool discChecking;
        private int discCheckNumber;
        private bool checkedOnce;
        private bool running;
        private const int LookAgainMs = 3000;
        private long lookAgainAtMs = -1;
        private bool lookingAgain;

        public SetupPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(16));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(12));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(12));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(RowStar());
            RowDefinitions.Add(RowAuto());

            TextBlock title;
            TextBlock sub;
            Place(this, BuildHeader(UiTexts.SetupTitle, UiTexts.SetupSub, out title, out sub), 0, 0);

            // ---- 1: Dolphin ------------------------------------------------------------------------------
            dolphinDot = Dots.Make(12);
            dolphinStatus = Theme.Wrapped("", 16, Theme.TextBrush);
            dolphinPath = Theme.Text("", 13, Theme.DimBrush);
            controllerNote = Theme.Wrapped("", 14, Theme.FairBrush);
            chooseDolphin = Nav(new NavButton(ButtonKind.Normal, UiTexts.SetupDolphinChoose));
            chooseDolphin.CentreLabel();
            chooseDolphin.Clicked += PickDolphin;
            Place(this, StepCard("1", UiTexts.SetupStep1, dolphinDot, dolphinStatus, dolphinPath, controllerNote, chooseDolphin), 2, 0);

            // ---- 2: the disc image -----------------------------------------------------------------------
            discDot = Dots.Make(12);
            discStatus = Theme.Wrapped("", 16, Theme.TextBrush);
            discPathText = Theme.Text("", 13, Theme.DimBrush);
            TextBlock discNote = Theme.Wrapped(UiTexts.SetupDiscNote, 13, Theme.DimBrush);
            chooseDisc = Nav(new NavButton(ButtonKind.Normal, UiTexts.SetupDiscChoose));
            chooseDisc.CentreLabel();
            chooseDisc.Clicked += PickDisc;
            Place(this, StepCard("2", UiTexts.SetupStep2, discDot, discStatus, discPathText, discNote, chooseDisc), 4, 0);

            // ---- 3: build --------------------------------------------------------------------------------
            buildText = Theme.Wrapped("", 16, Theme.TextBrush);
            strip = new ProgressStrip();
            strip.Margin = new Thickness(0, 10, 0, 0);
            percentText = Theme.Strong("", 15, Theme.AccentBrush);
            percentText.HorizontalAlignment = HorizontalAlignment.Right;
            percentText.Margin = new Thickness(0, 4, 0, 0);
            StackPanel buildWords = new StackPanel();
            buildWords.VerticalAlignment = VerticalAlignment.Center;
            buildWords.Children.Add(Theme.Caption(UiTexts.SetupStep3));
            buildWords.Children.Add(buildText);
            buildWords.Children.Add(strip);
            buildWords.Children.Add(percentText);
            buildText.Margin = new Thickness(0, 4, 0, 0);

            start = Nav(new NavButton(ButtonKind.Primary, UiTexts.SetupStart));
            start.CentreLabel();
            start.Clicked += StartSetup;
            cancel = Nav(new NavButton(ButtonKind.Normal, UiTexts.Cancel));
            cancel.CentreLabel();
            cancel.Clicked += AskCancel;
            Grid buildButtons = new Grid();
            buildButtons.VerticalAlignment = VerticalAlignment.Center;
            buildButtons.Children.Add(start);
            buildButtons.Children.Add(cancel);
            Place(this, Card("3", buildWords, buildButtons), 6, 0);

            TextBlock foot = Theme.Wrapped(UiTexts.SetupFootnote, 14, Theme.DimBrush);
            foot.VerticalAlignment = VerticalAlignment.Center;
            quit = Nav(new NavButton(ButtonKind.Quiet, UiTexts.MenuQuit));
            quit.Width = 140;
            quit.CentreLabel();
            quit.Clicked += delegate { if (Services.Quit != null) Services.Quit(); };
            Grid footRow = new Grid();
            footRow.ColumnDefinitions.Add(ColStar());
            footRow.ColumnDefinitions.Add(ColAuto());
            Place(footRow, foot, 0, 0);
            Place(footRow, quit, 0, 1);
            Place(this, footRow, 8, 0);

            Refresh();
        }

        public override PageId Id { get { return PageId.Setup; } }
        public NavButton ChooseDolphinButton { get { return chooseDolphin; } }
        public NavButton ChooseDiscButton { get { return chooseDisc; } }
        public NavButton StartButton { get { return start; } }
        public NavButton CancelButton { get { return cancel; } }
        public string DolphinStatusText { get { return dolphinStatus.Text; } }
        public string DiscStatusText { get { return discStatus.Text; } }
        public string BuildText { get { return buildText.Text; } }
        public int ProgressPercent { get { return strip.Percent; } }

        public override void OnEnter()
        {
            if (checkedOnce) return;
            checkedOnce = true;
            AppSettings settings = Services.Controller.GetSettings() ?? new AppSettings();
            string known = string.IsNullOrEmpty(settings.DolphinPath) ? null : settings.DolphinPath;
            dolphin = Services.Controller.CheckDolphin(known);
            if ((dolphin == null || !dolphin.Ok) && known != null)
            {
                DolphinInfo usual = Services.Controller.CheckDolphin(null);
                if (usual != null && usual.Ok) dolphin = usual;
            }
            if (!string.IsNullOrEmpty(settings.DiscImagePath)) CheckDisc(settings.DiscImagePath);
            Refresh();
            // The highlight starts on the next thing to do.
            if (dolphin == null || !dolphin.Ok) Scope.Focus(chooseDolphin);
            else if (disc != null && disc.Ok) Scope.Focus(start);
            else Scope.Focus(chooseDisc);
        }

        public override void OnStatus(AppStatus status)
        {
            Refresh();
        }

        /// <summary>
        /// While the page says that Dolphin has no controller, it looks again every few seconds: the
        /// player may be setting one up in Dolphin right now.
        /// </summary>
        public override void OnTick(long nowMs)
        {
            if (running || lookingAgain || ControllerProblem.Length == 0)
            {
                lookAgainAtMs = -1;
                return;
            }
            if (lookAgainAtMs < 0) lookAgainAtMs = nowMs + LookAgainMs;
            if (nowMs < lookAgainAtMs) return;
            lookAgainAtMs = -1;
            lookingAgain = true;
            DolphinInfo before = dolphin;
            DolphinInfo now = null;
            Services.Ui.RunInBackground(
                delegate { now = Services.Controller.CheckDolphin(before.ExePath); },
                delegate
                {
                    lookingAgain = false;
                    // Another Dolphin.exe may have been chosen meanwhile.
                    if (dolphin != before || now == null || !now.Ok) return;
                    dolphin = now;
                    Refresh();
                });
        }

        /// <summary>A Dolphin that can be used may still have no controller set up; "" when all is well.</summary>
        private string ControllerProblem
        {
            get { return dolphin != null && dolphin.Ok ? (dolphin.Problem ?? "") : ""; }
        }

        public override bool OnDropFile(string path)
        {
            if (running || string.IsNullOrEmpty(path)) return false;
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) UseDolphin(path);
            else CheckDisc(path);
            return true;
        }

        public override bool OnBack()
        {
            if (running) AskCancel();
            return true;
        }

        private void PickDolphin()
        {
            if (running || Services.Files == null) return;
            string path = Services.Files.PickFile(UiTexts.SetupDolphinPickTitle, UiTexts.SetupDolphinFilter);
            if (path != null) UseDolphin(path);
        }

        private void UseDolphin(string path)
        {
            dolphin = Services.Controller.CheckDolphin(path);
            // A disc could not be checked without Dolphin's own tool: try it again now.
            if (dolphin != null && dolphin.Ok && discPath != null && (disc == null || !disc.Ok)) CheckDisc(discPath);
            Refresh();
            if (dolphin != null && dolphin.Ok) Scope.Focus(disc != null && disc.Ok ? (INavItem)start : chooseDisc);
        }

        private void PickDisc()
        {
            if (running || Services.Files == null) return;
            string path = Services.Files.PickFile(UiTexts.SetupDiscPickTitle, UiTexts.SetupDiscFilter);
            if (path != null) CheckDisc(path);
        }

        private void CheckDisc(string path)
        {
            discPath = path;
            discChecking = true;
            disc = null;
            int number = ++discCheckNumber;
            DiscInfo result = null;
            Refresh();
            Services.Ui.RunInBackground(
                delegate { result = Services.Controller.CheckDisc(path); },
                delegate
                {
                    if (number != discCheckNumber) return;   // a newer check replaced this one
                    discChecking = false;
                    disc = result;
                    Refresh();
                    // The button was switched off while the file was checked, so the highlight left it: put it
                    // on the next thing to do (Start if all is well, otherwise back on "choose disc image").
                    if (disc != null && disc.Ok && dolphin != null && dolphin.Ok) Scope.Focus(start);
                    else if (dolphin != null && dolphin.Ok) Scope.Focus(chooseDisc);
                });
        }

        private void StartSetup()
        {
            if (running || dolphin == null || !dolphin.Ok || disc == null || !disc.Ok) return;
            Services.Controller.BeginSetup(dolphin.ExePath, disc.Path);
        }

        private void AskCancel()
        {
            Shell.Confirm(UiTexts.ConfirmCancelSetupTitle, UiTexts.ConfirmCancelSetupText, UiTexts.ConfirmCancelSetupYes,
                UiTexts.KeepGoing, true, delegate { Services.Controller.CancelSetup(); });
        }

        private void Refresh()
        {
            AppStatus status = Shell.Status;
            running = status != null && status.Phase == AppPhase.SettingUp;
            SetupProgress progress = status == null ? null : status.SetupProgress;

            // 1
            if (dolphin == null)
            {
                dolphinDot.Fill = Theme.DimBrush;
                dolphinStatus.Text = UiTexts.SetupDolphinLooking;
                dolphinPath.Text = "";
            }
            else if (dolphin.Ok)
            {
                dolphinDot.Fill = Theme.GoodBrush;
                dolphinStatus.Text = UiTexts.SetupDolphinFound(dolphin.Version);
                dolphinPath.Text = PathText.Shorten(dolphin.ExePath, 76);
            }
            else
            {
                dolphinDot.Fill = Theme.PoorBrush;
                dolphinStatus.Text = string.IsNullOrEmpty(dolphin.Problem) ? UiTexts.SetupDolphinMissing : dolphin.Problem;
                dolphinPath.Text = PathText.Shorten(dolphin.ExePath, 76);
            }
            dolphinPath.Visibility = dolphinPath.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            controllerNote.Text = ControllerProblem;
            controllerNote.Visibility = controllerNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            // 2
            if (discChecking)
            {
                discDot.Fill = Theme.FairBrush;
                discStatus.Text = UiTexts.SetupDiscChecking;
            }
            else if (disc == null)
            {
                discDot.Fill = Theme.DimBrush;
                discStatus.Text = UiTexts.SetupDiscNone;
            }
            else if (disc.Ok)
            {
                discDot.Fill = Theme.GoodBrush;
                discStatus.Text = UiTexts.SetupDiscGood;
            }
            else
            {
                discDot.Fill = Theme.PoorBrush;
                discStatus.Text = string.IsNullOrEmpty(disc.Problem) ? UiTexts.SetupDiscBad : disc.Problem;
            }
            discPathText.Text = PathText.Shorten(discPath, 76);
            discPathText.Visibility = discPathText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            // 3
            bool ready = dolphin != null && dolphin.Ok && disc != null && disc.Ok && !discChecking;
            bool failed = !running && progress != null && progress.Step == SetupStep.Failed;
            bool cancelled = !running && progress != null && progress.Step == SetupStep.Cancelled;
            if (running)
            {
                int percent = progress == null ? 0 : progress.Percent;
                buildText.Text = progress == null || string.IsNullOrEmpty(progress.Text) ? UiTexts.SetupWorking : progress.Text;
                buildText.Foreground = Theme.TextBrush;
                strip.Set(percent);
                percentText.Text = UiTexts.SetupPercent(strip.Percent);
            }
            else if (failed)
            {
                buildText.Text = string.IsNullOrEmpty(progress.Text) ? UiTexts.WindowProblem : progress.Text;
                buildText.Foreground = Theme.PoorBrush;
            }
            else
            {
                buildText.Text = cancelled ? UiTexts.SetupCancelled : (ready ? UiTexts.SetupStartHint : UiTexts.SetupNeedBoth);
                buildText.Foreground = ready || cancelled ? Theme.TextBrush : Theme.Text2Brush;
            }
            strip.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            percentText.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            start.Text = failed ? UiTexts.SetupRetry : UiTexts.SetupStart;
            start.Visibility = running ? Visibility.Hidden : Visibility.Visible;
            start.Enabled = ready && !running;
            cancel.Visibility = running ? Visibility.Visible : Visibility.Hidden;
            chooseDolphin.Enabled = !running;
            chooseDisc.Enabled = !running && !discChecking;

            if (running) Scope.SetDefault(cancel);
            else if (dolphin == null || !dolphin.Ok) Scope.SetDefault(chooseDolphin);
            else if (!ready) Scope.SetDefault(chooseDisc);
            else Scope.SetDefault(start);
            Scope.EnsureValid();
        }

        private UIElement StepCard(string number, string caption, Ellipse dot, TextBlock status, TextBlock path, TextBlock note, NavButton button)
        {
            DockPanel line = new DockPanel();
            line.Margin = new Thickness(0, 4, 0, 0);
            dot.VerticalAlignment = VerticalAlignment.Top;
            dot.Margin = new Thickness(0, 6, 9, 0);
            DockPanel.SetDock(dot, Dock.Left);
            line.Children.Add(dot);
            line.Children.Add(status);
            StackPanel words = new StackPanel();
            words.VerticalAlignment = VerticalAlignment.Center;
            words.Children.Add(Theme.Caption(caption));
            words.Children.Add(line);
            path.Margin = new Thickness(21, 2, 0, 0);
            words.Children.Add(path);
            if (note != null)
            {
                note.Margin = new Thickness(21, 2, 0, 0);
                words.Children.Add(note);
            }
            return Card(number, words, button);
        }

        private UIElement Card(string number, UIElement words, FrameworkElement action)
        {
            TextBlock digit = Theme.Heading(number, 24, Theme.InkBrush);
            digit.FontStyle = FontStyles.Normal;
            digit.HorizontalAlignment = HorizontalAlignment.Center;
            Border badge = new Border();
            badge.Width = 44;
            badge.Height = 44;
            badge.CornerRadius = new CornerRadius(22);
            badge.Background = Theme.AccentBrush;
            badge.VerticalAlignment = VerticalAlignment.Center;
            badge.HorizontalAlignment = HorizontalAlignment.Left;
            badge.Child = digit;

            action.Width = 260;
            action.VerticalAlignment = VerticalAlignment.Center;
            Grid grid = new Grid();
            grid.MinHeight = 76;
            grid.ColumnDefinitions.Add(Col(64));
            grid.ColumnDefinitions.Add(ColStar());
            grid.ColumnDefinitions.Add(Col(24));
            grid.ColumnDefinitions.Add(ColAuto());
            Place(grid, badge, 0, 0);
            Place(grid, words, 0, 1);
            Place(grid, action, 0, 3);
            return Theme.Panel(grid);
        }
    }

    /// <summary>Connection Test: can friends reach this PC when it hosts? Answered in plain words.</summary>
    internal sealed class ConnectionTestPage : UiPage
    {
        private readonly Ellipse dot;
        private readonly TextBlock headline;
        private readonly StackPanel lines = new StackPanel();
        private readonly NavButton run;
        private readonly NavButton back;
        private string shownSignature;

        public ConnectionTestPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(20));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(18));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(RowStar());

            TextBlock title;
            TextBlock sub;
            Place(this, BuildHeader(UiTexts.TestTitle, UiTexts.TestSub, out title, out sub), 0, 0);

            dot = Dots.Make(20);
            dot.VerticalAlignment = VerticalAlignment.Top;
            dot.Margin = new Thickness(0, 9, 14, 0);
            headline = Theme.Wrapped("", 27, Theme.TextBrush);
            headline.FontWeight = FontWeights.SemiBold;
            DockPanel top = new DockPanel();
            DockPanel.SetDock(dot, Dock.Left);
            top.Children.Add(dot);
            top.Children.Add(headline);
            lines.Margin = new Thickness(34, 8, 0, 0);
            StackPanel result = new StackPanel();
            result.Children.Add(top);
            result.Children.Add(lines);
            Border panel = Theme.Panel(result);
            panel.Padding = new Thickness(26, 20, 26, 22);
            panel.MinHeight = 230;
            Place(this, panel, 2, 0);

            run = Nav(new NavButton(ButtonKind.Primary, UiTexts.TestRun));
            run.Width = 300;
            run.CentreLabel();
            run.Margin = new Thickness(0, 0, 14, 0);
            run.Clicked += delegate { Services.Controller.BeginConnectionTest(); };
            back = Nav(new NavButton(ButtonKind.Normal, UiTexts.Back));
            back.Width = 160;
            back.Height = 60;
            back.CentreLabel();
            back.Clicked += delegate { Shell.Back(); };
            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.Children.Add(run);
            buttons.Children.Add(back);
            Place(this, buttons, 4, 0);

            Scope.SetDefault(run);
        }

        public override PageId Id { get { return PageId.ConnectionTest; } }
        public NavButton RunButton { get { return run; } }
        public string HeadlineText { get { return headline.Text; } }
        public int LineCount { get { return lines.Children.Count; } }

        public override void OnStatus(AppStatus status)
        {
            bool running = status != null && status.ConnectionTestRunning;
            ConnectionReport report = status == null ? null : status.Connection;
            ConnectionView view = ConnectionView.Build(report, running);
            string signature = view.Headline + "|" + string.Join("|", view.Lines.ToArray()) + "|" + view.Tone;
            run.Enabled = !running;
            run.Text = report == null ? UiTexts.TestRun : UiTexts.TestRunAgain;
            if (signature != shownSignature)
            {
                shownSignature = signature;
                dot.Fill = Theme.ToneBrush(view.Tone);
                headline.Text = view.Headline;
                lines.Children.Clear();
                for (int i = 0; i < view.Lines.Count; i++)
                {
                    Ellipse bullet = Dots.Make(7);
                    bullet.VerticalAlignment = VerticalAlignment.Top;
                    bullet.Margin = new Thickness(0, 9, 10, 0);
                    TextBlock words = Theme.Wrapped(view.Lines[i], 17, Theme.Text2Brush);
                    DockPanel line = new DockPanel();
                    line.Margin = new Thickness(0, 6, 0, 0);
                    DockPanel.SetDock(bullet, Dock.Left);
                    line.Children.Add(bullet);
                    line.Children.Add(words);
                    lines.Children.Add(line);
                }
            }
            Scope.EnsureValid();
        }

        public override void GetHints(List<HintItem> hints)
        {
            base.GetHints(hints);
            hints.Add(new HintItem(NavKey.Back, UiTexts.HintBack));
        }
    }

    /// <summary>Settings: name, Dolphin, disc image, full screen, send-twice, logs.</summary>
    internal sealed class SettingsPage : UiPage
    {
        private const int PathChars = 54;

        private readonly NavButton name;
        private readonly NavButton dolphin;
        private readonly NavButton disc;
        private readonly NavToggle gameFullscreen;
        private readonly NavToggle windowFullscreen;
        private readonly NavToggle dup;
        private readonly NavButton logs;
        private readonly NavButton back;
        private bool busy;

        public SettingsPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(14));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(RowStar());
            RowDefinitions.Add(RowAuto());

            TextBlock title;
            TextBlock sub;
            Place(this, BuildHeader(UiTexts.SettingsTitle, UiTexts.SettingsSub, out title, out sub), 0, 0);

            name = Nav(new NavButton(ButtonKind.Normal, UiTexts.SettingsName));
            dolphin = Nav(new NavButton(ButtonKind.Normal, UiTexts.SettingsDolphin));
            disc = Nav(new NavButton(ButtonKind.Normal, UiTexts.SettingsDisc));
            gameFullscreen = Nav(new NavToggle(ButtonKind.Normal, UiTexts.SettingsGameFullscreen, null, true));
            windowFullscreen = Nav(new NavToggle(ButtonKind.Normal, UiTexts.SettingsWindowFullscreen, null, false));
            dup = Nav(new NavToggle(ButtonKind.Normal, UiTexts.SettingsDup, UiTexts.SettingsDupSub, true));
            logs = Nav(new NavButton(ButtonKind.Normal, UiTexts.SettingsLogs, UiTexts.SettingsLogsSub));
            name.Clicked += EditName;
            dolphin.Clicked += PickDolphin;
            disc.Clicked += PickDisc;
            gameFullscreen.Toggled += delegate(bool on) { Save(delegate(AppSettings s) { s.Fullscreen = on; }); };
            dup.Toggled += delegate(bool on) { Save(delegate(AppSettings s) { s.DuplicateSend = on; }); };
            windowFullscreen.Toggled += delegate(bool on)
            {
                if (Services.ToggleFullscreen != null) Services.ToggleFullscreen();
                SyncWindowToggle();
            };
            logs.Clicked += delegate { Services.Controller.OpenLogsFolder(); };

            StackPanel list = new StackPanel();
            list.Width = 920;
            list.HorizontalAlignment = HorizontalAlignment.Left;
            NavButton[] all = new NavButton[] { name, dolphin, disc, gameFullscreen, windowFullscreen, dup, logs };
            for (int i = 0; i < all.Length; i++)
            {
                all[i].Margin = new Thickness(0, 0, 0, 8);
                list.Children.Add(all[i]);
            }
            Place(this, list, 2, 0);

            back = Nav(new NavButton(ButtonKind.Quiet, UiTexts.Back));
            back.Width = 160;
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.CentreLabel();
            back.Clicked += delegate { Shell.Back(); };
            Place(this, back, 4, 0);

            Scope.SetDefault(name);
        }

        public override PageId Id { get { return PageId.Settings; } }
        public NavButton NameButton { get { return name; } }
        public NavButton DolphinButton { get { return dolphin; } }
        public NavButton DiscButton { get { return disc; } }
        public NavToggle GameFullscreenToggle { get { return gameFullscreen; } }
        public NavToggle WindowFullscreenToggle { get { return windowFullscreen; } }
        public NavToggle DupToggle { get { return dup; } }
        public NavButton LogsButton { get { return logs; } }

        public override void OnEnter()
        {
            Show();
        }

        public override void OnTick(long nowMs)
        {
            // F11 can change this behind the page's back.
            SyncWindowToggle();
        }

        public override bool OnDropFile(string path)
        {
            if (string.IsNullOrEmpty(path) || busy) return false;
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) UseDolphin(path);
            else UseDisc(path);
            return true;
        }

        public override void GetHints(List<HintItem> hints)
        {
            base.GetHints(hints);
            hints.Add(new HintItem(NavKey.Back, UiTexts.HintBack));
        }

        private void Show()
        {
            AppSettings settings = Services.Controller.GetSettings() ?? new AppSettings();
            name.ValueText = Texts.CleanName(settings.PlayerName);
            dolphin.ValueText = string.IsNullOrEmpty(settings.DolphinPath) ? UiTexts.SettingsNotSet : PathText.Shorten(settings.DolphinPath, PathChars);
            disc.ValueText = string.IsNullOrEmpty(settings.DiscImagePath) ? UiTexts.SettingsNotSet : PathText.Shorten(settings.DiscImagePath, PathChars);
            gameFullscreen.IsOn = settings.Fullscreen;
            dup.IsOn = settings.DuplicateSend;
            SyncWindowToggle();
        }

        private void SyncWindowToggle()
        {
            if (Services.IsFullscreen != null) windowFullscreen.IsOn = Services.IsFullscreen();
        }

        private void Save(Action<AppSettings> change)
        {
            AppSettings settings = Services.Controller.GetSettings() ?? new AppSettings();
            change(settings);
            Services.Controller.SaveSettings(settings);
            Show();
        }

        private void EditName()
        {
            Shell.EditText(UiTexts.NameTitle, UiTexts.NamePrompt, Shell.PlayerName, Proto.MaxNameLength, delegate(string typed)
            {
                Save(delegate(AppSettings s) { s.PlayerName = Texts.CleanName(typed); });
                Shell.Toast(UiMessageKind.Info, UiTexts.SettingsNameSaved);
            });
        }

        private void PickDolphin()
        {
            if (Services.Files == null) return;
            string path = Services.Files.PickFile(UiTexts.SetupDolphinPickTitle, UiTexts.SetupDolphinFilter);
            if (path != null) UseDolphin(path);
        }

        private void UseDolphin(string path)
        {
            DolphinInfo info = Services.Controller.CheckDolphin(path);
            if (info == null || !info.Ok)
            {
                Shell.Toast(UiMessageKind.Error, info == null || string.IsNullOrEmpty(info.Problem) ? UiTexts.SetupDolphinMissing : info.Problem);
                return;
            }
            Save(delegate(AppSettings s) { s.DolphinPath = info.ExePath; });
            Shell.Toast(UiMessageKind.Info, UiTexts.SettingsDolphinSaved);
            // A good Dolphin in which no controller is set up says so here.
            if (!string.IsNullOrEmpty(info.Problem)) Shell.Toast(UiMessageKind.Warning, info.Problem);
        }

        private void PickDisc()
        {
            if (Services.Files == null || busy) return;
            string path = Services.Files.PickFile(UiTexts.SetupDiscPickTitle, UiTexts.SetupDiscFilter);
            if (path != null) UseDisc(path);
        }

        private void UseDisc(string path)
        {
            busy = true;
            disc.ValueText = UiTexts.SetupDiscChecking;
            DiscInfo info = null;
            Services.Ui.RunInBackground(
                delegate { info = Services.Controller.CheckDisc(path); },
                delegate
                {
                    busy = false;
                    Show();
                    if (info == null || !info.Ok)
                    {
                        Shell.Toast(UiMessageKind.Error, info == null || string.IsNullOrEmpty(info.Problem) ? UiTexts.SetupDiscBad : info.Problem);
                        return;
                    }
                    Shell.Confirm(UiTexts.ConfirmDiscTitle, UiTexts.ConfirmDiscText, UiTexts.ConfirmDiscYes, UiTexts.Cancel, false, delegate
                    {
                        AppSettings settings = Services.Controller.GetSettings() ?? new AppSettings();
                        Services.Controller.BeginSetup(settings.DolphinPath, info.Path);
                    });
                });
        }
    }
}
