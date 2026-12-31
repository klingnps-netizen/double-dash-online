using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Ddo.Ui.SelfTest
{
    /// <summary>A clipboard that lives in memory, so tests never touch the real one.</summary>
    internal sealed class FakeClipboard : IClipboardService
    {
        public string Text;
        public bool Broken;
        public int Sets;

        public bool SetText(string text)
        {
            if (Broken) return false;
            Text = text;
            Sets++;
            return true;
        }

        public string GetText()
        {
            return Broken ? null : Text;
        }
    }

    /// <summary>A file picker that answers from a script instead of opening a dialog.</summary>
    internal sealed class FakeFilePicker : IFilePicker
    {
        public string Answer;
        public readonly List<string> Asked = new List<string>();

        public string PickFile(string title, string filter)
        {
            Asked.Add(title);
            return Answer;
        }
    }

    /// <summary>
    /// "Later, on the window's thread" as a queue the test pumps. Background work runs at once
    /// unless HoldBackground is set, in which case it waits for ReleaseBackground().
    /// </summary>
    internal sealed class QueueUiThread : IUiThread
    {
        private readonly Queue<Action> queue = new Queue<Action>();
        private readonly List<Action> heldWork = new List<Action>();
        private readonly List<Action> heldDone = new List<Action>();
        public bool HoldBackground;

        public int Pending { get { return queue.Count; } }

        public void Post(Action action)
        {
            queue.Enqueue(action);
        }

        public void RunInBackground(Action work, Action done)
        {
            if (HoldBackground)
            {
                heldWork.Add(work);
                heldDone.Add(done);
                return;
            }
            work();
            queue.Enqueue(done);
        }

        public void ReleaseBackground()
        {
            for (int i = 0; i < heldWork.Count; i++)
            {
                heldWork[i]();
                queue.Enqueue(heldDone[i]);
            }
            heldWork.Clear();
            heldDone.Clear();
        }

        public void Pump()
        {
            int guard = 0;
            while (queue.Count > 0)
            {
                if (++guard > 10000) throw new InvalidOperationException("The UI queue never empties.");
                queue.Dequeue()();
            }
        }
    }

    /// <summary>
    /// One whole picture with everything behind it faked: build it, press keys, look at what it
    /// shows, render it to a PNG file and audit its layout. No window is ever shown.
    /// </summary>
    internal sealed class Stage
    {
        public readonly FakeAppController App = new FakeAppController();
        public readonly FakeClock Clock = new FakeClock(1000);
        public readonly FakeClipboard Clipboard = new FakeClipboard();
        public readonly FakeFilePicker Files = new FakeFilePicker();
        public readonly QueueUiThread Ui = new QueueUiThread();
        public readonly ShellView Shell;
        public bool Fullscreen;
        public int QuitCalls;

        public Stage() : this(null)
        {
        }

        public Stage(AppStatus initial) : this(initial, null)
        {
        }

        /// <summary>prepare runs on the fake app before the picture is built (to script what it will answer).</summary>
        public Stage(AppStatus initial, Action<FakeAppController> prepare)
        {
            if (initial != null) App.Set(initial);
            if (prepare != null) prepare(App);
            UiServices services = new UiServices();
            services.Controller = App;
            services.Clock = Clock;
            services.Clipboard = Clipboard;
            services.Files = Files;
            services.Ui = Ui;
            services.Quit = delegate { QuitCalls++; };
            services.ToggleFullscreen = delegate { Fullscreen = !Fullscreen; };
            services.IsFullscreen = delegate { return Fullscreen; };
            Shell = new ShellView(services);
            Pump();
        }

        public static string ScreensFolder
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "screens"); }
        }

        public PageId PageNow { get { return Shell.CurrentPageId; } }

        public T Page<T>() where T : UiPage
        {
            T page = Shell.CurrentPage as T;
            if (page == null)
            {
                throw new CheckFailedException("Expected page " + typeof(T).Name + " but " + Shell.CurrentPageId + " is showing.");
            }
            return page;
        }

        public T Overlay<T>() where T : Overlay
        {
            T overlay = Shell.CurrentOverlay as T;
            if (overlay == null) throw new CheckFailedException("Expected dialog " + typeof(T).Name + " but it is not showing.");
            return overlay;
        }

        public NavButton Focused
        {
            get
            {
                NavSurface top = Shell.Top;
                return top == null ? null : top.Scope.Current as NavButton;
            }
        }

        public string FocusedText
        {
            get
            {
                NavButton button = Focused;
                return button == null ? "" : button.Text;
            }
        }

        public void Pump()
        {
            Ui.Pump();
            Shell.EnsureLayout();
        }

        public void Set(AppStatus status)
        {
            App.Set(status);
            Pump();
        }

        public void Say(UiMessageKind kind, string text)
        {
            App.Say(kind, text);
            Pump();
        }

        public void Key(NavKey key)
        {
            Shell.Nav(key, InputKind.Keyboard);
            Pump();
        }

        public void Pad(NavKey key)
        {
            Shell.Nav(key, InputKind.Pad);
            Pump();
        }

        public void Keys(params NavKey[] keys)
        {
            for (int i = 0; i < keys.Length; i++) Key(keys[i]);
        }

        public void Type(string text)
        {
            Shell.TypeText(text);
            Pump();
        }

        public void Edit(EditKey key)
        {
            Shell.Edit(key);
            Pump();
        }

        public void Tab(int delta)
        {
            Shell.Step(delta);
            Pump();
        }

        public void Advance(long ms)
        {
            Clock.Advance(ms);
            Shell.Tick();
            Pump();
        }

        /// <summary>Moves the highlight to this button the way a mouse would.</summary>
        public void Point(NavButton button)
        {
            NavSurface top = Shell.Top;
            top.Scope.Focus(button);
            Pump();
        }

        /// <summary>Points at a button and chooses it.</summary>
        public void Click(NavButton button)
        {
            Point(button);
            if (Focused != button) throw new CheckFailedException("Button '" + button.Text + "' cannot be chosen right now.");
            Key(NavKey.Accept);
        }

        /// <summary>Renders the picture to out/Ui/screens/name.png and returns the path.</summary>
        public string Render(string name)
        {
            Pump();
            RenderTargetBitmap bitmap = new RenderTargetBitmap((int)Theme.ScreenWidth, (int)Theme.ScreenHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(Shell);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(ScreensFolder);
            string path = Path.Combine(ScreensFolder, name + ".png");
            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                encoder.Save(stream);
            }
            return path;
        }

        /// <summary>Every piece of text the picture shows right now, one per line.</summary>
        public string AllText()
        {
            Pump();
            return LayoutAudit.AllText(Shell);
        }

        /// <summary>The mouse moves onto a button and clicks it (real mouse events, no window needed).</summary>
        public void MouseClick(NavButton button)
        {
            System.Windows.Input.MouseEventArgs enter = new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0);
            enter.RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent;
            button.RaiseEvent(enter);
            System.Windows.Input.MouseButtonEventArgs up = new System.Windows.Input.MouseButtonEventArgs(
                System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left);
            up.RoutedEvent = UIElement.MouseLeftButtonUpEvent;
            button.RaiseEvent(up);
            Shell.NoteInput(InputKind.Mouse);
            Pump();
        }

        /// <summary>The mouse moves onto a button without clicking.</summary>
        public void MouseHover(NavButton button)
        {
            System.Windows.Input.MouseEventArgs enter = new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0);
            enter.RoutedEvent = System.Windows.Input.Mouse.MouseEnterEvent;
            button.RaiseEvent(enter);
            Pump();
        }

        /// <summary>Renders, audits and fails the test when the layout has a problem.</summary>
        public void Shoot(string name)
        {
            string path = Render(name);
            FileInfo info = new FileInfo(path);
            Check.True(info.Exists && info.Length > 4000, name + ".png was written and is not blank");
            List<string> problems = LayoutAudit.Run(Shell);
            string words = LayoutAudit.AllText(Shell);
            if (words.Contains("203.0.113") || words.Contains("47820") && !words.Contains("port 47820"))
            {
                problems.Add("an address is on screen");
            }
            if (problems.Count > 0)
            {
                throw new CheckFailedException(name + ": " + problems.Count + " layout problem(s): " + string.Join(" || ", problems.ToArray()));
            }
        }
    }

    /// <summary>
    /// Looks for text that would be cut off, pushed off screen, clipped by its box or printed over
    /// other text. It reads the laid-out visual tree, so it needs no window and no eyes.
    /// </summary>
    internal static class LayoutAudit
    {
        private sealed class Piece
        {
            public TextBlock Block;
            public Rect Bounds;
            public string Group;
        }

        public static List<string> Run(ShellView shell)
        {
            shell.EnsureLayout();
            List<string> problems = new List<string>();
            List<Piece> pieces = new List<Piece>();
            Collect(shell, shell, shell.PageHost, "page", pieces);
            Collect(shell, shell, shell.HintHost, "page", pieces);
            Collect(shell, shell, shell.OverlayHost, "dialog", pieces);
            Collect(shell, shell, shell.ToastHost, "toasts", pieces);

            Rect screen = new Rect(0, 0, Theme.ScreenWidth, Theme.ScreenHeight);
            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                string label = Label(piece);
                if (!Inside(screen, piece.Bounds, 0.6)) problems.Add("off screen: " + label + " at " + Show(piece.Bounds));
                string cut = CutOff(piece.Block);
                if (cut != null) problems.Add(cut + ": " + label);
                string clipped = ClippedBy(shell, piece);
                if (clipped != null) problems.Add("sticks out of its " + clipped + ": " + label);
            }
            for (int i = 0; i < pieces.Count; i++)
            {
                for (int j = i + 1; j < pieces.Count; j++)
                {
                    if (pieces[i].Group != pieces[j].Group) continue;
                    Rect a = Ink(pieces[i].Bounds);
                    Rect b = Ink(pieces[j].Bounds);
                    a.Intersect(b);
                    if (a.IsEmpty || a.Width < 1.5 || a.Height < 1.5) continue;
                    problems.Add("overlap: " + Label(pieces[i]) + " <> " + Label(pieces[j]));
                }
            }

            // Every button the highlight can land on must be fully on screen.
            NavSurface top = shell.Top;
            if (top != null)
            {
                for (int i = 0; i < top.Scope.Items.Count; i++)
                {
                    INavItem item = top.Scope.Items[i];
                    if (!item.CanFocus || !Shown(item.Element, shell)) continue;
                    Rect bounds = BoundsIn(item.Element, shell);
                    if (!Inside(screen, bounds, 0.6)) problems.Add("button off screen at " + Show(bounds));
                    if (bounds.Width < 24 || bounds.Height < 24) problems.Add("button too small to hit at " + Show(bounds));
                }
            }
            return problems;
        }

        /// <summary>Counts the text pieces a picture shows (so a test can prove the audit looked at something).</summary>
        public static int CountText(ShellView shell)
        {
            shell.EnsureLayout();
            List<Piece> pieces = new List<Piece>();
            Collect(shell, shell, shell, "all", pieces);
            return pieces.Count;
        }

        public static string AllText(ShellView shell)
        {
            shell.EnsureLayout();
            List<Piece> pieces = new List<Piece>();
            Collect(shell, shell, shell, "all", pieces);
            System.Text.StringBuilder all = new System.Text.StringBuilder();
            for (int i = 0; i < pieces.Count; i++) all.AppendLine(pieces[i].Block.Text);
            return all.ToString();
        }

        private static void Collect(ShellView shell, DependencyObject rootOfGroup, DependencyObject node, string group, List<Piece> pieces)
        {
            UIElement ui = node as UIElement;
            if (ui != null && (ui.Visibility != Visibility.Visible || ui.Opacity <= 0.01)) return;
            TextBlock block = node as TextBlock;
            if (block != null)
            {
                if (!string.IsNullOrEmpty(block.Text) && block.Text.Trim().Length > 0 && Shown(block, shell))
                {
                    Piece piece = new Piece();
                    piece.Block = block;
                    piece.Bounds = BoundsIn(block, shell);
                    piece.Group = group;
                    pieces.Add(piece);
                }
                return;
            }
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                Collect(shell, rootOfGroup, VisualTreeHelper.GetChild(node, i), group, pieces);
            }
        }

        private static bool Shown(FrameworkElement element, ShellView shell)
        {
            DependencyObject walk = element;
            while (walk != null)
            {
                UIElement ui = walk as UIElement;
                if (ui != null && ui.Visibility != Visibility.Visible) return false;
                if (walk == shell) return true;
                walk = VisualTreeHelper.GetParent(walk);
            }
            return false;
        }

        private static Rect BoundsIn(FrameworkElement element, Visual ancestor)
        {
            return element.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        }

        private static bool Inside(Rect outer, Rect inner, double slack)
        {
            return inner.Left >= outer.Left - slack && inner.Top >= outer.Top - slack
                && inner.Right <= outer.Right + slack && inner.Bottom <= outer.Bottom + slack;
        }

        /// <summary>The box minus the empty line-spacing above and below the letters.</summary>
        private static Rect Ink(Rect bounds)
        {
            double trim = Math.Min(3, bounds.Height / 5);
            return new Rect(bounds.X + 0.5, bounds.Y + trim, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 2 * trim));
        }

        private static string CutOff(TextBlock block)
        {
            if (Theme.TrimOk.Equals(block.Tag)) return null;
            Typeface typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch);
            FormattedText text = new FormattedText(block.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface,
                block.FontSize, Brushes.White, 1.0);
            double width = block.ActualWidth - block.Padding.Left - block.Padding.Right;
            double height = block.ActualHeight - block.Padding.Top - block.Padding.Bottom;
            if (block.TextWrapping == TextWrapping.NoWrap)
            {
                if (text.WidthIncludingTrailingWhitespace > width + 1.0)
                {
                    return "cut off (needs " + Math.Round(text.WidthIncludingTrailingWhitespace) + " wide, has " + Math.Round(width) + ")";
                }
                return null;
            }
            if (width <= 1) return "cut off (no width)";
            // A block sized to its own text is rounded to whole pixels; do not call that a second line.
            text.MaxTextWidth = width + 1.5;
            if (!double.IsNaN(block.LineHeight) && block.LineHeight > 0) text.LineHeight = block.LineHeight;
            if (text.Height > height + 2.0)
            {
                return "cut off (needs " + Math.Round(text.Height) + " high, has " + Math.Round(height) + ")";
            }
            return null;
        }

        /// <summary>Names the first ancestor whose box the text sticks out of, or null.</summary>
        private static string ClippedBy(ShellView shell, Piece piece)
        {
            DependencyObject walk = VisualTreeHelper.GetParent(piece.Block);
            while (walk != null && walk != shell)
            {
                FrameworkElement element = walk as FrameworkElement;
                if (element != null && !(element is Canvas) && element.ActualWidth > 0 && element.ActualHeight > 0)
                {
                    Rect box = BoundsIn(element, shell);
                    if (!Inside(box, piece.Bounds, 1.5))
                    {
                        return element.GetType().Name + " " + Show(box) + " with text at " + Show(piece.Bounds);
                    }
                }
                walk = VisualTreeHelper.GetParent(walk);
            }
            return null;
        }

        private static string Label(Piece piece)
        {
            string text = piece.Block.Text;
            if (text.Length > 42) text = text.Substring(0, 42) + "...";
            return "'" + text + "'";
        }

        private static string Show(Rect rect)
        {
            if (rect.IsEmpty) return "(nowhere)";
            return "(" + Math.Round(rect.X) + "," + Math.Round(rect.Y) + " " + Math.Round(rect.Width) + "x" + Math.Round(rect.Height) + ")";
        }
    }
}
