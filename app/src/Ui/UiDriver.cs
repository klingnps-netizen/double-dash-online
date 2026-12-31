using System;
using System.Collections.Generic;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ddo.Ui
{
    /// <summary>
    /// A test hook: drives the real window the way a player would, from another thread. Every call
    /// runs on the window's thread and returns when it is done. It goes through the same code as a
    /// key press, a typed character, a dropped file or the Paste key - nothing is short-cut.
    /// Used by the app's scripted test mode (DoubleDashOnline.exe --script ...), never by players.
    /// </summary>
    public interface IUiDriver
    {
        /// <summary>The page showing now ("Setup", "MainMenu", "Online", "Join", "Busy", "Lobby", "InGame", "ConnectionTest", "Settings"), with "+Dialog" when a question or the name keyboard is open.</summary>
        string Page { get; }
        /// <summary>The label of everything the highlight can sit on; a button that cannot be chosen now ends with " (off)".</summary>
        string[] Buttons { get; }
        /// <summary>Every piece of text the window shows now, one per line.</summary>
        string ScreenText { get; }
        /// <summary>The scripted run's private clipboard (the player's real clipboard is never touched).</summary>
        string Clipboard { get; set; }
        /// <summary>Moves the highlight to the button with this label (exact match first, then "contains") and chooses it. False if there is none or it is off.</summary>
        bool Press(string label);
        /// <summary>up, down, left, right, accept, back, paste, copy, backspace, tab.</summary>
        bool Key(string name);
        void Type(string text);
        /// <summary>A file dragged onto the window.</summary>
        void Drop(string path);
        void Close();
    }

    /// <summary>A clipboard that lives in memory.</summary>
    internal sealed class MemoryClipboard : IClipboardService
    {
        private readonly object gate = new object();
        private string text;

        public bool SetText(string value)
        {
            lock (gate) { text = value; }
            return true;
        }

        public string GetText()
        {
            lock (gate) { return text; }
        }
    }

    internal sealed class WindowDriver : IUiDriver
    {
        private readonly MainWindow window;
        private readonly MemoryClipboard clipboard;
        private readonly Dispatcher dispatcher;

        public WindowDriver(MainWindow window, MemoryClipboard clipboard)
        {
            this.window = window;
            this.clipboard = clipboard;
            dispatcher = window.Dispatcher;
        }

        private T On<T>(Func<T> work)
        {
            if (dispatcher.CheckAccess()) return work();
            try
            {
                return (T)dispatcher.Invoke(DispatcherPriority.Background, work);
            }
            catch (System.Threading.Tasks.TaskCanceledException)
            {
                return default(T);
            }
            catch (InvalidOperationException)
            {
                return default(T);      // the window is closing
            }
        }

        public string Page
        {
            get
            {
                return On<string>(delegate
                {
                    ShellView shell = window.Shell;
                    return shell.CurrentPageId.ToString() + (shell.CurrentOverlay != null ? "+Dialog" : "");
                }) ?? "";
            }
        }

        public string[] Buttons
        {
            get
            {
                return On<string[]>(delegate
                {
                    List<string> names = new List<string>();
                    NavSurface top = window.Shell.Top;
                    if (top == null) return names.ToArray();
                    window.Shell.EnsureLayout();
                    IList<INavItem> items = top.Scope.Items;
                    for (int i = 0; i < items.Count; i++)
                    {
                        NavButton button = items[i] as NavButton;
                        if (button == null)
                        {
                            names.Add("[" + items[i].GetType().Name + "]" + (items[i].CanFocus ? "" : " (off)"));
                            continue;
                        }
                        if (!IsShown(button)) continue;
                        names.Add((button.Text ?? "") + (button.CanFocus ? "" : " (off)"));
                    }
                    return names.ToArray();
                }) ?? new string[0];
            }
        }

        public string ScreenText
        {
            get
            {
                return On<string>(delegate
                {
                    window.Shell.EnsureLayout();
                    StringBuilder sb = new StringBuilder();
                    Collect(window.Shell, sb);
                    return sb.ToString();
                }) ?? "";
            }
        }

        public string Clipboard
        {
            get { return clipboard.GetText(); }
            set { clipboard.SetText(value); }
        }

        public bool Press(string label)
        {
            if (string.IsNullOrEmpty(label)) return false;
            return On<bool>(delegate
            {
                ShellView shell = window.Shell;
                NavSurface top = shell.Top;
                if (top == null) return false;
                shell.EnsureLayout();
                NavButton pick = Find(top, label, true) ?? Find(top, label, false);
                if (pick == null || !pick.CanFocus) return false;
                top.Scope.Focus(pick);
                if (top.Scope.Current != pick) return false;
                shell.Nav(NavKey.Accept, InputKind.Keyboard);
                return true;
            });
        }

        public bool Key(string name)
        {
            string key = (name ?? "").Trim().ToLowerInvariant();
            return On<bool>(delegate
            {
                ShellView shell = window.Shell;
                switch (key)
                {
                    case "up": shell.Nav(NavKey.Up, InputKind.Keyboard); return true;
                    case "down": shell.Nav(NavKey.Down, InputKind.Keyboard); return true;
                    case "left": shell.Nav(NavKey.Left, InputKind.Keyboard); return true;
                    case "right": shell.Nav(NavKey.Right, InputKind.Keyboard); return true;
                    case "accept": shell.Nav(NavKey.Accept, InputKind.Keyboard); return true;
                    case "back": shell.Nav(NavKey.Back, InputKind.Keyboard); return true;
                    case "paste": shell.Edit(EditKey.Paste); return true;
                    case "copy": shell.Edit(EditKey.Copy); return true;
                    case "backspace": shell.Edit(EditKey.Backspace); return true;
                    case "tab": shell.Step(1); return true;
                    default: return false;
                }
            });
        }

        public void Type(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            On<bool>(delegate
            {
                // One character at a time, as a keyboard sends them.
                for (int i = 0; i < text.Length; i++) window.Shell.TypeText(text.Substring(i, 1));
                return true;
            });
        }

        public void Drop(string path)
        {
            On<bool>(delegate
            {
                window.Shell.DropFile(path);
                return true;
            });
        }

        public void Close()
        {
            try
            {
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { window.Close(); }));
            }
            catch (Exception)
            {
            }
        }

        private static NavButton Find(NavSurface top, string label, bool exact)
        {
            IList<INavItem> items = top.Scope.Items;
            for (int i = 0; i < items.Count; i++)
            {
                NavButton button = items[i] as NavButton;
                if (button == null || !IsShown(button)) continue;
                string text = button.Text ?? "";
                bool hit = exact
                    ? string.Equals(text, label, StringComparison.OrdinalIgnoreCase)
                    : text.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0;
                if (hit) return button;
            }
            return null;
        }

        private static bool IsShown(FrameworkElement element)
        {
            DependencyObject walk = element;
            while (walk != null)
            {
                UIElement ui = walk as UIElement;
                if (ui != null && ui.Visibility != Visibility.Visible) return false;
                walk = VisualTreeHelper.GetParent(walk);
            }
            return true;
        }

        private static void Collect(DependencyObject node, StringBuilder sb)
        {
            UIElement ui = node as UIElement;
            if (ui != null && ui.Visibility != Visibility.Visible) return;
            TextBlock block = node as TextBlock;
            if (block != null)
            {
                if (!string.IsNullOrEmpty(block.Text) && block.Opacity > 0.01) sb.Append(block.Text).Append('\n');
                return;
            }
            int count = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++) Collect(VisualTreeHelper.GetChild(node, i), sb);
        }
    }
}
