using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Ddo.Ui
{
    /// <summary>The clipboard, behind an interface so tests never touch the real one.</summary>
    internal interface IClipboardService
    {
        /// <summary>False if the clipboard could not be written (another program holds it).</summary>
        bool SetText(string text);
        /// <summary>"" when there is no text.</summary>
        string GetText();
    }

    /// <summary>The Windows "open file" dialog, behind an interface so tests can answer for it.</summary>
    internal interface IFilePicker
    {
        /// <summary>The chosen file's full path, or null if the player cancelled.</summary>
        string PickFile(string title, string filter);
    }

    /// <summary>How work gets onto and off the window's thread.</summary>
    internal interface IUiThread
    {
        /// <summary>Runs the action on the window's thread, later (never inside the caller).</summary>
        void Post(Action action);
        /// <summary>Runs work off the window's thread, then done on it.</summary>
        void RunInBackground(Action work, Action done);
    }

    /// <summary>Everything the pages need from outside, in one bag. Tests fill it with fakes.</summary>
    internal sealed class UiServices
    {
        public IAppController Controller;
        public IClock Clock;
        public IClipboardService Clipboard;
        public IFilePicker Files;
        public IUiThread Ui;
        /// <summary>Closes the window (the Quit entry).</summary>
        public Action Quit;
        public Action ToggleFullscreen;
        public Func<bool> IsFullscreen;
    }

    internal sealed class WindowsClipboard : IClipboardService
    {
        public bool SetText(string text)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(text ?? "", true);
                    return true;
                }
                catch (COMException)
                {
                    Thread.Sleep(30);
                }
                catch (ExternalException)
                {
                    Thread.Sleep(30);
                }
            }
            return false;
        }

        public string GetText()
        {
            try
            {
                return System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : "";
            }
            catch (COMException)
            {
                return "";
            }
            catch (ExternalException)
            {
                return "";
            }
        }
    }

    internal sealed class WindowsFilePicker : IFilePicker
    {
        private readonly Window owner;

        public WindowsFilePicker(Window owner)
        {
            this.owner = owner;
        }

        public string PickFile(string title, string filter)
        {
            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog();
            dialog.Title = title;
            dialog.Filter = filter;
            dialog.CheckFileExists = true;
            dialog.Multiselect = false;
            bool? picked = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
            return picked == true ? dialog.FileName : null;
        }
    }

    internal sealed class DispatcherUiThread : IUiThread
    {
        private readonly Dispatcher dispatcher;

        public DispatcherUiThread(Dispatcher dispatcher)
        {
            this.dispatcher = dispatcher;
        }

        public void Post(Action action)
        {
            if (action == null || dispatcher.HasShutdownStarted) return;
            dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }

        public void RunInBackground(Action work, Action done)
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    if (work != null) work();
                }
                catch (Exception)
                {
                    // The page shows "nothing found" for a job that failed; it must still be told the job ended.
                }
                Post(done);
            });
        }
    }

    /// <summary>What a page may ask of the window around it.</summary>
    internal interface IShellHost
    {
        AppStatus Status { get; }
        /// <summary>The player's display name from the settings, cleaned.</summary>
        string PlayerName { get; }
        /// <summary>What to do when the game that is open has no controller; "" when all is well.</summary>
        string ControllerNote { get; }
        IList<HistoryEntry> History { get; }
        void Go(PageId page);
        void Back();
        void Toast(UiMessageKind kind, string text);
        void Confirm(string title, string text, string yesLabel, string noLabel, bool danger, Action onYes);
        void EditText(string title, string prompt, string initial, int maxLength, Action<string> onDone);
        void RefreshHints();
    }

    /// <summary>
    /// Anything that takes input: a page or a dialog. It owns a highlight (FocusScope) and gets the
    /// navigation steps, typed text and editing keys while it is on top.
    /// </summary>
    internal abstract class NavSurface : Grid
    {
        protected readonly UiServices Services;
        protected readonly IShellHost Shell;
        public readonly FocusScope Scope;

        protected NavSurface(UiServices services, IShellHost shell)
        {
            Services = services;
            Shell = shell;
            Scope = new FocusScope(this);
        }

        /// <summary>True if the step did something.</summary>
        public virtual bool OnNav(NavKey key)
        {
            switch (key)
            {
                case NavKey.Up:
                case NavKey.Down:
                case NavKey.Left:
                case NavKey.Right:
                    return Scope.Move(key);
                case NavKey.Accept:
                    return Scope.Activate();
                default:
                    return false;
            }
        }

        /// <summary>Typed characters (never control characters). True if they were used.</summary>
        public virtual bool OnText(string text)
        {
            return false;
        }

        public virtual bool OnEdit(EditKey key)
        {
            return false;
        }

        /// <summary>True while typing should go to this surface, so Space is a character and not "choose".</summary>
        public virtual bool WantsText { get { return false; } }

        public virtual void OnTick(long nowMs)
        {
        }

        public virtual void OnStatus(AppStatus status)
        {
        }

        public virtual void GetHints(List<HintItem> hints)
        {
            hints.Add(new HintItem(NavKey.Up, UiTexts.HintMove));
            hints.Add(new HintItem(NavKey.Accept, UiTexts.HintChoose));
        }

        /// <summary>Adds a button to this surface's highlight.</summary>
        protected T Nav<T>(T button) where T : NavButton
        {
            Scope.Add(button);
            return button;
        }

        protected static RowDefinition Row(double pixels)
        {
            RowDefinition row = new RowDefinition();
            row.Height = new GridLength(pixels);
            return row;
        }

        protected static RowDefinition RowAuto()
        {
            RowDefinition row = new RowDefinition();
            row.Height = GridLength.Auto;
            return row;
        }

        protected static RowDefinition RowStar()
        {
            RowDefinition row = new RowDefinition();
            row.Height = new GridLength(1, GridUnitType.Star);
            return row;
        }

        protected static ColumnDefinition Col(double pixels)
        {
            ColumnDefinition column = new ColumnDefinition();
            column.Width = new GridLength(pixels);
            return column;
        }

        protected static ColumnDefinition ColAuto()
        {
            ColumnDefinition column = new ColumnDefinition();
            column.Width = GridLength.Auto;
            return column;
        }

        protected static ColumnDefinition ColStar()
        {
            ColumnDefinition column = new ColumnDefinition();
            column.Width = new GridLength(1, GridUnitType.Star);
            return column;
        }

        protected static T Place<T>(Grid grid, T child, int row, int column) where T : UIElement
        {
            Grid.SetRow(child, row);
            Grid.SetColumn(child, column);
            grid.Children.Add(child);
            return child;
        }
    }

    /// <summary>One screen of the app.</summary>
    internal abstract class UiPage : NavSurface
    {
        protected UiPage(UiServices services, IShellHost shell) : base(services, shell)
        {
            Margin = new Thickness(56, 38, 56, 54);
        }

        public abstract PageId Id { get; }

        /// <summary>The page was just put on screen.</summary>
        public virtual void OnEnter()
        {
        }

        public virtual void OnLeave()
        {
        }

        /// <summary>A one-off sentence from the app (also shown as a toast by the window).</summary>
        public virtual void OnMessage(UiMessage message)
        {
        }

        /// <summary>B / Esc. True if the page dealt with it; false lets the window go to the parent page.</summary>
        public virtual bool OnBack()
        {
            return false;
        }

        /// <summary>A room on the home network answered FindLanRooms.</summary>
        public virtual void OnLanRoom(LanRoomEntry room)
        {
        }

        /// <summary>A file was dropped on the window. True if the page used it.</summary>
        public virtual bool OnDropFile(string path)
        {
            return false;
        }

        /// <summary>The standard page head: a yellow slash, the title and one line under it. Returns the panel.</summary>
        protected StackPanel BuildHeader(string title, string subtitle, out TextBlock titleBlock, out TextBlock subtitleBlock)
        {
            Border slash = new Border();
            slash.Width = 10;
            slash.Height = 38;
            slash.Background = Theme.AccentBrush;
            slash.Margin = new Thickness(0, 0, 14, 0);
            slash.RenderTransform = new System.Windows.Media.SkewTransform(-14, 0);
            slash.VerticalAlignment = VerticalAlignment.Center;

            titleBlock = Theme.Heading(title, 42, Theme.TextBrush);
            StackPanel line = new StackPanel();
            line.Orientation = Orientation.Horizontal;
            line.Children.Add(slash);
            line.Children.Add(titleBlock);

            subtitleBlock = Theme.Text(subtitle, 17, Theme.Text2Brush);
            subtitleBlock.Margin = new Thickness(0, 4, 0, 0);
            subtitleBlock.TextWrapping = TextWrapping.Wrap;

            StackPanel head = new StackPanel();
            head.Children.Add(line);
            head.Children.Add(subtitleBlock);
            return head;
        }
    }
}
