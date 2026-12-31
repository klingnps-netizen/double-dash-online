using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Ddo.Ui
{
    /// <summary>
    /// The window: scales the 1280 x 720 picture to whatever size it has, turns keys into steps,
    /// reads the controller sixty times a second - but only while this window is the focused one,
    /// because the same controller also drives the game - and toggles full screen with F11.
    /// </summary>
    internal sealed class MainWindow : Window
    {
        private readonly IAppController controller;
        private readonly ShellView shell;
        private readonly XInputPad pad;
        private readonly PadRepeater repeater;
        private readonly DispatcherTimer timer;
        private readonly List<NavKey> steps = new List<NavKey>();
        private bool fullscreen;
        private WindowState stateBefore = WindowState.Normal;
        private bool shutDown;

        public MainWindow(IAppController controller) : this(controller, null)
        {
        }

        /// <summary>clipboardOrNull: a private clipboard for scripted runs, so a test never touches the player's own.</summary>
        public MainWindow(IAppController controller, IClipboardService clipboardOrNull)
        {
            if (controller == null) throw new ArgumentNullException("controller");
            this.controller = controller;
            IClock clock = new SystemClock();

            Title = UiTexts.WindowTitle;
            Background = Brushes.Black;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            MinWidth = 720;
            MinHeight = 440;
            AllowDrop = true;
            Focusable = true;
            UseLayoutRounding = true;
            SizeToWorkArea();

            UiServices services = new UiServices();
            services.Controller = controller;
            services.Clock = clock;
            services.Clipboard = clipboardOrNull ?? new WindowsClipboard();
            services.Files = new WindowsFilePicker(this);
            services.Ui = new DispatcherUiThread(Dispatcher);
            services.Quit = Close;
            services.ToggleFullscreen = ToggleFullscreen;
            services.IsFullscreen = delegate { return fullscreen; };

            shell = new ShellView(services);
            Viewbox box = new Viewbox();
            box.Stretch = Stretch.Uniform;
            box.Child = shell;
            Content = box;

            pad = new XInputPad(clock);
            repeater = new PadRepeater(clock);
            shell.SurfaceChanged += repeater.Reset;

            timer = new DispatcherTimer(DispatcherPriority.Input);
            timer.Interval = TimeSpan.FromMilliseconds(16);
            timer.Tick += OnTimer;
            Loaded += delegate
            {
                Focus();
                timer.Start();
                // The window's own full screen is remembered between starts (AppSettings.WindowFullscreen).
                try
                {
                    AppSettings remembered = controller.GetSettings();
                    if (remembered != null && remembered.WindowFullscreen && !fullscreen) ToggleFullscreen();
                }
                catch (Exception)
                {
                }
            };
            Activated += delegate { repeater.Reset(); };
            Deactivated += delegate { repeater.Reset(); };
            Closed += delegate { ShutDownOnce(); };
        }

        public ShellView Shell { get { return shell; } }
        public bool IsFullscreen { get { return fullscreen; } }

        public void ToggleFullscreen()
        {
            if (!fullscreen)
            {
                stateBefore = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
                fullscreen = true;
                // Borderless first, then maximise: in that order the window also covers the taskbar.
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
            }
            else
            {
                fullscreen = false;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                WindowState = stateBefore;
            }
            RememberFullscreen();
        }

        private void RememberFullscreen()
        {
            try
            {
                AppSettings settings = controller.GetSettings();
                if (settings == null || settings.WindowFullscreen == fullscreen) return;
                settings.WindowFullscreen = fullscreen;
                controller.SaveSettings(settings);
            }
            catch (Exception)
            {
                // Remembering is a nicety; the window must still switch.
            }
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            ModifierKeys modifiers = Keyboard.Modifiers;
            bool alt = (modifiers & ModifierKeys.Alt) != 0;
            bool control = (modifiers & ModifierKeys.Control) != 0;
            bool shift = (modifiers & ModifierKeys.Shift) != 0;

            if (key == Key.F11 || (alt && (key == Key.Enter || key == Key.Return)))
            {
                ToggleFullscreen();
                e.Handled = true;
                return;
            }
            if (alt) return;
            if (control)
            {
                if (key == Key.V)
                {
                    shell.Edit(EditKey.Paste);
                    e.Handled = true;
                }
                else if (key == Key.C)
                {
                    shell.Edit(EditKey.Copy);
                    e.Handled = true;
                }
                return;
            }

            switch (key)
            {
                case Key.Up: shell.Nav(NavKey.Up, InputKind.Keyboard); break;
                case Key.Down: shell.Nav(NavKey.Down, InputKind.Keyboard); break;
                case Key.Left: shell.Nav(NavKey.Left, InputKind.Keyboard); break;
                case Key.Right: shell.Nav(NavKey.Right, InputKind.Keyboard); break;
                case Key.Enter: shell.Nav(NavKey.Accept, InputKind.Keyboard); break;
                case Key.Escape: shell.Nav(NavKey.Back, InputKind.Keyboard); break;
                case Key.Tab: shell.Step(shift ? -1 : 1); break;
                case Key.Back: shell.Edit(EditKey.Backspace); break;
                case Key.Delete: shell.Edit(EditKey.Delete); break;
                case Key.Home: shell.Edit(EditKey.Home); break;
                case Key.End: shell.Edit(EditKey.End); break;
                case Key.Insert:
                    if (!shift) return;
                    shell.Edit(EditKey.Paste);
                    break;
                case Key.Space:
                    // On a page that takes typing, Space is a character (it arrives as text input).
                    if (shell.WantsText) return;
                    shell.Nav(NavKey.Accept, InputKind.Keyboard);
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }

        protected override void OnPreviewTextInput(TextCompositionEventArgs e)
        {
            base.OnPreviewTextInput(e);
            if (string.IsNullOrEmpty(e.Text)) return;
            shell.TypeText(e.Text);
            e.Handled = true;
        }

        protected override void OnPreviewMouseMove(MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);
            shell.NoteInput(InputKind.Mouse);
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        protected override void OnDrop(DragEventArgs e)
        {
            base.OnDrop(e);
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0) shell.DropFile(files[0]);
            e.Handled = true;
        }

        private void OnTimer(object sender, EventArgs e)
        {
            shell.Tick();
            steps.Clear();
            // No controller handling while another window (the game!) has the focus.
            bool focused = IsActive && WindowState != WindowState.Minimized;
            // The private Dolphin profile reads the controller even when its window is not in front
            // (DESIGN 7.7.5), so while the game is open a press here would ALSO act in the game. One
            // owner at a time: while the game is open the controller belongs to the game, and this
            // window is driven by keyboard and mouse. ShellView says so when the game opens.
            bool padHere = focused && !GameIsOpen();
            PadSample sample = padHere ? pad.Read() : new PadSample();
            repeater.Update(sample, padHere, steps);
            for (int i = 0; i < steps.Count; i++)
            {
                shell.Nav(steps[i], InputKind.Pad);
            }
        }

        private bool GameIsOpen()
        {
            try
            {
                AppStatus status = controller.Status;
                return status != null && ShellView.GameIsOpen(status.Game);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void SizeToWorkArea()
        {
            Rect work = SystemParameters.WorkArea;
            double scale = Math.Min(1.0, Math.Min((work.Width - 60) / Theme.ScreenWidth, (work.Height - 90) / Theme.ScreenHeight));
            if (scale < 0.5) scale = 0.5;
            Width = Math.Round(Theme.ScreenWidth * scale) + 2 * SystemParameters.ResizeFrameVerticalBorderWidth + 8;
            Height = Math.Round(Theme.ScreenHeight * scale) + SystemParameters.CaptionHeight + 2 * SystemParameters.ResizeFrameHorizontalBorderHeight + 8;
        }

        private void ShutDownOnce()
        {
            if (shutDown) return;
            shutDown = true;
            timer.Stop();
            shell.Detach();
            try
            {
                controller.Shutdown();
            }
            catch (Exception)
            {
                // Closing must always succeed; the controller logs its own problems.
            }
        }
    }
}
