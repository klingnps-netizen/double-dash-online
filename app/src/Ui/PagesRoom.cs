using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Ddo.Ui
{
    /// <summary>One of the eight player cards in the lobby.</summary>
    internal sealed class PlayerCardView : Border
    {
        public const double NameWidth = 200;

        private readonly TextBlock badge;
        private readonly Border badgeBox;
        private readonly TextBlock hostTag;
        private readonly TextBlock youTag;
        private readonly TextBlock name;
        private readonly Ellipse stageDot;
        private readonly TextBlock stage;
        private readonly Ellipse linkDot;
        private readonly TextBlock link;
        private readonly TextBlock speed;
        private readonly TextBlock dolphin;
        private readonly Grid details;

        public PlayerCardView(int slot)
        {
            Height = 114;
            CornerRadius = new CornerRadius(12);
            BorderThickness = new Thickness(2.5);
            Padding = new Thickness(10, 7, 10, 7);
            Background = Theme.PanelBrush;

            badge = Theme.Heading(UiTexts.SlotBadge(slot), 15, Theme.TextBrush);
            badge.FontStyle = FontStyles.Normal;
            badge.HorizontalAlignment = HorizontalAlignment.Center;
            badgeBox = new Border();
            badgeBox.Width = 38;
            badgeBox.Height = 26;
            badgeBox.CornerRadius = new CornerRadius(6);
            badgeBox.Background = Theme.PanelHiBrush;
            badgeBox.HorizontalAlignment = HorizontalAlignment.Left;
            badgeBox.Margin = new Thickness(0, 4, 0, 5);
            badgeBox.Child = badge;
            hostTag = MakeTag(UiTexts.TagHost, Theme.AccentBrush);
            youTag = MakeTag(UiTexts.TagYou, Theme.GoodBrush);
            StackPanel rail = new StackPanel();
            rail.Children.Add(badgeBox);
            rail.Children.Add(hostTag);
            rail.Children.Add(youTag);

            name = Theme.Strong("", 19, Theme.TextBrush);
            name.HorizontalAlignment = HorizontalAlignment.Left;

            stageDot = Dots.Make(9);
            stage = Theme.Text("", 13.5, Theme.Text2Brush);
            StackPanel stageRow = new StackPanel();
            stageRow.Orientation = Orientation.Horizontal;
            stageRow.Children.Add(stageDot);
            stageRow.Children.Add(stage);

            linkDot = Dots.Make(9);
            link = Theme.Text("", 13.5, Theme.Text2Brush);
            StackPanel linkRow = new StackPanel();
            linkRow.Orientation = Orientation.Horizontal;
            linkRow.Children.Add(linkDot);
            linkRow.Children.Add(link);

            speed = Theme.Text("", 12.5, Theme.DimBrush);
            speed.HorizontalAlignment = HorizontalAlignment.Left;
            dolphin = Theme.Text(UiTexts.DolphinDiffers, 12.5, Theme.FairBrush);
            dolphin.HorizontalAlignment = HorizontalAlignment.Right;
            Grid extra = new Grid();
            extra.Children.Add(speed);
            extra.Children.Add(dolphin);

            details = new Grid();
            details.RowDefinitions.Add(MakeRow(34));
            details.RowDefinitions.Add(MakeRow(20));
            details.RowDefinitions.Add(MakeRow(20));
            details.RowDefinitions.Add(MakeRow(20));
            Grid.SetRow(name, 0);
            Grid.SetRow(stageRow, 1);
            Grid.SetRow(linkRow, 2);
            Grid.SetRow(extra, 3);
            details.Children.Add(name);
            details.Children.Add(stageRow);
            details.Children.Add(linkRow);
            details.Children.Add(extra);

            Grid grid = new Grid();
            ColumnDefinition railColumn = new ColumnDefinition();
            railColumn.Width = new GridLength(46);
            ColumnDefinition wide = new ColumnDefinition();
            wide.Width = new GridLength(1, GridUnitType.Star);
            grid.ColumnDefinitions.Add(railColumn);
            grid.ColumnDefinitions.Add(wide);
            Grid.SetColumn(rail, 0);
            Grid.SetColumn(details, 1);
            grid.Children.Add(rail);
            grid.Children.Add(details);
            Child = grid;

            PlayerCard empty = new PlayerCard();
            empty.Slot = slot;
            Set(empty);
        }

        public string NameText { get { return name.Text; } }
        public string StageText { get { return stage.Text; } }
        public string LinkText { get { return link.Text; } }
        public TextBlock NameBlock { get { return name; } }

        public void Set(PlayerCard card)
        {
            if (!card.Present)
            {
                Opacity = 0.55;
                BorderBrush = Theme.LineBrush;
                Theme.FitName(name, UiTexts.OpenSeat, NameWidth, 17, 13);
                name.Foreground = Theme.DimBrush;
                name.FontWeight = FontWeights.Normal;
                badge.Foreground = Theme.DimBrush;
                hostTag.Visibility = Visibility.Collapsed;
                youTag.Visibility = Visibility.Collapsed;
                stage.Text = "";
                link.Text = "";
                speed.Text = "";
                stageDot.Visibility = Visibility.Hidden;
                linkDot.Visibility = Visibility.Hidden;
                dolphin.Visibility = Visibility.Collapsed;
                return;
            }

            Opacity = 1.0;
            BorderBrush = card.IsMe ? Theme.AccentBrush : Theme.LineBrush;
            name.FontWeight = FontWeights.SemiBold;
            name.Foreground = Theme.TextBrush;
            Theme.FitName(name, card.Name, NameWidth, 19, 13);
            badge.Foreground = Theme.TextBrush;
            hostTag.Visibility = card.IsHost ? Visibility.Visible : Visibility.Collapsed;
            youTag.Visibility = card.IsMe ? Visibility.Visible : Visibility.Collapsed;
            stage.Text = card.StageText;
            stageDot.Fill = Theme.ToneBrush(card.StageTone);
            stageDot.Visibility = Visibility.Visible;
            link.Text = card.LinkText;
            link.Foreground = card.LinkTone == Tone.Poor ? Theme.PoorBrush : Theme.Text2Brush;
            linkDot.Fill = Theme.ToneBrush(card.LinkTone);
            linkDot.Visibility = Visibility.Visible;
            speed.Text = card.SpeedText;
            speed.Foreground = Theme.ToneBrush(card.SpeedTone);
            dolphin.Visibility = card.DolphinDiffers ? Visibility.Visible : Visibility.Collapsed;
        }

        private static TextBlock MakeTag(string text, Brush brush)
        {
            TextBlock tag = Theme.Caption(text);
            tag.FontSize = 10.5;
            tag.Foreground = brush;
            tag.HorizontalAlignment = HorizontalAlignment.Left;
            tag.Margin = new Thickness(1, 1, 0, 0);
            return tag;
        }

        private static RowDefinition MakeRow(double pixels)
        {
            RowDefinition row = new RowDefinition();
            row.Height = new GridLength(pixels);
            return row;
        }
    }

    /// <summary>
    /// The lobby: the room code with Copy code / Copy invite, eight player cards, what the
    /// connections look like against what the game tolerates, and - for the host - Start with the
    /// reason it is blocked right beside it.
    /// </summary>
    internal sealed class LobbyPage : UiPage
    {
        private readonly TextBlock subtitle;
        private readonly TextBlock codeText;
        private readonly TextBlock codeNote;
        private readonly NavButton copyCode;
        private readonly NavButton copyInvite;
        private readonly PlayerCardView[] cards = new PlayerCardView[Proto.MaxPlayers];
        private readonly Ellipse linkDot;
        private readonly TextBlock linkHeadline;
        private readonly TextBlock limitText;
        private readonly TextBlock guideText;
        private readonly NavButton start;
        private readonly TextBlock whyText;
        private readonly NavButton delayButton;
        private readonly NavToggle autoToggle;
        private readonly NavToggle dolphinToggle;
        private readonly NavButton restart;
        private readonly NavButton leave;
        private readonly TextBlock controllerNote;
        private const double LinkHeadlineWidth = 630;
        private LobbySummary summary = new LobbySummary();

        public LobbyPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(12));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(12));
            RowDefinitions.Add(Row(128));
            RowDefinitions.Add(Row(12));
            RowDefinitions.Add(Row(60));
            RowDefinitions.Add(Row(10));
            RowDefinitions.Add(Row(46));
            RowDefinitions.Add(RowStar());

            // ---- top: title on the left, room code on the right ---------------------------------------
            TextBlock title;
            StackPanel head = BuildHeader(UiTexts.LobbyTitle, "", out title, out subtitle);
            codeText = new TextBlock();
            codeText.FontFamily = Theme.CodeFont;
            codeText.FontSize = 40;
            codeText.FontWeight = FontWeights.Bold;
            codeText.Foreground = Theme.AccentBrush;
            codeText.VerticalAlignment = VerticalAlignment.Center;
            codeNote = Theme.Wrapped("", 14, Theme.Text2Brush);
            codeNote.MaxWidth = 300;
            codeNote.VerticalAlignment = VerticalAlignment.Center;
            copyCode = Nav(new NavButton(ButtonKind.Quiet, UiTexts.CopyCode));
            copyCode.Width = 136;
            copyCode.Margin = new Thickness(16, 0, 0, 0);
            copyCode.CentreLabel();
            copyCode.Clicked += CopyCode;
            copyInvite = Nav(new NavButton(ButtonKind.Quiet, UiTexts.CopyInvite));
            copyInvite.Width = 136;
            copyInvite.Margin = new Thickness(10, 0, 0, 0);
            copyInvite.CentreLabel();
            copyInvite.Clicked += CopyInvite;
            StackPanel codeRow = new StackPanel();
            codeRow.Orientation = Orientation.Horizontal;
            codeRow.HorizontalAlignment = HorizontalAlignment.Right;
            codeRow.Children.Add(codeText);
            codeRow.Children.Add(codeNote);
            codeRow.Children.Add(copyCode);
            codeRow.Children.Add(copyInvite);
            TextBlock codeCaption = Theme.Caption(UiTexts.RoomCodeLabel);
            codeCaption.HorizontalAlignment = HorizontalAlignment.Right;
            codeCaption.Margin = new Thickness(0, 4, 0, 2);
            StackPanel codeSide = new StackPanel();
            codeSide.VerticalAlignment = VerticalAlignment.Top;
            codeSide.Children.Add(codeCaption);
            codeSide.Children.Add(codeRow);
            Grid top = new Grid();
            top.ColumnDefinitions.Add(ColStar());
            top.ColumnDefinitions.Add(ColAuto());
            Place(top, head, 0, 0);
            Place(top, codeSide, 0, 1);
            Place(this, top, 0, 0);

            // ---- eight cards, four by two ---------------------------------------------------------------
            Grid cardGrid = new Grid();
            for (int c = 0; c < 4; c++)
            {
                if (c > 0) cardGrid.ColumnDefinitions.Add(Col(12));
                cardGrid.ColumnDefinitions.Add(ColStar());
            }
            cardGrid.RowDefinitions.Add(RowAuto());
            cardGrid.RowDefinitions.Add(Row(10));
            cardGrid.RowDefinitions.Add(RowAuto());
            for (int slot = 0; slot < cards.Length; slot++)
            {
                cards[slot] = new PlayerCardView(slot);
                Place(cardGrid, cards[slot], (slot / 4) * 2, (slot % 4) * 2);
            }
            Place(this, cardGrid, 2, 0);

            // ---- connections and "your game" --------------------------------------------------------------
            linkDot = Dots.Make(12);
            linkHeadline = Theme.Strong("", 16, Theme.TextBrush);
            linkHeadline.HorizontalAlignment = HorizontalAlignment.Left;
            linkHeadline.VerticalAlignment = VerticalAlignment.Center;
            linkDot.VerticalAlignment = VerticalAlignment.Center;
            DockPanel linkRow = new DockPanel();
            linkRow.Margin = new Thickness(0, 4, 0, 3);
            DockPanel.SetDock(linkDot, Dock.Left);
            linkRow.Children.Add(linkDot);
            linkRow.Children.Add(linkHeadline);
            limitText = Theme.Wrapped("", 14, Theme.Text2Brush);
            StackPanel links = new StackPanel();
            links.Children.Add(Theme.Caption(UiTexts.LinksTitle));
            links.Children.Add(linkRow);
            links.Children.Add(limitText);

            guideText = Theme.Wrapped("", 14.5, Theme.TextBrush);
            guideText.Margin = new Thickness(0, 6, 0, 0);
            StackPanel game = new StackPanel();
            game.Children.Add(Theme.Caption(UiTexts.YourGameTitle));
            game.Children.Add(guideText);

            Grid strip = new Grid();
            strip.ColumnDefinitions.Add(ColStar());
            strip.ColumnDefinitions.Add(Col(28));
            strip.ColumnDefinitions.Add(Col(430));
            Place(strip, links, 0, 0);
            Place(strip, game, 0, 2);
            Border stripPanel = Theme.Panel(strip);
            stripPanel.Padding = new Thickness(18, 10, 18, 10);
            Place(this, stripPanel, 4, 0);

            // ---- start (host) / waiting (guest) -----------------------------------------------------------
            start = Nav(new NavButton(ButtonKind.Primary, UiTexts.StartRace));
            start.CentreLabel();
            start.Clicked += delegate { Services.Controller.StartMatch(); };
            whyText = Theme.Wrapped("", 16, Theme.TextBrush);
            whyText.VerticalAlignment = VerticalAlignment.Center;
            Grid startRow = new Grid();
            startRow.ColumnDefinitions.Add(ColAuto());
            startRow.ColumnDefinitions.Add(ColStar());
            start.Width = 300;
            start.Margin = new Thickness(0, 0, 18, 0);
            Place(startRow, start, 0, 0);
            Place(startRow, whyText, 0, 1);
            Place(this, startRow, 6, 0);

            // ---- host settings, restart, leave ------------------------------------------------------------
            delayButton = Nav(new NavButton(ButtonKind.Quiet, UiTexts.ButtonDelay));
            autoToggle = Nav(new NavToggle(ButtonKind.Quiet, UiTexts.ToggleAuto, null, false));
            dolphinToggle = Nav(new NavToggle(ButtonKind.Quiet, UiTexts.ToggleSameDolphin, null, false));
            delayButton.Width = 212;
            autoToggle.Width = 176;
            dolphinToggle.Width = 236;
            delayButton.Clicked += NextDelay;
            autoToggle.Toggled += delegate(bool on) { ChangeSettings(); };
            dolphinToggle.Toggled += delegate(bool on) { ChangeSettings(); };
            restart = Nav(new NavButton(ButtonKind.Quiet, UiTexts.RestartGame));
            restart.Width = 170;
            restart.CentreLabel();
            restart.Clicked += delegate { Services.Controller.RestartGame(); };
            leave = Nav(new NavButton(ButtonKind.Danger, UiTexts.LeaveRoom));
            leave.Width = 170;
            leave.Height = 44;
            leave.CentreLabel();
            leave.Clicked += AskLeave;
            Grid bottom = new Grid();
            bottom.ColumnDefinitions.Add(ColAuto());
            bottom.ColumnDefinitions.Add(Col(10));
            bottom.ColumnDefinitions.Add(ColAuto());
            bottom.ColumnDefinitions.Add(Col(10));
            bottom.ColumnDefinitions.Add(ColAuto());
            bottom.ColumnDefinitions.Add(ColStar());
            bottom.ColumnDefinitions.Add(ColAuto());
            bottom.ColumnDefinitions.Add(Col(10));
            bottom.ColumnDefinitions.Add(ColAuto());
            Place(bottom, delayButton, 0, 0);
            Place(bottom, autoToggle, 0, 2);
            Place(bottom, dolphinToggle, 0, 4);
            Place(bottom, restart, 0, 6);
            Place(bottom, leave, 0, 8);
            Place(this, bottom, 8, 0);

            // One line right under "Restart game", which is the next step it asks for.
            controllerNote = Theme.Wrapped("", 14, Theme.FairBrush);
            controllerNote.Margin = new Thickness(4, 7, 4, 0);
            Place(this, controllerNote, 9, 0);

            Scope.SetDefault(copyCode);
        }

        public override PageId Id { get { return PageId.Lobby; } }
        public NavButton StartButton { get { return start; } }
        public NavButton CopyCodeButton { get { return copyCode; } }
        public NavButton CopyInviteButton { get { return copyInvite; } }
        public NavButton LeaveButton { get { return leave; } }
        public NavButton RestartButton { get { return restart; } }
        public NavButton DelayButton { get { return delayButton; } }
        public NavToggle AutoToggle { get { return autoToggle; } }
        public PlayerCardView[] Cards { get { return cards; } }
        public string WhyText { get { return whyText.Text; } }
        public string LimitText { get { return limitText.Text; } }
        public string LinkHeadline { get { return linkHeadline.Text; } }
        public string CodeShown { get { return codeText.Text; } }
        public LobbySummary Summary { get { return summary; } }

        public override void OnStatus(AppStatus status)
        {
            if (status == null || status.Room == null) return;
            RoomSnapshot room = status.Room;
            summary = LobbyView.Build(room, status.MySlot, status.Game);
            for (int i = 0; i < cards.Length; i++) cards[i].Set(summary.Cards[i]);
            subtitle.Text = UiTexts.RoomOf(summary.HostName, summary.Players, Proto.MaxPlayers);

            // Room code: the host has it in the status; guests see the one in the snapshot.
            string code = CurrentCode(status);
            bool hasCode = !string.IsNullOrEmpty(code);
            codeText.Text = hasCode ? code : "";
            codeText.Visibility = hasCode ? Visibility.Visible : Visibility.Collapsed;
            codeNote.Text = status.IsHost ? UiTexts.NoRoomCodeHost : UiTexts.NoRoomCodeGuest;
            codeNote.Visibility = hasCode ? Visibility.Collapsed : Visibility.Visible;
            copyCode.Visibility = hasCode ? Visibility.Visible : Visibility.Collapsed;
            copyInvite.Visibility = status.IsHost && !string.IsNullOrEmpty(status.Invite) ? Visibility.Visible : Visibility.Collapsed;

            linkDot.Fill = Theme.ToneBrush(summary.LinkTone);
            // Two names of twenty wide letters must still be readable: shrink before anything is cut.
            Theme.FitName(linkHeadline, summary.LinkHeadline, LinkHeadlineWidth, 16, 12);
            limitText.Text = summary.LimitText;
            limitText.Foreground = summary.LimitExceeded ? Theme.PoorBrush : Theme.Text2Brush;
            guideText.Text = LobbyView.Guide(status);
            controllerNote.Text = Shell.ControllerNote;
            controllerNote.Visibility = controllerNote.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

            if (status.IsHost)
            {
                start.Visibility = Visibility.Visible;
                start.Enabled = status.WhyNotStart == null;
                // The room may allow a start while it still names somebody who is not ready.
                bool without = status.WhyNotStart == null && !string.IsNullOrEmpty(room.WhyNotStart);
                whyText.Text = without ? UiTexts.StartWithout(room.WhyNotStart) : (status.WhyNotStart ?? UiTexts.ReadyToStart);
                whyText.Foreground = without ? Theme.FairBrush : (status.WhyNotStart == null ? Theme.GoodBrush : Theme.TextBrush);
            }
            else
            {
                start.Visibility = Visibility.Collapsed;
                string why = room.WhyNotStart;
                whyText.Text = string.IsNullOrEmpty(why) ? UiTexts.GuestWaiting : UiTexts.HostWaitingOn(why);
                whyText.Foreground = Theme.TextBrush;
            }

            Visibility hostOnly = status.IsHost ? Visibility.Visible : Visibility.Collapsed;
            delayButton.Visibility = hostOnly;
            autoToggle.Visibility = hostOnly;
            dolphinToggle.Visibility = hostOnly;
            RoomSettings settings = room.Settings ?? new RoomSettings();
            delayButton.ValueText = UiTexts.DelayName(settings.InputDelayFrames);
            autoToggle.IsOn = settings.AutoStart;
            dolphinToggle.IsOn = settings.RequireSameDolphin;
            leave.Text = status.IsHost ? UiTexts.CloseRoom : UiTexts.LeaveRoom;
            Scope.EnsureValid();
        }

        public override bool OnNav(NavKey key)
        {
            if (key == NavKey.Extra1)
            {
                CopyCode();
                return true;
            }
            if (key == NavKey.Extra2)
            {
                CopyInvite();
                return true;
            }
            return base.OnNav(key);
        }

        public override bool OnEdit(EditKey key)
        {
            if (key != EditKey.Copy) return false;
            CopyCode();
            return true;
        }

        public override bool OnBack()
        {
            AskLeave();
            return true;
        }

        public override void GetHints(List<HintItem> hints)
        {
            base.GetHints(hints);
            AppStatus status = Shell.Status;
            if (status != null && !string.IsNullOrEmpty(CurrentCode(status)))
            {
                hints.Add(new HintItem(NavKey.Extra1, UiTexts.HintCopyCode, UiTexts.KeyCtrlC));
            }
            if (status != null && status.IsHost && !string.IsNullOrEmpty(status.Invite))
            {
                hints.Add(new HintItem(NavKey.Extra2, UiTexts.HintCopyInvite, HintItem.ControllerOnly));
            }
            hints.Add(new HintItem(NavKey.Back, status != null && status.IsHost ? UiTexts.CloseRoom : UiTexts.LeaveRoom));
        }

        private static string CurrentCode(AppStatus status)
        {
            if (!string.IsNullOrEmpty(status.RoomCode)) return status.RoomCode;
            return status.Room == null ? "" : (status.Room.Code ?? "");
        }

        private void CopyCode()
        {
            AppStatus status = Shell.Status;
            if (status == null) return;
            string code = CurrentCode(status);
            if (string.IsNullOrEmpty(code)) return;
            bool ok = Services.Clipboard != null && Services.Clipboard.SetText(code);
            Shell.Toast(ok ? UiMessageKind.Info : UiMessageKind.Warning, ok ? UiTexts.CodeCopied : UiTexts.CopyFailed);
        }

        private void CopyInvite()
        {
            AppStatus status = Shell.Status;
            if (status == null || !status.IsHost || string.IsNullOrEmpty(status.Invite)) return;
            bool ok = Services.Clipboard != null && Services.Clipboard.SetText(status.Invite);
            Shell.Toast(ok ? UiMessageKind.Info : UiMessageKind.Warning, ok ? UiTexts.InviteCopied : UiTexts.CopyFailed);
        }

        private void ChangeSettings()
        {
            AppStatus status = Shell.Status;
            if (status == null || !status.IsHost || status.Room == null) return;
            RoomSettings settings = (status.Room.Settings ?? new RoomSettings()).Clone();
            settings.AutoStart = autoToggle.IsOn;
            settings.RequireSameDolphin = dolphinToggle.IsOn;
            Services.Controller.SetRoomSettings(settings);
        }

        /// <summary>Short, normal, long, short... Everybody's game starts again with the new delay.</summary>
        private void NextDelay()
        {
            AppStatus status = Shell.Status;
            if (status == null || !status.IsHost || status.Room == null) return;
            RoomSettings settings = (status.Room.Settings ?? new RoomSettings()).Clone();
            settings.InputDelayFrames = settings.InputDelayFrames >= Proto.MaxInputDelay ? Proto.MinInputDelay : settings.InputDelayFrames + 1;
            Services.Controller.SetRoomSettings(settings);
            Shell.Toast(UiMessageKind.Info, UiTexts.DelayChanged(settings.InputDelayFrames));
        }

        private void AskLeave()
        {
            RoomActions.AskLeave(Services, Shell);
        }
    }

    /// <summary>Leaving or closing a room always asks first.</summary>
    internal static class RoomActions
    {
        public static void AskLeave(UiServices services, IShellHost shell)
        {
            AppStatus status = shell.Status;
            bool host = status != null && status.IsHost;
            shell.Confirm(
                host ? UiTexts.ConfirmCloseTitle : UiTexts.ConfirmLeaveTitle,
                host ? UiTexts.ConfirmCloseText : UiTexts.ConfirmLeaveText,
                host ? UiTexts.ConfirmCloseYes : UiTexts.ConfirmLeaveYes,
                UiTexts.Stay,
                true,
                delegate { services.Controller.LeaveRoom(); });
        }
    }

    /// <summary>
    /// While a match runs: who is linking or racing, how fast each game runs, what happened (who
    /// dropped and why), and the way back to the lobby.
    /// </summary>
    internal sealed class InGamePage : UiPage
    {
        private const int MaxHistoryLines = 4;
        private const double RowNameWidth = 290;

        private readonly TextBlock title;
        private readonly TextBlock subtitle;
        private readonly Grid[] rows = new Grid[Proto.MaxPlayers];
        private readonly TextBlock[] rowBadge = new TextBlock[Proto.MaxPlayers];
        private readonly TextBlock[] rowName = new TextBlock[Proto.MaxPlayers];
        private readonly Ellipse[] rowDot = new Ellipse[Proto.MaxPlayers];
        private readonly TextBlock[] rowStage = new TextBlock[Proto.MaxPlayers];
        private readonly TextBlock[] rowSpeed = new TextBlock[Proto.MaxPlayers];
        private readonly Ellipse linkDot;
        private readonly TextBlock linkLine;
        private readonly StackPanel historyPanel = new StackPanel();
        private readonly TextBlock note;
        private readonly TextBlock guide;
        private readonly TextBlock tip;
        private readonly NavButton backToLobby;
        private readonly NavButton restart;
        private readonly NavButton leave;
        private int shownHistory = -1;
        private long shownHistoryStamp = -1;

        public InGamePage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(16));
            RowDefinitions.Add(RowStar());
            RowDefinitions.Add(Row(12));
            RowDefinitions.Add(Row(56));

            Place(this, BuildHeader("", "", out title, out subtitle), 0, 0);

            // ---- players ---------------------------------------------------------------------------------
            StackPanel list = new StackPanel();
            list.Children.Add(Theme.Caption(UiTexts.PlayersTitle));
            for (int i = 0; i < rows.Length; i++)
            {
                TextBlock badge = Theme.Heading(UiTexts.SlotBadge(i), 15, Theme.TextBrush);
                badge.FontStyle = FontStyles.Normal;
                badge.VerticalAlignment = VerticalAlignment.Center;
                TextBlock name = Theme.Strong("", 18, Theme.TextBrush);
                name.HorizontalAlignment = HorizontalAlignment.Left;
                name.VerticalAlignment = VerticalAlignment.Center;
                Ellipse dot = Dots.Make(10);
                TextBlock stage = Theme.Text("", 15, Theme.Text2Brush);
                StackPanel stageRow = new StackPanel();
                stageRow.Orientation = Orientation.Horizontal;
                stageRow.Children.Add(dot);
                stageRow.Children.Add(stage);
                TextBlock speed = Theme.Text("", 15, Theme.DimBrush);
                speed.HorizontalAlignment = HorizontalAlignment.Right;
                speed.VerticalAlignment = VerticalAlignment.Center;
                stageRow.VerticalAlignment = VerticalAlignment.Center;

                Grid row = new Grid();
                row.Height = 36;
                row.ColumnDefinitions.Add(Col(44));
                row.ColumnDefinitions.Add(Col(RowNameWidth + 10));
                row.ColumnDefinitions.Add(ColStar());
                row.ColumnDefinitions.Add(Col(96));
                Place(row, badge, 0, 0);
                Place(row, name, 0, 1);
                Place(row, stageRow, 0, 2);
                Place(row, speed, 0, 3);
                rows[i] = row;
                rowBadge[i] = badge;
                rowName[i] = name;
                rowDot[i] = dot;
                rowStage[i] = stage;
                rowSpeed[i] = speed;
                list.Children.Add(row);
            }
            Border listPanel = Theme.Panel(list);
            listPanel.VerticalAlignment = VerticalAlignment.Top;

            linkDot = Dots.Make(11);
            linkLine = Theme.Strong("", 15, Theme.TextBrush);
            DockPanel linkRow = new DockPanel();
            linkRow.Margin = new Thickness(4, 12, 0, 0);
            DockPanel.SetDock(linkDot, Dock.Left);
            linkRow.Children.Add(linkDot);
            linkRow.Children.Add(linkLine);
            TextBlock slowPc = Theme.Wrapped(UiTexts.SlowPcNote, 14, Theme.DimBrush);
            slowPc.Margin = new Thickness(4, 4, 0, 0);
            tip = Theme.Wrapped(UiTexts.TipScreenDivision, 14, Theme.Text2Brush);
            tip.Margin = new Thickness(4, 10, 0, 0);
            StackPanel left = new StackPanel();
            left.Children.Add(listPanel);
            left.Children.Add(linkRow);
            left.Children.Add(slowPc);
            left.Children.Add(tip);

            // ---- what happened ---------------------------------------------------------------------------
            guide = Theme.Wrapped("", 15, Theme.TextBrush);
            guide.Margin = new Thickness(0, 6, 0, 12);
            note = Theme.Wrapped("", 14, Theme.Text2Brush);
            note.Margin = new Thickness(0, 10, 0, 0);
            TextBlock drop = Theme.Wrapped(UiTexts.DropNote, 13.5, Theme.DimBrush);
            drop.Margin = new Thickness(0, 8, 0, 0);
            StackPanel right = new StackPanel();
            right.Children.Add(Theme.Caption(UiTexts.YourGameTitle));
            right.Children.Add(guide);
            right.Children.Add(Theme.Caption(UiTexts.WhatHappened));
            right.Children.Add(historyPanel);
            right.Children.Add(note);
            right.Children.Add(drop);
            Border rightPanel = Theme.Panel(right);
            rightPanel.VerticalAlignment = VerticalAlignment.Top;

            Grid body = new Grid();
            body.ColumnDefinitions.Add(Col(690));
            body.ColumnDefinitions.Add(Col(24));
            body.ColumnDefinitions.Add(ColStar());
            Place(body, left, 0, 0);
            Place(body, rightPanel, 0, 2);
            Place(this, body, 2, 0);

            // ---- actions ---------------------------------------------------------------------------------
            backToLobby = Nav(new NavButton(ButtonKind.Primary, UiTexts.BackToLobby));
            backToLobby.Width = 300;
            backToLobby.Height = 56;
            backToLobby.CentreLabel();
            backToLobby.Margin = new Thickness(0, 0, 14, 0);
            backToLobby.Clicked += AskBackToLobby;
            restart = Nav(new NavButton(ButtonKind.Normal, UiTexts.RestartGame));
            restart.Width = 220;
            restart.CentreLabel();
            restart.Margin = new Thickness(0, 0, 14, 0);
            restart.Clicked += AskRestart;
            leave = Nav(new NavButton(ButtonKind.Danger, UiTexts.LeaveRoom));
            leave.Width = 220;
            leave.CentreLabel();
            leave.Clicked += delegate { RoomActions.AskLeave(Services, Shell); };
            StackPanel buttons = new StackPanel();
            buttons.Orientation = Orientation.Horizontal;
            buttons.Children.Add(backToLobby);
            buttons.Children.Add(restart);
            buttons.Children.Add(leave);
            Place(this, buttons, 4, 0);

            Scope.SetDefault(restart);
        }

        public override PageId Id { get { return PageId.InGame; } }
        public NavButton BackToLobbyButton { get { return backToLobby; } }
        public NavButton RestartGameButton { get { return restart; } }
        public NavButton LeaveButton { get { return leave; } }
        public string TitleText { get { return title.Text; } }
        public int HistoryLinesShown { get { return historyPanel.Children.Count; } }

        public string RowText(int slot)
        {
            if (rows[slot].Visibility != Visibility.Visible) return null;
            return rowName[slot].Text + " | " + rowStage[slot].Text + " | " + rowSpeed[slot].Text;
        }

        public override void OnEnter()
        {
            shownHistory = -1;
            ShowHistory();
        }

        public override void OnStatus(AppStatus status)
        {
            if (status == null || status.Room == null) return;
            RoomSnapshot room = status.Room;
            bool racing = room.Phase == RoomPhase.Racing;
            title.Text = racing ? UiTexts.RacingTitle : UiTexts.LinkingTitle;
            subtitle.Text = racing ? UiTexts.RacingSub : UiTexts.LinkingSub;

            LobbySummary summary = LobbyView.Build(room, status.MySlot, status.Game);
            for (int i = 0; i < rows.Length; i++)
            {
                PlayerCard card = summary.Cards[i];
                rows[i].Visibility = card.Present ? Visibility.Visible : Visibility.Collapsed;
                if (!card.Present) continue;
                Theme.FitName(rowName[i], card.Name, RowNameWidth, 18, 12);
                rowName[i].Foreground = card.IsMe ? Theme.AccentBrush : Theme.TextBrush;
                rowBadge[i].Foreground = card.IsHost ? Theme.AccentBrush : Theme.Text2Brush;
                rowDot[i].Fill = Theme.ToneBrush(card.StageTone);
                rowStage[i].Text = card.StageText;
                rowSpeed[i].Text = card.SpeedText;
                rowSpeed[i].Foreground = Theme.ToneBrush(card.SpeedTone);
            }
            linkDot.Fill = Theme.ToneBrush(summary.LinkTone);
            linkLine.Text = summary.LinkHeadline;
            // The game splits the screen for 2 to 4 players unless told otherwise; with 5 to 8 it does not.
            tip.Visibility = summary.Players >= 2 && summary.Players <= 4 ? Visibility.Visible : Visibility.Collapsed;

            guide.Text = LobbyView.Guide(status);
            note.Text = status.IsHost ? UiTexts.NoteHost : UiTexts.NoteGuest;
            backToLobby.Visibility = status.IsHost ? Visibility.Visible : Visibility.Collapsed;
            leave.Text = status.IsHost ? UiTexts.CloseRoom : UiTexts.LeaveRoom;
            ShowHistory();
            Scope.EnsureValid();
        }

        public override void OnMessage(UiMessage message)
        {
            ShowHistory();
        }

        public override bool OnBack()
        {
            // B does nothing here on purpose: leaving a running match must be a deliberate choice.
            return true;
        }

        /// <summary>Both of these end the race for someone, so both ask first.</summary>
        private void AskBackToLobby()
        {
            Shell.Confirm(UiTexts.ConfirmLobbyTitle, UiTexts.ConfirmLobbyText, UiTexts.ConfirmLobbyYes, UiTexts.KeepRacing, true,
                delegate { Services.Controller.ReturnToLobby(); });
        }

        private void AskRestart()
        {
            AppStatus status = Shell.Status;
            bool gone = status != null && (status.Game == GameProcessState.NotRunning || status.Game == GameProcessState.ExitedUnexpectedly);
            if (gone)
            {
                // Nothing to lose: the game is not running.
                Services.Controller.RestartGame();
                return;
            }
            Shell.Confirm(UiTexts.ConfirmRestartTitle, UiTexts.ConfirmRestartText, UiTexts.ConfirmRestartYes, UiTexts.KeepRacing, true,
                delegate { Services.Controller.RestartGame(); });
        }

        private void ShowHistory()
        {
            IList<HistoryEntry> history = Shell.History;
            long stamp = history.Count == 0 ? 0 : history[history.Count - 1].AtMs;
            if (history.Count == shownHistory && stamp == shownHistoryStamp) return;
            shownHistory = history.Count;
            shownHistoryStamp = stamp;
            historyPanel.Children.Clear();
            if (history.Count == 0)
            {
                TextBlock nothing = Theme.Text(UiTexts.NothingYet, 14, Theme.DimBrush);
                nothing.Margin = new Thickness(0, 6, 0, 0);
                historyPanel.Children.Add(nothing);
                return;
            }
            // Newest first.
            for (int i = history.Count - 1; i >= 0 && historyPanel.Children.Count < MaxHistoryLines; i--)
            {
                HistoryEntry entry = history[i];
                Ellipse dot = Dots.Make(9);
                dot.VerticalAlignment = VerticalAlignment.Top;
                dot.Margin = new Thickness(0, 6, 8, 0);
                dot.Fill = entry.Kind == UiMessageKind.Error ? Theme.PoorBrush
                    : (entry.Kind == UiMessageKind.Warning ? Theme.FairBrush : Theme.GoodBrush);
                TextBlock words = Theme.Wrapped(entry.Text, 14.5, Theme.TextBrush);
                DockPanel line = new DockPanel();
                line.Margin = new Thickness(0, 6, 0, 0);
                DockPanel.SetDock(dot, Dock.Left);
                line.Children.Add(dot);
                line.Children.Add(words);
                historyPanel.Children.Add(line);
            }
        }
    }
}
