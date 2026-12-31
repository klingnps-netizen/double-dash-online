using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ddo.Ui
{
    /// <summary>A dialog on top of the page. While it is open it gets all input.</summary>
    internal abstract class Overlay : NavSurface
    {
        public event Action<Overlay> CloseRequested;

        protected Overlay(UiServices services, IShellHost shell) : base(services, shell)
        {
            // The shade dims the page and swallows clicks meant for it.
            Background = Theme.ShadeBrush;
        }

        /// <summary>B / Esc: close without doing anything.</summary>
        public virtual void Cancel()
        {
            Close();
        }

        protected void Close()
        {
            Action<Overlay> handler = CloseRequested;
            if (handler != null) handler(this);
        }

        protected Border Dialog(double width, UIElement content, bool danger)
        {
            Border dialog = new Border();
            dialog.Width = width;
            dialog.HorizontalAlignment = HorizontalAlignment.Center;
            dialog.VerticalAlignment = VerticalAlignment.Center;
            dialog.Background = Theme.PanelBrush;
            dialog.BorderBrush = danger ? Theme.PoorBrush : Theme.AccentBrush;
            dialog.BorderThickness = new Thickness(2.5);
            dialog.CornerRadius = new CornerRadius(16);
            dialog.Padding = new Thickness(30, 24, 30, 26);
            dialog.Child = content;
            Children.Add(dialog);
            return dialog;
        }

        public override void GetHints(List<HintItem> hints)
        {
            hints.Add(new HintItem(NavKey.Up, UiTexts.HintMove));
            hints.Add(new HintItem(NavKey.Accept, UiTexts.HintChoose));
            hints.Add(new HintItem(NavKey.Back, UiTexts.HintCancel));
        }
    }

    /// <summary>"Are you sure?" with a safe default.</summary>
    internal sealed class ConfirmOverlay : Overlay
    {
        private readonly Action onYes;
        private readonly NavButton yes;
        private readonly NavButton no;

        public ConfirmOverlay(UiServices services, IShellHost shell, string title, string text, string yesLabel, string noLabel,
            bool danger, Action onYes) : base(services, shell)
        {
            this.onYes = onYes;
            TextBlock heading = Theme.Heading(title, 30, Theme.TextBrush);
            TextBlock words = Theme.Wrapped(text, 17, Theme.Text2Brush);
            words.Margin = new Thickness(0, 12, 0, 24);

            no = Nav(new NavButton(ButtonKind.Normal, noLabel));
            no.CentreLabel();
            yes = Nav(new NavButton(danger ? ButtonKind.Danger : ButtonKind.Normal, yesLabel));
            yes.CentreLabel();
            no.Clicked += Cancel;
            yes.Clicked += Accept;

            Grid buttons = new Grid();
            buttons.ColumnDefinitions.Add(ColStar());
            buttons.ColumnDefinitions.Add(Col(16));
            buttons.ColumnDefinitions.Add(ColStar());
            Place(buttons, no, 0, 0);
            Place(buttons, yes, 0, 2);

            StackPanel stack = new StackPanel();
            stack.Children.Add(heading);
            stack.Children.Add(words);
            stack.Children.Add(buttons);
            Dialog(580, stack, danger);
            Scope.SetDefault(no);
        }

        public NavButton YesButton { get { return yes; } }
        public NavButton NoButton { get { return no; } }

        private void Accept()
        {
            Close();
            if (onYes != null) onYes();
        }
    }

    /// <summary>
    /// A small on-screen keyboard, so a name can be entered with a controller. Typing on a real
    /// keyboard works too; after typing, the highlight waits on Done so Enter finishes.
    /// </summary>
    internal sealed class TextEntryOverlay : Overlay
    {
        private static readonly string[] UpperRows = new string[] { "1234567890", "QWERTYUIOP", "ASDFGHJKL-", "ZXCVBNM_.'" };
        private static readonly string[] LowerRows = new string[] { "1234567890", "qwertyuiop", "asdfghjkl-", "zxcvbnm_.'" };

        /// <summary>Room for the name inside the field; twenty of the widest letters are shrunk to fit it.</summary>
        private const double FieldTextWidth = 500;

        private readonly Action<string> onDone;
        private readonly int maxLength;
        private readonly TextBlock shown;
        private readonly TextBlock counter;
        private readonly List<NavButton> keys = new List<NavButton>();
        private readonly NavButton done;
        private string text;
        private bool upper = true;

        public TextEntryOverlay(UiServices services, IShellHost shell, string title, string prompt, string initial, int maxLength,
            Action<string> onDone) : base(services, shell)
        {
            this.onDone = onDone;
            this.maxLength = maxLength < 1 ? 1 : maxLength;
            text = initial ?? "";
            if (text.Length > this.maxLength) text = text.Substring(0, this.maxLength);

            TextBlock heading = Theme.Heading(title, 30, Theme.TextBrush);
            TextBlock words = Theme.Wrapped(prompt, 16, Theme.Text2Brush);
            words.Margin = new Thickness(0, 6, 0, 14);

            shown = Theme.Strong("", 28, Theme.TextBrush);
            shown.Margin = new Thickness(16, 0, 16, 0);
            counter = Theme.Text("", 14, Theme.DimBrush);
            counter.HorizontalAlignment = HorizontalAlignment.Right;
            counter.Margin = new Thickness(0, 0, 14, 0);
            shown.VerticalAlignment = VerticalAlignment.Center;
            shown.HorizontalAlignment = HorizontalAlignment.Left;
            counter.VerticalAlignment = VerticalAlignment.Center;
            Grid fieldGrid = new Grid();
            fieldGrid.ColumnDefinitions.Add(ColStar());
            fieldGrid.ColumnDefinitions.Add(ColAuto());
            Place(fieldGrid, shown, 0, 0);
            Place(fieldGrid, counter, 0, 1);
            Border field = new Border();
            field.Height = 58;
            field.Background = Theme.WellBrush;
            field.BorderBrush = Theme.AccentBrush;
            field.BorderThickness = new Thickness(2.5);
            field.CornerRadius = new CornerRadius(10);
            field.Child = fieldGrid;

            UniformGrid grid = new UniformGrid();
            grid.Rows = UpperRows.Length;
            grid.Columns = UpperRows[0].Length;
            grid.Margin = new Thickness(0, 16, 0, 10);
            grid.HorizontalAlignment = HorizontalAlignment.Center;
            for (int r = 0; r < UpperRows.Length; r++)
            {
                for (int c = 0; c < UpperRows[r].Length; c++)
                {
                    NavButton key = Nav(new NavButton(ButtonKind.Key, UpperRows[r].Substring(c, 1)));
                    key.Margin = new Thickness(3);
                    NavButton captured = key;
                    key.Clicked += delegate { Append(captured.Text); };
                    keys.Add(key);
                    grid.Children.Add(key);
                }
            }

            NavButton shift = Nav(new NavButton(ButtonKind.Quiet, UiTexts.KbShift));
            NavButton space = Nav(new NavButton(ButtonKind.Quiet, UiTexts.KbSpace));
            NavButton delete = Nav(new NavButton(ButtonKind.Quiet, UiTexts.KbDelete));
            done = Nav(new NavButton(ButtonKind.Primary, UiTexts.KbDone));
            done.Height = 44;
            shift.CentreLabel();
            space.CentreLabel();
            delete.CentreLabel();
            done.CentreLabel();
            shift.Clicked += ToggleCase;
            space.Clicked += delegate { Append(" "); };
            delete.Clicked += delegate { DeleteLast(); };
            done.Clicked += Finish;

            Grid actions = new Grid();
            actions.ColumnDefinitions.Add(ColStar());
            actions.ColumnDefinitions.Add(Col(10));
            actions.ColumnDefinitions.Add(ColStar());
            actions.ColumnDefinitions.Add(Col(10));
            actions.ColumnDefinitions.Add(ColStar());
            actions.ColumnDefinitions.Add(Col(10));
            actions.ColumnDefinitions.Add(ColStar());
            Place(actions, shift, 0, 0);
            Place(actions, space, 0, 2);
            Place(actions, delete, 0, 4);
            Place(actions, done, 0, 6);

            StackPanel stack = new StackPanel();
            stack.Children.Add(heading);
            stack.Children.Add(words);
            stack.Children.Add(field);
            stack.Children.Add(grid);
            stack.Children.Add(actions);
            Dialog(700, stack, false);
            Scope.SetDefault(keys[10]);
            Show();
        }

        public string CurrentText { get { return text; } }
        public NavButton DoneButton { get { return done; } }
        public override bool WantsText { get { return true; } }

        public override bool OnText(string typed)
        {
            if (string.IsNullOrEmpty(typed)) return false;
            bool any = false;
            for (int i = 0; i < typed.Length; i++)
            {
                char c = typed[i];
                if (char.IsControl(c) || char.IsSurrogate(c)) continue;
                if (text.Length >= maxLength) break;
                text += c;
                any = true;
            }
            if (any)
            {
                Show();
                Scope.Focus(done);
            }
            return true;
        }

        public override bool OnEdit(EditKey key)
        {
            if (key == EditKey.Backspace || key == EditKey.Delete)
            {
                DeleteLast();
                return true;
            }
            if (key == EditKey.Paste)
            {
                string pasted = Services.Clipboard == null ? "" : Services.Clipboard.GetText();
                return OnText(pasted);
            }
            return false;
        }

        public override bool OnNav(NavKey key)
        {
            if (key == NavKey.Extra1)
            {
                DeleteLast();
                return true;
            }
            return base.OnNav(key);
        }

        public override void GetHints(List<HintItem> hints)
        {
            base.GetHints(hints);
            hints.Add(new HintItem(NavKey.Extra1, UiTexts.HintDelete));
        }

        private void Append(string piece)
        {
            if (text.Length >= maxLength) return;
            text += piece;
            Show();
        }

        private void DeleteLast()
        {
            if (text.Length == 0) return;
            text = text.Substring(0, text.Length - 1);
            Show();
        }

        private void ToggleCase()
        {
            upper = !upper;
            string[] rows = upper ? UpperRows : LowerRows;
            int index = 0;
            for (int r = 0; r < rows.Length; r++)
            {
                for (int c = 0; c < rows[r].Length; c++)
                {
                    keys[index].Text = rows[r].Substring(c, 1);
                    index++;
                }
            }
        }

        private void Finish()
        {
            string result = text;
            Close();
            if (onDone != null) onDone(result);
        }

        private void Show()
        {
            // A visible bar marks where the next character goes; a trailing space would be invisible otherwise.
            Theme.FitName(shown, text + "|", FieldTextWidth, 28, 15);
            counter.Text = text.Length + "/" + maxLength;
        }
    }
}
