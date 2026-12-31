using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ddo.Ui
{
    /// <summary>
    /// Join a Room: twelve boxes in three groups, an on-screen grid of the 32 code characters for a
    /// controller, typing on a keyboard, Ctrl+V for a code or a long invite, and the rooms found on
    /// the home network. The join starts by itself when the twelfth character goes in.
    /// </summary>
    internal sealed class JoinPage : UiPage
    {
        private const int MaxLanRooms = 3;

        private readonly CodeEntryModel model = new CodeEntryModel();
        private readonly CodeBoxes boxes = new CodeBoxes();
        private readonly TextBlock statusLine;
        private readonly List<NavButton> keys = new List<NavButton>();
        private readonly NavButton delete;
        private readonly NavButton paste;
        private readonly NavButton clear;
        private readonly NavButton joinNow;
        private readonly NavButton back;
        private readonly NavButton[] lanButtons = new NavButton[MaxLanRooms];
        private readonly NavButton lanAgain;
        private readonly TextBlock lanStatus;
        private readonly List<LanRoomEntry> lanRooms = new List<LanRoomEntry>();
        private string error;
        private bool codeError;
        private bool errorArrivedWhileAway;
        private bool entered;
        private long lanSearchEndsAt;
        private bool lanSearching;

        public JoinPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(18));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(Row(40));
            RowDefinitions.Add(Row(8));
            RowDefinitions.Add(RowAuto());
            RowDefinitions.Add(RowStar());
            RowDefinitions.Add(RowAuto());

            TextBlock title;
            TextBlock sub;
            Place(this, BuildHeader(UiTexts.JoinTitle, UiTexts.JoinSub, out title, out sub), 0, 0);

            boxes.BoxClicked += delegate(int index) { model.SetCursor(index); };
            Place(this, boxes, 2, 0);

            statusLine = Theme.Text("", 17, Theme.Text2Brush);
            statusLine.HorizontalAlignment = HorizontalAlignment.Center;
            statusLine.TextWrapping = TextWrapping.Wrap;
            statusLine.TextAlignment = TextAlignment.Center;
            Place(this, statusLine, 3, 0);

            // ---- the character grid (4 rows of 8) and its actions ------------------------------------
            UniformGrid grid = new UniformGrid();
            grid.Rows = 4;
            grid.Columns = 8;
            for (int i = 0; i < Base32.Alphabet.Length; i++)
            {
                char c = Base32.Alphabet[i];
                NavButton key = Nav(new NavButton(ButtonKind.Key, c.ToString()));
                key.Margin = new Thickness(3);
                key.Clicked += delegate { model.Type(c); };
                keys.Add(key);
                grid.Children.Add(key);
            }

            delete = Nav(new NavButton(ButtonKind.Quiet, UiTexts.KeyDelete));
            paste = Nav(new NavButton(ButtonKind.Quiet, UiTexts.KeyPaste));
            clear = Nav(new NavButton(ButtonKind.Quiet, UiTexts.KeyClear));
            joinNow = Nav(new NavButton(ButtonKind.Primary, UiTexts.JoinNow));
            joinNow.Height = 50;
            delete.CentreLabel();
            paste.CentreLabel();
            clear.CentreLabel();
            joinNow.CentreLabel();
            delete.Clicked += delegate { model.Backspace(); };
            paste.Clicked += PasteFromClipboard;
            clear.Clicked += delegate { model.Clear(); };
            joinNow.Clicked += JoinPressed;
            StackPanel actions = new StackPanel();
            actions.Width = 150;
            actions.Margin = new Thickness(14, 3, 0, 0);
            delete.Margin = new Thickness(0, 0, 0, 10);
            paste.Margin = new Thickness(0, 0, 0, 10);
            clear.Margin = new Thickness(0, 0, 0, 10);
            actions.Children.Add(delete);
            actions.Children.Add(paste);
            actions.Children.Add(clear);
            actions.Children.Add(joinNow);

            // ---- rooms on the home network -----------------------------------------------------------
            StackPanel lan = new StackPanel();
            lan.Children.Add(Theme.Caption(UiTexts.LanTitle));
            lanStatus = Theme.Wrapped("", 14, Theme.Text2Brush);
            lanStatus.Margin = new Thickness(0, 6, 0, 8);
            lan.Children.Add(lanStatus);
            for (int i = 0; i < MaxLanRooms; i++)
            {
                NavButton room = Nav(new NavButton(ButtonKind.Quiet, ""));
                room.Margin = new Thickness(0, 0, 0, 8);
                room.Visibility = Visibility.Collapsed;
                int index = i;
                room.Clicked += delegate { JoinLan(index); };
                lanButtons[i] = room;
                lan.Children.Add(room);
            }
            lanAgain = Nav(new NavButton(ButtonKind.Quiet, UiTexts.LanSearchAgain));
            lanAgain.Width = 160;
            lanAgain.HorizontalAlignment = HorizontalAlignment.Left;
            lanAgain.CentreLabel();
            lanAgain.Clicked += StartLanSearch;
            lan.Children.Add(lanAgain);
            Border lanPanel = Theme.Panel(lan);
            lanPanel.VerticalAlignment = VerticalAlignment.Top;
            lanPanel.Margin = new Thickness(0, 3, 0, 0);

            Grid main = new Grid();
            main.ColumnDefinitions.Add(ColAuto());
            main.ColumnDefinitions.Add(ColAuto());
            main.ColumnDefinitions.Add(Col(30));
            main.ColumnDefinitions.Add(ColStar());
            Place(main, grid, 0, 0);
            Place(main, actions, 0, 1);
            Place(main, lanPanel, 0, 3);
            Place(this, main, 5, 0);

            back = Nav(new NavButton(ButtonKind.Quiet, UiTexts.Back));
            back.Width = 160;
            back.HorizontalAlignment = HorizontalAlignment.Left;
            back.CentreLabel();
            back.Clicked += delegate { Shell.Back(); };
            Place(this, back, 7, 0);

            model.Changed += OnModelChanged;
            model.Completed += OnCompleted;
            Scope.SetDefault(keys[0]);
            Refresh();
        }

        public override PageId Id { get { return PageId.Join; } }
        public CodeEntryModel Model { get { return model; } }
        public CodeBoxes Boxes { get { return boxes; } }
        public string StatusText { get { return statusLine.Text; } }
        public string ErrorText { get { return error; } }
        public NavButton JoinButton { get { return joinNow; } }
        public NavButton PasteButton { get { return paste; } }
        public NavButton DeleteButton { get { return delete; } }
        public IList<NavButton> Keys { get { return keys; } }
        public NavButton[] LanButtons { get { return lanButtons; } }
        public string LanStatusText { get { return lanStatus.Text; } }

        public override void OnEnter()
        {
            if (!errorArrivedWhileAway) SetError(null, false);
            errorArrivedWhileAway = false;
            entered = true;
            StartLanSearch();
            Refresh();
        }

        public override void OnLeave()
        {
            entered = false;
        }

        public override void OnMessage(UiMessage message)
        {
            if (message == null || message.Kind != UiMessageKind.Error) return;
            // A refused or failed join: say why right under the boxes and leave the code there to fix.
            SetError(message.Text, false);
            if (!entered) errorArrivedWhileAway = true;
        }

        public override bool OnNav(NavKey key)
        {
            if (key == NavKey.Extra1)
            {
                model.Backspace();
                return true;
            }
            if (key == NavKey.Extra2)
            {
                PasteFromClipboard();
                return true;
            }
            return base.OnNav(key);
        }

        public override bool OnText(string text)
        {
            if (model.Type(text) > 0)
            {
                // Enter after typing should join, not press whichever on-screen key had the highlight.
                Scope.Focus(joinNow);
            }
            return true;
        }

        public override bool OnEdit(EditKey key)
        {
            switch (key)
            {
                case EditKey.Backspace: model.Backspace(); return true;
                case EditKey.Delete: model.Delete(); return true;
                case EditKey.Home: model.Home(); return true;
                case EditKey.End: model.End(); return true;
                case EditKey.Paste: PasteFromClipboard(); return true;
                default: return false;
            }
        }

        public override void OnTick(long nowMs)
        {
            if (lanSearching && nowMs >= lanSearchEndsAt)
            {
                lanSearching = false;
                ShowLan();
            }
        }

        public override void GetHints(List<HintItem> hints)
        {
            hints.Add(new HintItem(NavKey.Up, UiTexts.HintMove));
            hints.Add(new HintItem(NavKey.Accept, UiTexts.HintChoose));
            hints.Add(new HintItem(NavKey.Extra1, UiTexts.HintDelete));
            hints.Add(new HintItem(NavKey.Extra2, UiTexts.HintPaste));
            hints.Add(new HintItem(NavKey.Back, UiTexts.HintBack));
        }

        /// <summary>A room on the home network answered the search.</summary>
        public override void OnLanRoom(LanRoomEntry room)
        {
            if (room == null) return;
            for (int i = 0; i < lanRooms.Count; i++)
            {
                if (lanRooms[i].Id == room.Id)
                {
                    lanRooms[i] = room;
                    ShowLan();
                    return;
                }
            }
            if (lanRooms.Count >= MaxLanRooms) return;
            lanRooms.Add(room);
            ShowLan();
        }

        /// <summary>Paste: a code (with or without dashes, even inside a sentence) or a long invite.</summary>
        public void PasteFromClipboard()
        {
            string clip = Services.Clipboard == null ? "" : Services.Clipboard.GetText();
            PasteResult result = PasteCleaner.Clean(clip);
            switch (result.Kind)
            {
                case PasteKind.Code:
                case PasteKind.PartialCode:
                    SetError(null, false);
                    model.SetText(result.Text);
                    break;
                case PasteKind.Invite:
                    SetError(null, false);
                    statusLine.Text = UiTexts.InviteRead;
                    statusLine.Foreground = Theme.GoodBrush;
                    Services.Controller.JoinRoom(result.Text, Shell.PlayerName);
                    break;
                case PasteKind.BadInvite:
                    SetError(Texts.BadInvite, false);
                    break;
                case PasteKind.NoCodeFound:
                    SetError(UiTexts.PasteNoCode, false);
                    break;
                default:
                    SetError(UiTexts.PasteNothing, false);
                    break;
            }
        }

        private void JoinPressed()
        {
            if (!model.IsComplete)
            {
                SetError(model.Count == 0 ? Texts.EnterCode : UiTexts.CodeProgress(model.Count), false);
                return;
            }
            TryJoin(model.Text);
        }

        private void OnModelChanged()
        {
            error = null;
            codeError = false;
            Refresh();
        }

        private void OnCompleted(string code)
        {
            TryJoin(code);
        }

        private void TryJoin(string code)
        {
            JoinTarget target;
            string problem;
            if (!JoinText.TryParse(code, out target, out problem))
            {
                SetError(problem, true);
                return;
            }
            SetError(null, false);
            Services.Controller.JoinRoom(RoomCode.Format(code), Shell.PlayerName);
        }

        private void JoinLan(int index)
        {
            if (index < 0 || index >= lanRooms.Count) return;
            LanRoomEntry room = lanRooms[index];
            if (!room.Joinable) return;
            Services.Controller.JoinLanRoom(room, Shell.PlayerName);
        }

        private void StartLanSearch()
        {
            lanRooms.Clear();
            lanSearching = true;
            lanSearchEndsAt = Services.Clock.NowMs + Proto.LanSearchMs + 300;
            Services.Controller.FindLanRooms();
            ShowLan();
        }

        private void ShowLan()
        {
            for (int i = 0; i < MaxLanRooms; i++)
            {
                NavButton button = lanButtons[i];
                if (i < lanRooms.Count)
                {
                    LanRoomEntry room = lanRooms[i];
                    button.Text = UiTexts.LanRoomLabel(Texts.CleanName(room.HostName), room.Players, room.MaxPlayers);
                    button.ValueText = UiTexts.LanRoomCount(room.Players, room.MaxPlayers);
                    button.SubText = room.Joinable ? null : (room.WhyNot ?? Texts.RefusedClosed);
                    button.Enabled = room.Joinable;
                    button.Visibility = Visibility.Visible;
                }
                else
                {
                    button.Visibility = Visibility.Collapsed;
                }
            }
            if (lanRooms.Count > 0) lanStatus.Text = UiTexts.LanJoinHint;
            else lanStatus.Text = lanSearching ? UiTexts.LanSearching : UiTexts.LanNone;
            Scope.EnsureValid();
        }

        private void SetError(string text, bool inCode)
        {
            error = string.IsNullOrEmpty(text) ? null : text;
            codeError = error != null && inCode;
            Refresh();
        }

        private void Refresh()
        {
            boxes.Set(model.Text, model.Cursor, codeError);
            if (error != null)
            {
                statusLine.Text = error;
                statusLine.Foreground = Theme.PoorBrush;
            }
            else
            {
                statusLine.Text = UiTexts.CodeProgress(model.Count);
                statusLine.Foreground = Theme.Text2Brush;
            }
        }
    }
}
