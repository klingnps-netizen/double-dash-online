using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Ddo.Ui
{
    /// <summary>Something the highlight can sit on.</summary>
    internal interface INavItem
    {
        FrameworkElement Element { get; }
        bool CanFocus { get; }
        void SetFocused(bool focused);
        void Activate();
        /// <summary>The mouse moved onto it: the highlight should follow.</summary>
        event Action<INavItem> HoverRequested;
    }

    /// <summary>
    /// The highlight of one page or dialog: which item has it, and where it goes on a direction
    /// press. This is our own focus, not WPF keyboard focus, so a controller, the keyboard and the
    /// mouse all drive the same thing and it can be tested without a window.
    /// </summary>
    internal sealed class FocusScope
    {
        private readonly FrameworkElement root;
        private readonly List<INavItem> items = new List<INavItem>();
        private INavItem current;
        private INavItem preferred;

        public FocusScope(FrameworkElement root)
        {
            this.root = root;
        }

        public INavItem Current { get { return current; } }
        public IList<INavItem> Items { get { return items; } }

        public void Add(INavItem item)
        {
            if (item == null || items.Contains(item)) return;
            items.Add(item);
            item.HoverRequested += OnHover;
        }

        public void Remove(INavItem item)
        {
            if (item == null || !items.Remove(item)) return;
            item.HoverRequested -= OnHover;
            if (current == item)
            {
                item.SetFocused(false);
                current = null;
            }
        }

        /// <summary>The item that gets the highlight when nothing has it.</summary>
        public void SetDefault(INavItem item)
        {
            preferred = item;
        }

        public void Focus(INavItem item)
        {
            if (item == null || !Usable(item)) return;
            if (current == item)
            {
                item.SetFocused(true);
                return;
            }
            if (current != null) current.SetFocused(false);
            current = item;
            current.SetFocused(true);
        }

        /// <summary>Makes sure the highlight is on something usable (a button may have been disabled or hidden under it).</summary>
        public void EnsureValid()
        {
            if (current != null && Usable(current))
            {
                current.SetFocused(true);
                return;
            }
            INavItem pick = null;
            if (preferred != null && Usable(preferred))
            {
                pick = preferred;
            }
            else
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (Usable(items[i]))
                    {
                        pick = items[i];
                        break;
                    }
                }
            }
            if (current != null) current.SetFocused(false);
            current = pick;
            if (current != null) current.SetFocused(true);
        }

        public bool Move(NavKey direction)
        {
            EnsureValid();
            if (current == null) return false;
            root.UpdateLayout();
            Rect from = BoundsOf(current);
            List<Rect> rects = new List<Rect>();
            List<INavItem> owners = new List<INavItem>();
            for (int i = 0; i < items.Count; i++)
            {
                INavItem item = items[i];
                if (item == current || !Usable(item)) continue;
                rects.Add(BoundsOf(item));
                owners.Add(item);
            }
            int index = FocusGrid.Pick(from, direction, rects);
            if (index < 0) return false;
            Focus(owners[index]);
            return true;
        }

        /// <summary>Tab / Shift+Tab: the next or previous usable item in the order they were added.</summary>
        public bool Step(int delta)
        {
            EnsureValid();
            if (current == null || items.Count == 0) return false;
            int start = items.IndexOf(current);
            for (int n = 1; n <= items.Count; n++)
            {
                int index = ((start + delta * n) % items.Count + items.Count) % items.Count;
                if (Usable(items[index]))
                {
                    Focus(items[index]);
                    return true;
                }
            }
            return false;
        }

        public bool Activate()
        {
            EnsureValid();
            if (current == null) return false;
            current.Activate();
            return true;
        }

        public Rect BoundsOf(INavItem item)
        {
            FrameworkElement element = item.Element;
            if (element == root) return new Rect(0, 0, root.ActualWidth, root.ActualHeight);
            try
            {
                return element.TransformToAncestor(root).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            }
            catch (InvalidOperationException)
            {
                return Rect.Empty;
            }
        }

        private bool Usable(INavItem item)
        {
            return item.CanFocus && IsShown(item.Element);
        }

        private bool IsShown(FrameworkElement element)
        {
            DependencyObject walk = element;
            while (walk != null)
            {
                UIElement ui = walk as UIElement;
                if (ui != null && ui.Visibility != Visibility.Visible) return false;
                if (walk == root) return true;
                walk = VisualTreeHelper.GetParent(walk);
            }
            return false;
        }

        private void OnHover(INavItem item)
        {
            Focus(item);
        }
    }

    internal enum ButtonKind
    {
        /// <summary>The one big yellow entry of a page.</summary>
        Hero = 0,
        /// <summary>A yellow action button (Start race, Start setup).</summary>
        Primary = 1,
        /// <summary>A normal row.</summary>
        Normal = 2,
        /// <summary>A small button.</summary>
        Quiet = 3,
        /// <summary>One key of an on-screen character grid.</summary>
        Key = 4,
        /// <summary>A row that leaves or closes something.</summary>
        Danger = 5,
        /// <summary>A tall choice card with a title and a sentence.</summary>
        Card = 6
    }

    /// <summary>The app's button: works with the highlight, the mouse, and looks the part.</summary>
    internal class NavButton : Border, INavItem
    {
        private static readonly Effect Glow = MakeGlow(Theme.AccentColor);
        private static readonly Effect DangerGlow = MakeGlow(Theme.PoorColor);
        private static readonly Brush KeyBrush = Theme.Solid(Color.FromRgb(0x1D, 0x25, 0x4C));
        private static readonly Brush DisabledBrush = Theme.Solid(Color.FromRgb(0x3A, 0x40, 0x5C));

        private readonly ButtonKind kind;
        private readonly TextBlock label;
        private readonly TextBlock sub;
        private readonly TextBlock valueBlock;
        private bool focused;
        private bool enabled = true;
        private Tone valueTone = Tone.Neutral;

        public event Action Clicked;
        public event Action<INavItem> HoverRequested;

        public NavButton(ButtonKind kind, string text) : this(kind, text, null)
        {
        }

        public NavButton(ButtonKind kind, string text, string subText)
        {
            this.kind = kind;
            SnapsToDevicePixels = true;
            Cursor = Cursors.Hand;
            BorderThickness = new Thickness(3);
            CornerRadius = new CornerRadius(kind == ButtonKind.Key ? 8 : (kind == ButtonKind.Hero || kind == ButtonKind.Card ? 14 : 10));

            double labelSize;
            double subSize = 15;
            switch (kind)
            {
                case ButtonKind.Hero:
                    Height = 128;
                    Padding = new Thickness(28, 0, 28, 0);
                    labelSize = 48;
                    subSize = 17;
                    break;
                case ButtonKind.Card:
                    Height = 210;
                    Padding = new Thickness(28, 0, 28, 0);
                    labelSize = 38;
                    subSize = 17;
                    break;
                case ButtonKind.Primary:
                    Height = 60;
                    Padding = new Thickness(26, 0, 26, 0);
                    labelSize = 27;
                    break;
                case ButtonKind.Quiet:
                    Height = 44;
                    Padding = new Thickness(14, 0, 14, 0);
                    labelSize = 16;
                    subSize = 12;
                    break;
                case ButtonKind.Key:
                    Width = 56;
                    Height = 50;
                    Padding = new Thickness(0);
                    labelSize = 25;
                    break;
                default:
                    Height = 56;
                    Padding = new Thickness(20, 0, 20, 0);
                    labelSize = 20;
                    subSize = 13;
                    break;
            }

            bool display = kind == ButtonKind.Hero || kind == ButtonKind.Primary || kind == ButtonKind.Card;
            label = display ? Theme.Heading(text, labelSize, Theme.InkBrush) : Theme.Strong(text, labelSize, Theme.TextBrush);
            if (kind == ButtonKind.Key)
            {
                label.FontFamily = Theme.DisplayFont;
                label.FontWeight = FontWeights.Bold;
                label.HorizontalAlignment = HorizontalAlignment.Center;
            }
            label.TextTrimming = TextTrimming.CharacterEllipsis;

            sub = kind == ButtonKind.Card ? Theme.Wrapped(subText, subSize, Theme.InkBrush) : Theme.Text(subText, subSize, Theme.InkBrush);
            sub.Visibility = string.IsNullOrEmpty(subText) ? Visibility.Collapsed : Visibility.Visible;
            if (kind == ButtonKind.Card) sub.Margin = new Thickness(0, 10, 0, 0);

            valueBlock = Theme.Strong("", kind == ButtonKind.Quiet ? 15 : 17, Theme.Text2Brush);
            valueBlock.Margin = new Thickness(14, 0, 0, 0);
            valueBlock.Visibility = Visibility.Collapsed;

            StackPanel words = new StackPanel();
            words.VerticalAlignment = VerticalAlignment.Center;
            words.Children.Add(label);
            words.Children.Add(sub);

            Grid grid = new Grid();
            ColumnDefinition wide = new ColumnDefinition();
            wide.Width = new GridLength(1, GridUnitType.Star);
            ColumnDefinition tight = new ColumnDefinition();
            tight.Width = GridLength.Auto;
            grid.ColumnDefinitions.Add(wide);
            grid.ColumnDefinitions.Add(tight);
            Grid.SetColumn(words, 0);
            Grid.SetColumn(valueBlock, 1);
            grid.Children.Add(words);
            grid.Children.Add(valueBlock);
            Child = grid;
            Refresh();
        }

        public FrameworkElement Element { get { return this; } }
        public bool CanFocus { get { return enabled && Visibility == Visibility.Visible; } }
        public bool IsFocusedNow { get { return focused; } }
        public ButtonKind Kind { get { return kind; } }

        public string Text
        {
            get { return label.Text; }
            set { label.Text = value ?? ""; }
        }

        public string SubText
        {
            get { return sub.Text; }
            set
            {
                sub.Text = value ?? "";
                sub.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        /// <summary>The words at the right edge of a row (a setting's value).</summary>
        public string ValueText
        {
            get { return valueBlock.Text; }
            set
            {
                valueBlock.Text = value ?? "";
                valueBlock.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        public Tone ValueTone
        {
            get { return valueTone; }
            set
            {
                valueTone = value;
                Refresh();
            }
        }

        public bool Enabled
        {
            get { return enabled; }
            set
            {
                if (enabled == value) return;
                enabled = value;
                Refresh();
            }
        }

        /// <summary>Centres the label (action buttons); rows keep it on the left.</summary>
        public void CentreLabel()
        {
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.TextAlignment = TextAlignment.Center;
        }

        public void SetFocused(bool isFocused)
        {
            if (focused == isFocused) return;
            focused = isFocused;
            Refresh();
        }

        public virtual void Activate()
        {
            if (!enabled) return;
            Action handler = Clicked;
            if (handler != null) handler();
        }

        protected override void OnMouseEnter(MouseEventArgs e)
        {
            base.OnMouseEnter(e);
            if (!enabled) return;
            Action<INavItem> handler = HoverRequested;
            if (handler != null) handler(this);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!enabled) return;
            Action<INavItem> hover = HoverRequested;
            if (hover != null) hover(this);
            Activate();
            e.Handled = true;
        }

        private void Refresh()
        {
            bool accent = kind == ButtonKind.Hero || kind == ButtonKind.Primary || kind == ButtonKind.Card;
            Cursor = enabled ? Cursors.Hand : Cursors.Arrow;
            Opacity = enabled ? 1.0 : 0.5;
            if (!enabled)
            {
                Background = accent ? DisabledBrush : Theme.PanelBrush;
                BorderBrush = Theme.ClearBrush;
                Effect = null;
                label.Foreground = Theme.Text2Brush;
                sub.Foreground = Theme.Text2Brush;
                valueBlock.Foreground = Theme.ToneBrush(valueTone);
                return;
            }
            if (accent)
            {
                Background = focused ? Theme.HeroBrush : Theme.HeroDimBrush;
                BorderBrush = focused ? Theme.TextBrush : Theme.ClearBrush;
                label.Foreground = Theme.InkBrush;
                sub.Foreground = Theme.InkBrush;
                Effect = focused ? Glow : null;
            }
            else if (kind == ButtonKind.Danger)
            {
                Background = focused ? Theme.DangerBrush : Theme.PanelBrush;
                BorderBrush = focused ? Theme.PoorBrush : Theme.LineBrush;
                label.Foreground = Theme.TextBrush;
                sub.Foreground = Theme.Text2Brush;
                Effect = focused ? DangerGlow : null;
            }
            else
            {
                Background = focused ? Theme.PanelHiBrush : (kind == ButtonKind.Key ? KeyBrush : Theme.PanelBrush);
                BorderBrush = focused ? Theme.AccentBrush : Theme.LineBrush;
                label.Foreground = Theme.TextBrush;
                sub.Foreground = Theme.Text2Brush;
                Effect = focused ? Glow : null;
            }
            valueBlock.Foreground = Theme.ToneBrush(valueTone);
        }

        private static Effect MakeGlow(Color color)
        {
            DropShadowEffect effect = new DropShadowEffect();
            effect.Color = color;
            effect.BlurRadius = 22;
            effect.ShadowDepth = 0;
            effect.Opacity = 0.75;
            effect.Freeze();
            return effect;
        }
    }

    /// <summary>A row that is on or off. Choosing it flips it.</summary>
    internal sealed class NavToggle : NavButton
    {
        private bool on;

        /// <summary>Raised when the player flips it (not when code sets IsOn).</summary>
        public event Action<bool> Toggled;

        public NavToggle(ButtonKind kind, string text, string subText, bool on) : base(kind, text, subText)
        {
            this.on = on;
            Show();
        }

        public bool IsOn
        {
            get { return on; }
            set
            {
                if (on == value) return;
                on = value;
                Show();
            }
        }

        public override void Activate()
        {
            if (!Enabled) return;
            on = !on;
            Show();
            Action<bool> handler = Toggled;
            if (handler != null) handler(on);
        }

        private void Show()
        {
            ValueText = on ? UiTexts.On : UiTexts.Off;
            ValueTone = on ? Tone.Good : Tone.Dim;
        }
    }

    /// <summary>The twelve boxes of a room code, in three groups of four.</summary>
    internal sealed class CodeBoxes : StackPanel
    {
        private static readonly Brush FilledLine = Theme.Solid(Color.FromRgb(0x56, 0x66, 0xB8));

        private readonly Border[] boxes = new Border[CodeEntryModel.Length];
        private readonly TextBlock[] glyphs = new TextBlock[CodeEntryModel.Length];

        public event Action<int> BoxClicked;

        public CodeBoxes()
        {
            Orientation = Orientation.Horizontal;
            HorizontalAlignment = HorizontalAlignment.Center;
            for (int i = 0; i < boxes.Length; i++)
            {
                if (i > 0 && i % 4 == 0)
                {
                    Rectangle dash = new Rectangle();
                    dash.Width = 16;
                    dash.Height = 5;
                    dash.RadiusX = 2;
                    dash.RadiusY = 2;
                    dash.Fill = Theme.DimBrush;
                    dash.Margin = new Thickness(8, 0, 8, 0);
                    dash.VerticalAlignment = VerticalAlignment.Center;
                    Children.Add(dash);
                }
                TextBlock glyph = Theme.Heading("", 44, Theme.TextBrush);
                glyph.FontStyle = FontStyles.Normal;
                glyph.HorizontalAlignment = HorizontalAlignment.Center;
                Border box = new Border();
                box.Width = 62;
                box.Height = 76;
                box.Margin = new Thickness(3, 0, 3, 0);
                box.CornerRadius = new CornerRadius(10);
                box.BorderThickness = new Thickness(3);
                box.Background = Theme.WellBrush;
                box.Child = glyph;
                box.Cursor = Cursors.IBeam;
                int index = i;
                box.MouseLeftButtonUp += delegate(object sender, MouseButtonEventArgs e)
                {
                    Action<int> handler = BoxClicked;
                    if (handler != null) handler(index);
                    e.Handled = true;
                };
                boxes[i] = box;
                glyphs[i] = glyph;
                Children.Add(box);
            }
            Set("", 0, false);
        }

        public void Set(string text, int cursor, bool error)
        {
            if (text == null) text = "";
            for (int i = 0; i < boxes.Length; i++)
            {
                bool filled = i < text.Length;
                glyphs[i].Text = filled ? text.Substring(i, 1) : "";
                Brush line;
                if (error) line = Theme.PoorBrush;
                else if (i == cursor) line = Theme.AccentBrush;
                else line = filled ? FilledLine : Theme.LineBrush;
                boxes[i].BorderBrush = line;
                glyphs[i].Foreground = error ? Theme.PoorBrush : Theme.TextBrush;
            }
        }

        public string ShownText
        {
            get
            {
                string shown = "";
                for (int i = 0; i < glyphs.Length; i++) shown += glyphs[i].Text;
                return shown;
            }
        }
    }

    /// <summary>A progress bar: a dark track and a yellow fill.</summary>
    internal sealed class ProgressStrip : Border
    {
        private readonly ColumnDefinition done = new ColumnDefinition();
        private readonly ColumnDefinition left = new ColumnDefinition();
        private int percent;

        public ProgressStrip()
        {
            Height = 18;
            CornerRadius = new CornerRadius(9);
            Background = Theme.WellBrush;
            BorderBrush = Theme.LineBrush;
            BorderThickness = new Thickness(1.5);
            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(done);
            grid.ColumnDefinitions.Add(left);
            Border fill = new Border();
            fill.CornerRadius = new CornerRadius(8);
            fill.Background = Theme.HeroBrush;
            Grid.SetColumn(fill, 0);
            grid.Children.Add(fill);
            Child = grid;
            Set(0);
        }

        public int Percent { get { return percent; } }

        public void Set(int value)
        {
            if (value < 0) value = 0;
            if (value > 100) value = 100;
            percent = value;
            done.Width = new GridLength(value, GridUnitType.Star);
            left.Width = new GridLength(100 - value, GridUnitType.Star);
        }
    }

    /// <summary>What a button does, for the bar along the bottom.</summary>
    internal sealed class HintItem
    {
        public readonly NavKey Key;
        public readonly string Text;
        /// <summary>Keyboard wording when it is not the usual one for this key (e.g. "Ctrl+V").</summary>
        public readonly string KeyboardName;
        /// <summary>Pass as keyboardName for something only the controller has a button for.</summary>
        public const string ControllerOnly = "";

        public HintItem(NavKey key, string text) : this(key, text, null)
        {
        }

        public HintItem(NavKey key, string text, string keyboardName)
        {
            Key = key;
            Text = text;
            KeyboardName = keyboardName;
        }
    }

    /// <summary>The bar along the bottom: which button does what, for the device used last.</summary>
    internal sealed class HintBar : Border
    {
        private static readonly Brush BarBrush = Theme.Solid(Color.FromArgb(0xE0, 0x07, 0x09, 0x14));
        private readonly StackPanel left = new StackPanel();
        private readonly TextBlock right = Theme.Text("", 13, Theme.DimBrush);

        public HintBar()
        {
            Height = 40;
            Background = BarBrush;
            BorderBrush = Theme.LineBrush;
            BorderThickness = new Thickness(0, 1.5, 0, 0);
            Padding = new Thickness(56, 0, 56, 0);
            left.Orientation = Orientation.Horizontal;
            left.VerticalAlignment = VerticalAlignment.Center;
            right.HorizontalAlignment = HorizontalAlignment.Right;
            Grid grid = new Grid();
            grid.Children.Add(left);
            grid.Children.Add(right);
            Child = grid;
        }

        public void Set(IList<HintItem> hints, InputKind kind, string rightText)
        {
            left.Children.Clear();
            for (int i = 0; i < hints.Count; i++)
            {
                HintItem hint = hints[i];
                string name = kind == InputKind.Pad ? PadName(hint.Key) : (hint.KeyboardName ?? KeyboardName(hint.Key));
                if (string.IsNullOrEmpty(name)) continue;
                Border cap = new Border();
                cap.MinWidth = 24;
                cap.Height = 24;
                cap.CornerRadius = new CornerRadius(kind == InputKind.Pad ? 12 : 5);
                cap.Background = Theme.PanelHiBrush;
                cap.BorderBrush = Theme.DimBrush;
                cap.BorderThickness = new Thickness(1.5);
                cap.Padding = new Thickness(6, 0, 6, 0);
                cap.VerticalAlignment = VerticalAlignment.Center;
                TextBlock capText = Theme.Strong(name, 12, Theme.TextBrush);
                capText.HorizontalAlignment = HorizontalAlignment.Center;
                cap.Child = capText;
                TextBlock words = Theme.Text(hint.Text, 14, Theme.Text2Brush);
                words.Margin = new Thickness(8, 0, 26, 0);
                left.Children.Add(cap);
                left.Children.Add(words);
            }
            right.Text = rightText ?? "";
        }

        private static string PadName(NavKey key)
        {
            switch (key)
            {
                case NavKey.Accept: return UiTexts.PadA;
                case NavKey.Back: return UiTexts.PadB;
                case NavKey.Extra1: return UiTexts.PadX;
                case NavKey.Extra2: return UiTexts.PadY;
                case NavKey.Up: return UiTexts.PadStick;
                default: return null;
            }
        }

        private static string KeyboardName(NavKey key)
        {
            switch (key)
            {
                case NavKey.Accept: return UiTexts.KeyEnter;
                case NavKey.Back: return UiTexts.KeyEsc;
                case NavKey.Extra1: return UiTexts.KeyBackspace;
                case NavKey.Extra2: return UiTexts.KeyCtrlV;
                case NavKey.Up: return UiTexts.KeyArrows;
                default: return null;
            }
        }
    }

    /// <summary>The messages in the top right corner.</summary>
    internal sealed class ToastLayer : StackPanel
    {
        private static readonly Brush ToastBrush = Theme.Solid(Color.FromArgb(0xF2, 0x10, 0x16, 0x30));

        public ToastLayer()
        {
            // Along the very top edge, so one short toast ("Ben joined.") covers no button on any page.
            Width = 440;
            HorizontalAlignment = HorizontalAlignment.Right;
            VerticalAlignment = VerticalAlignment.Top;
            Margin = new Thickness(0, 8, 24, 0);
            IsHitTestVisible = false;
        }

        public void Show(IList<ToastItem> items)
        {
            Children.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                ToastItem item = items[i];
                Brush edge = item.Kind == UiMessageKind.Error ? Theme.PoorBrush
                    : (item.Kind == UiMessageKind.Warning ? Theme.FairBrush : Theme.GoodBrush);
                TextBlock words = Theme.Wrapped(item.Text, 15, Theme.TextBrush);
                Border toast = new Border();
                toast.Background = ToastBrush;
                toast.BorderBrush = edge;
                toast.BorderThickness = new Thickness(6, 1.5, 1.5, 1.5);
                toast.CornerRadius = new CornerRadius(8);
                toast.Padding = new Thickness(14, 8, 14, 8);
                toast.Margin = new Thickness(0, 0, 0, 6);
                toast.Child = words;
                Children.Add(toast);
            }
        }
    }

    /// <summary>A small coloured dot.</summary>
    internal static class Dots
    {
        public static Ellipse Make(double size)
        {
            Ellipse dot = new Ellipse();
            dot.Width = size;
            dot.Height = size;
            dot.Fill = Theme.DimBrush;
            dot.VerticalAlignment = VerticalAlignment.Center;
            dot.Margin = new Thickness(0, 1, 7, 0);
            return dot;
        }
    }
}
