using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;

namespace Ddo.Ui
{
    /// <summary>The front page: ONLINE RACE is the hero entry; Connection Test, Settings and Quit sit under it.</summary>
    internal sealed class MainMenuPage : UiPage
    {
        private readonly NavButton online;
        private readonly NavButton test;
        private readonly NavButton settings;
        private readonly NavButton quit;
        private readonly TextBlock playingAs;

        public MainMenuPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            ColumnDefinitions.Add(Col(540));
            ColumnDefinitions.Add(Col(48));
            ColumnDefinitions.Add(ColStar());

            TextBlock top = Theme.Heading(UiTexts.WordmarkTop, 66, Theme.TextBrush);
            top.LineHeight = 64;
            top.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            TextBlock bottom = Theme.Heading(UiTexts.WordmarkBottom, 66, Theme.AccentBrush);
            bottom.LineHeight = 64;
            bottom.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            Border stripe = new Border();
            stripe.Height = 6;
            stripe.Width = 300;
            stripe.HorizontalAlignment = HorizontalAlignment.Left;
            stripe.Background = Theme.HeroBrush;
            stripe.Margin = new Thickness(2, 6, 0, 8);
            stripe.RenderTransform = new System.Windows.Media.SkewTransform(-30, 0);
            TextBlock tagline = Theme.Text(UiTexts.Tagline, 17, Theme.Text2Brush);
            tagline.TextWrapping = TextWrapping.Wrap;

            online = Nav(new NavButton(ButtonKind.Hero, UiTexts.MenuOnlineRace, UiTexts.MenuOnlineRaceSub));
            online.Margin = new Thickness(0, 24, 0, 14);
            test = Nav(new NavButton(ButtonKind.Normal, UiTexts.MenuConnectionTest));
            test.Margin = new Thickness(0, 0, 0, 10);
            settings = Nav(new NavButton(ButtonKind.Normal, UiTexts.MenuSettings));
            settings.Margin = new Thickness(0, 0, 0, 10);
            quit = Nav(new NavButton(ButtonKind.Normal, UiTexts.MenuQuit));
            online.Clicked += delegate { Shell.Go(PageId.Online); };
            test.Clicked += delegate { Shell.Go(PageId.ConnectionTest); };
            settings.Clicked += delegate { Shell.Go(PageId.Settings); };
            quit.Clicked += delegate { if (Services.Quit != null) Services.Quit(); };

            playingAs = Theme.Text("", 14, Theme.DimBrush);
            playingAs.Margin = new Thickness(2, 14, 0, 0);

            StackPanel left = new StackPanel();
            left.VerticalAlignment = VerticalAlignment.Top;
            left.Children.Add(top);
            left.Children.Add(bottom);
            left.Children.Add(stripe);
            left.Children.Add(tagline);
            left.Children.Add(online);
            left.Children.Add(test);
            left.Children.Add(settings);
            left.Children.Add(quit);
            left.Children.Add(playingAs);
            Place(this, left, 0, 0);

            StackPanel how = new StackPanel();
            how.Children.Add(Theme.Caption(UiTexts.HowTitle));
            how.Children.Add(Step("1", UiTexts.How1));
            how.Children.Add(Step("2", UiTexts.How2));
            how.Children.Add(Step("3", UiTexts.How3));

            StackPanel honest = new StackPanel();
            honest.Children.Add(Theme.Caption(UiTexts.HonestTitle));
            honest.Children.Add(Note(UiTexts.Honest1));
            honest.Children.Add(Note(UiTexts.Honest2));
            honest.Children.Add(Note(UiTexts.Honest3));

            Border howPanel = Theme.Panel(how);
            howPanel.Margin = new Thickness(0, 12, 0, 16);
            Border honestPanel = Theme.Panel(honest);
            StackPanel right = new StackPanel();
            right.VerticalAlignment = VerticalAlignment.Top;
            right.Children.Add(howPanel);
            right.Children.Add(honestPanel);
            Place(this, right, 0, 2);

            Scope.SetDefault(online);
        }

        public override PageId Id { get { return PageId.MainMenu; } }
        public NavButton OnlineButton { get { return online; } }
        public NavButton TestButton { get { return test; } }
        public NavButton SettingsButton { get { return settings; } }
        public NavButton QuitButton { get { return quit; } }

        public override void OnEnter()
        {
            playingAs.Text = UiTexts.PlayingAs(Shell.PlayerName);
        }

        private static UIElement Step(string number, string text)
        {
            TextBlock digit = Theme.Heading(number, 17, Theme.InkBrush);
            digit.FontStyle = FontStyles.Normal;
            digit.HorizontalAlignment = HorizontalAlignment.Center;
            Border badge = new Border();
            badge.Width = 28;
            badge.Height = 28;
            badge.CornerRadius = new CornerRadius(14);
            badge.Background = Theme.AccentBrush;
            badge.VerticalAlignment = VerticalAlignment.Top;
            badge.Child = digit;
            TextBlock words = Theme.Wrapped(text, 16, Theme.TextBrush);
            words.Margin = new Thickness(12, 3, 0, 0);
            DockPanel row = new DockPanel();
            row.Margin = new Thickness(0, 10, 0, 0);
            DockPanel.SetDock(badge, Dock.Left);
            row.Children.Add(badge);
            row.Children.Add(words);
            return row;
        }

        private static UIElement Note(string text)
        {
            TextBlock words = Theme.Wrapped(text, 15, Theme.Text2Brush);
            words.Margin = new Thickness(0, 8, 0, 0);
            return words;
        }
    }

    /// <summary>ONLINE RACE: Create a Room / Join a Room.</summary>
    internal sealed class OnlinePage : UiPage
    {
        private readonly NavButton create;
        private readonly NavButton join;
        private readonly NavButton name;
        private readonly NavButton back;
        private readonly TextBlock hostHint;
        private readonly Ellipse hostDot;

        public OnlinePage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(24));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(18));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(RowStar());
            RowDefinitions.Add(RowAuto());

            TextBlock title;
            TextBlock sub;
            Place(this, BuildHeader(UiTexts.OnlineTitle, UiTexts.OnlineSub, out title, out sub), 0, 0);

            create = Nav(new NavButton(ButtonKind.Card, UiTexts.CreateRoom, UiTexts.CreateRoomSub));
            join = Nav(new NavButton(ButtonKind.Card, UiTexts.JoinRoom, UiTexts.JoinRoomSub));
            create.Clicked += delegate { Services.Controller.CreateRoom(Shell.PlayerName); };
            join.Clicked += delegate { Shell.Go(PageId.Join); };
            Grid cards = new Grid();
            cards.ColumnDefinitions.Add(ColStar());
            cards.ColumnDefinitions.Add(Col(24));
            cards.ColumnDefinitions.Add(ColStar());
            Place(cards, create, 0, 0);
            Place(cards, join, 0, 2);
            Place(this, cards, 2, 0);

            name = Nav(new NavButton(ButtonKind.Normal, UiTexts.NameRow));
            name.Width = 572;
            name.HorizontalAlignment = HorizontalAlignment.Left;
            name.Clicked += EditName;

            hostDot = Dots.Make(12);
            hostDot.VerticalAlignment = VerticalAlignment.Top;
            hostDot.Margin = new Thickness(0, 5, 8, 0);
            hostHint = Theme.Wrapped("", 15, Theme.Text2Brush);
            DockPanel hostLine = new DockPanel();
            DockPanel.SetDock(hostDot, Dock.Left);
            hostLine.Children.Add(hostDot);
            hostLine.Children.Add(hostHint);
            hostLine.Margin = new Thickness(24, 4, 0, 0);

            Grid nameRow = new Grid();
            nameRow.ColumnDefinitions.Add(Col(572));
            nameRow.ColumnDefinitions.Add(ColStar());
            Place(nameRow, name, 0, 0);
            Place(nameRow, hostLine, 0, 1);
            Place(this, nameRow, 4, 0);

            TextBlock reveal = Theme.Wrapped(UiTexts.CodeRevealsAddress, 14, Theme.DimBrush);
            reveal.VerticalAlignment = VerticalAlignment.Top;
            reveal.Margin = new Thickness(0, 18, 0, 0);
            Place(this, reveal, 5, 0);

            back = Nav(new NavButton(ButtonKind.Quiet, UiTexts.Back));
            back.Width = 160;
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.CentreLabel();
            back.Clicked += delegate { Shell.Back(); };
            Place(this, back, 6, 0);

            Scope.SetDefault(create);
        }

        public override PageId Id { get { return PageId.Online; } }
        public NavButton CreateButton { get { return create; } }
        public NavButton JoinButton { get { return join; } }
        public NavButton NameButton { get { return name; } }

        public override void OnEnter()
        {
            name.ValueText = Shell.PlayerName;
        }

        public override void OnStatus(AppStatus status)
        {
            name.ValueText = Shell.PlayerName;
            ConnectionReport report = status == null ? null : status.Connection;
            if (report == null)
            {
                hostHint.Text = UiTexts.HostHintUnknown;
                hostDot.Fill = Theme.DimBrush;
            }
            else
            {
                ConnectionView view = ConnectionView.Build(report, false);
                hostHint.Text = view.Headline;
                hostDot.Fill = Theme.ToneBrush(view.Tone);
            }
        }

        public override void GetHints(List<HintItem> hints)
        {
            base.GetHints(hints);
            hints.Add(new HintItem(NavKey.Back, UiTexts.HintBack));
        }

        private void EditName()
        {
            Shell.EditText(UiTexts.NameTitle, UiTexts.NamePrompt, Shell.PlayerName, Proto.MaxNameLength, SaveName);
        }

        private void SaveName(string typed)
        {
            AppSettings settings = Services.Controller.GetSettings() ?? new AppSettings();
            settings.PlayerName = Texts.CleanName(typed);
            Services.Controller.SaveSettings(settings);
            name.ValueText = Shell.PlayerName;
        }
    }

    /// <summary>"Creating your room" / "Joining": a short wait with a way out where there is one.</summary>
    internal sealed class BusyPage : UiPage
    {
        private readonly TextBlock title;
        private readonly TextBlock sub;
        private readonly Border[] pips = new Border[5];
        private readonly NavButton cancel;
        private int lit = -1;

        public BusyPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            title = Theme.Heading("", 46, Theme.TextBrush);
            title.HorizontalAlignment = HorizontalAlignment.Center;
            sub = Theme.Text("", 18, Theme.Text2Brush);
            sub.HorizontalAlignment = HorizontalAlignment.Center;
            sub.Margin = new Thickness(0, 8, 0, 26);

            StackPanel row = new StackPanel();
            row.Orientation = Orientation.Horizontal;
            row.HorizontalAlignment = HorizontalAlignment.Center;
            for (int i = 0; i < pips.Length; i++)
            {
                Border pip = new Border();
                pip.Width = 34;
                pip.Height = 12;
                pip.Margin = new Thickness(5, 0, 5, 0);
                pip.Background = Theme.LineBrush;
                pip.RenderTransform = new System.Windows.Media.SkewTransform(-24, 0);
                pips[i] = pip;
                row.Children.Add(pip);
            }

            cancel = Nav(new NavButton(ButtonKind.Normal, UiTexts.Cancel));
            cancel.Width = 240;
            cancel.Margin = new Thickness(0, 34, 0, 0);
            cancel.HorizontalAlignment = HorizontalAlignment.Center;
            cancel.CentreLabel();
            cancel.Clicked += delegate { Services.Controller.CancelJoin(); };

            StackPanel stack = new StackPanel();
            stack.VerticalAlignment = VerticalAlignment.Center;
            stack.Children.Add(title);
            stack.Children.Add(sub);
            stack.Children.Add(row);
            stack.Children.Add(cancel);
            Children.Add(stack);
        }

        public override PageId Id { get { return PageId.Busy; } }
        public NavButton CancelButton { get { return cancel; } }
        public string TitleText { get { return title.Text; } }

        public override void OnStatus(AppStatus status)
        {
            bool joining = status != null && status.Phase == AppPhase.Joining;
            title.Text = joining ? UiTexts.JoiningTitle : UiTexts.CreatingTitle;
            sub.Text = joining ? UiTexts.JoiningSub : UiTexts.CreatingSub;
            cancel.Visibility = joining ? Visibility.Visible : Visibility.Hidden;
            Scope.EnsureValid();
        }

        public override void OnTick(long nowMs)
        {
            int now = (int)((nowMs / 220) % pips.Length);
            if (now == lit) return;
            lit = now;
            for (int i = 0; i < pips.Length; i++)
            {
                pips[i].Background = i == lit ? Theme.AccentBrush : Theme.LineBrush;
            }
        }

        public override bool OnBack()
        {
            AppStatus status = Shell.Status;
            if (status != null && status.Phase == AppPhase.Joining) Services.Controller.CancelJoin();
            return true;
        }

        public override void GetHints(List<HintItem> hints)
        {
            AppStatus status = Shell.Status;
            if (status != null && status.Phase == AppPhase.Joining)
            {
                hints.Add(new HintItem(NavKey.Back, UiTexts.HintCancel));
            }
        }
    }
}
