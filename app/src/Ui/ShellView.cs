using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Ddo.Ui
{
    /// <summary>
    /// The whole picture at 1280 x 720: background, the current page, the hint bar, a dialog if one
    /// is open, and the toasts. It listens to the app (IAppController), decides which page shows,
    /// and hands every step, typed character and dropped file to the page or dialog on top.
    /// It does not need a window, so the self-tests build it, drive it and render it to PNG files.
    /// </summary>
    internal sealed class ShellView : Grid, IShellHost
    {
        private const int MaxHistory = 20;

        private readonly UiServices services;
        private readonly Grid pageHost = new Grid();
        private readonly Grid overlayHost = new Grid();
        private readonly HintBar hintBar = new HintBar();
        private readonly ToastLayer toastLayer = new ToastLayer();
        private readonly ToastQueue toasts = new ToastQueue();
        private readonly Dictionary<PageId, UiPage> pages = new Dictionary<PageId, UiPage>();
        private readonly List<HistoryEntry> history = new List<HistoryEntry>();
        private AppStatus status;
        private UiPage current;
        private Overlay overlay;
        private PageId localPage = PageId.MainMenu;
        private InputKind inputKind = InputKind.Keyboard;
        private string hintSignature;
        private int statusPending;
        private bool detached;
        private string controllerNote = "";
        private int gameStarts;

        /// <summary>A page or dialog appeared or went away: the controller reader ignores its next reading.</summary>
        public event Action SurfaceChanged;

        public ShellView(UiServices services)
        {
            if (services == null) throw new ArgumentNullException("services");
            if (services.Controller == null) throw new ArgumentNullException("services.Controller");
            this.services = services;
            Width = Theme.ScreenWidth;
            Height = Theme.ScreenHeight;
            ClipToBounds = true;
            UseLayoutRounding = true;

            hintBar.VerticalAlignment = VerticalAlignment.Bottom;
            Children.Add(new Backdrop());
            Children.Add(pageHost);
            Children.Add(hintBar);
            Children.Add(overlayHost);
            Children.Add(toastLayer);

            services.Controller.StatusChanged += OnControllerStatus;
            services.Controller.Message += OnControllerMessage;
            services.Controller.LanRoomSeen += OnControllerLanRoom;

            status = services.Controller.Status ?? new AppStatus();
            Show(Router.Resolve(status, localPage));
        }

        // ---- IShellHost -------------------------------------------------------------------------------

        public AppStatus Status { get { return status; } }
        public IList<HistoryEntry> History { get { return history; } }
        public string ControllerNote { get { return controllerNote; } }

        public string PlayerName
        {
            get
            {
                AppSettings settings = services.Controller.GetSettings();
                return Texts.CleanName(settings == null ? null : settings.PlayerName);
            }
        }

        public void Go(PageId page)
        {
            if (status.Phase != AppPhase.Ready || !Router.IsLocal(page)) return;
            localPage = page;
            if (current == null || current.Id != page) Show(page);
        }

        public void Back()
        {
            if (current == null) return;
            if (current.OnBack()) return;
            PageId parent = Router.BackOf(current.Id);
            if (parent != current.Id) Go(parent);
        }

        public void Toast(UiMessageKind kind, string text)
        {
            toasts.Add(kind, text, services.Clock.NowMs);
            toastLayer.Show(toasts.Items);
        }

        public void Confirm(string title, string text, string yesLabel, string noLabel, bool danger, Action onYes)
        {
            ShowOverlay(new ConfirmOverlay(services, this, title, text, yesLabel, noLabel, danger, onYes));
        }

        public void EditText(string title, string prompt, string initial, int maxLength, Action<string> onDone)
        {
            ShowOverlay(new TextEntryOverlay(services, this, title, prompt, initial, maxLength, onDone));
        }

        public void RefreshHints()
        {
            List<HintItem> hints = new List<HintItem>();
            NavSurface top = Top;
            if (top != null) top.GetHints(hints);
            StringBuilder signature = new StringBuilder();
            signature.Append((int)inputKind);
            for (int i = 0; i < hints.Count; i++)
            {
                signature.Append('|').Append((int)hints[i].Key).Append(hints[i].Text);
            }
            string text = signature.ToString();
            if (text == hintSignature) return;
            hintSignature = text;
            string right = UiTexts.KeyF11 + "  " + UiTexts.HintFullscreen + UiTexts.Dot + UiTexts.Version(services.Controller.AppVersion ?? Proto.AppVersion);
            hintBar.Set(hints, inputKind, right);
        }

        // ---- what the tests and the window look at ---------------------------------------------------------

        /// <summary>From the start of the game until it is gone the controller belongs to it.</summary>
        public static bool GameIsOpen(GameProcessState game)
        {
            return game == GameProcessState.Starting || game == GameProcessState.Running || game == GameProcessState.Stopping;
        }

        public UiPage CurrentPage { get { return current; } }
        public PageId CurrentPageId { get { return current == null ? PageId.MainMenu : current.Id; } }
        public Overlay CurrentOverlay { get { return overlay; } }
        public ToastQueue Toasts { get { return toasts; } }
        public InputKind LastInput { get { return inputKind; } }
        public FrameworkElement PageHost { get { return pageHost; } }
        public FrameworkElement OverlayHost { get { return overlayHost; } }
        public FrameworkElement ToastHost { get { return toastLayer; } }
        public FrameworkElement HintHost { get { return hintBar; } }

        /// <summary>The page or dialog that gets the input.</summary>
        public NavSurface Top
        {
            get
            {
                if (overlay != null) return overlay;
                return current;
            }
        }

        /// <summary>True while Space should type a space instead of choosing.</summary>
        public bool WantsText
        {
            get
            {
                NavSurface top = Top;
                return top != null && top.WantsText;
            }
        }

        // ---- from the app -------------------------------------------------------------------------------

        public void ApplyStatus(AppStatus next)
        {
            if (next == null) return;
            AppStatus old = status;
            status = next;
            if (next.Phase == AppPhase.InRoom && old.Phase != AppPhase.InRoom) history.Clear();
            if (next.Phase != AppPhase.InRoom) controllerNote = "";
            if (GameWasStarted(old.Game, next.Game)) LookForController();
            PageId target = Router.Resolve(next, localPage);
            if (current == null || target != current.Id)
            {
                Show(target);
            }
            else
            {
                current.OnStatus(next);
                current.Scope.EnsureValid();
            }
            if (overlay != null) overlay.OnStatus(next);
            RefreshHints();
        }

        public void ShowMessage(UiMessage message)
        {
            if (message == null || string.IsNullOrEmpty(message.Text)) return;
            if (status.Phase == AppPhase.InRoom)
            {
                HistoryEntry entry = new HistoryEntry();
                entry.Kind = message.Kind;
                entry.Text = message.Text;
                entry.AtMs = services.Clock.NowMs;
                history.Add(entry);
                while (history.Count > MaxHistory) history.RemoveAt(0);
            }
            Toast(message.Kind, message.Text);
            if (current == null) return;
            // A join that failed is explained on the Join page, even if the answer arrives while "Joining" still shows.
            UiPage join;
            if (message.Kind == UiMessageKind.Error && current.Id == PageId.Busy && pages.TryGetValue(PageId.Join, out join))
            {
                join.OnMessage(message);
            }
            current.OnMessage(message);
        }

        // ---- from the window (or a test) ------------------------------------------------------------------

        public void Nav(NavKey key, InputKind kind)
        {
            if (key == NavKey.None) return;
            NoteInput(kind);
            EnsureLayout();
            if (overlay != null)
            {
                if (key == NavKey.Back) overlay.Cancel();
                else overlay.OnNav(key);
                return;
            }
            if (current == null) return;
            if (key == NavKey.Back) Back();
            else current.OnNav(key);
        }

        /// <summary>Typed characters. Control characters are dropped here.</summary>
        public void TypeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            StringBuilder clean = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (!char.IsControl(text[i])) clean.Append(text[i]);
            }
            if (clean.Length == 0) return;
            NoteInput(InputKind.Keyboard);
            NavSurface top = Top;
            if (top != null) top.OnText(clean.ToString());
        }

        public void Edit(EditKey key)
        {
            NoteInput(InputKind.Keyboard);
            NavSurface top = Top;
            if (top != null) top.OnEdit(key);
        }

        /// <summary>Tab (+1) and Shift+Tab (-1).</summary>
        public void Step(int delta)
        {
            NoteInput(InputKind.Keyboard);
            EnsureLayout();
            NavSurface top = Top;
            if (top != null) top.Scope.Step(delta);
        }

        public void DropFile(string path)
        {
            if (overlay != null || current == null || string.IsNullOrEmpty(path)) return;
            if (!current.OnDropFile(path)) Toast(UiMessageKind.Info, UiTexts.DropNotHere);
        }

        /// <summary>Call about 60 times a second: toasts run out, pages animate.</summary>
        public void Tick()
        {
            long now = services.Clock.NowMs;
            if (toasts.Tick(now)) toastLayer.Show(toasts.Items);
            if (current != null) current.OnTick(now);
            if (overlay != null) overlay.OnTick(now);
        }

        public void NoteInput(InputKind kind)
        {
            if (kind == inputKind) return;
            inputKind = kind;
            RefreshHints();
        }

        /// <summary>Lays the picture out at 1280 x 720 when there is no window to do it (tests).</summary>
        public void EnsureLayout()
        {
            if (PresentationSource.FromVisual(this) == null)
            {
                Measure(new Size(Theme.ScreenWidth, Theme.ScreenHeight));
                Arrange(new Rect(0, 0, Theme.ScreenWidth, Theme.ScreenHeight));
            }
            UpdateLayout();
        }

        /// <summary>Stops listening to the app. Call when the window closes.</summary>
        public void Detach()
        {
            if (detached) return;
            detached = true;
            services.Controller.StatusChanged -= OnControllerStatus;
            services.Controller.Message -= OnControllerMessage;
            services.Controller.LanRoomSeen -= OnControllerLanRoom;
        }

        // ---- inside ---------------------------------------------------------------------------------------

        /// <summary>Status events are merged, so "starting" or "stopping" may never have been seen.</summary>
        private static bool GameWasStarted(GameProcessState before, GameProcessState now)
        {
            if (now == GameProcessState.Starting) return before != GameProcessState.Starting;
            return now == GameProcessState.Running && before != GameProcessState.Starting && before != GameProcessState.Running;
        }

        /// <summary>
        /// The game was just opened. From now on the controller drives the game - if Dolphin has one.
        /// The game window soon covers this one, so a missing controller is also kept for the lobby
        /// (ControllerNote) and for "What happened" on the match page.
        /// </summary>
        private void LookForController()
        {
            int number = ++gameStarts;
            DolphinInfo used = null;
            services.Ui.RunInBackground(
                delegate { used = services.Controller.CheckDolphin(null); },
                delegate
                {
                    if (detached || number != gameStarts || !GameIsOpen(status.Game)) return;
                    string problem = used != null && used.Ok ? used.Problem : null;
                    if (string.IsNullOrEmpty(problem))
                    {
                        controllerNote = "";
                        Toast(UiMessageKind.Info, UiTexts.PadBelongsToGame);
                    }
                    else
                    {
                        controllerNote = UiTexts.NoController(problem);
                        UiMessage message = new UiMessage();
                        message.Kind = UiMessageKind.Warning;
                        message.Text = controllerNote;
                        ShowMessage(message);
                    }
                    if (current != null) current.OnStatus(status);
                });
        }

        private void OnControllerStatus(AppStatus ignored)
        {
            // Events arrive on any thread and up to ten times a second; one pending refresh is enough.
            if (Interlocked.Exchange(ref statusPending, 1) == 1) return;
            services.Ui.Post(delegate
            {
                Interlocked.Exchange(ref statusPending, 0);
                if (!detached) ApplyStatus(services.Controller.Status);
            });
        }

        private void OnControllerMessage(UiMessage message)
        {
            services.Ui.Post(delegate
            {
                if (!detached) ShowMessage(message);
            });
        }

        private void OnControllerLanRoom(LanRoomEntry room)
        {
            services.Ui.Post(delegate
            {
                if (!detached && current != null) current.OnLanRoom(room);
            });
        }

        private void Show(PageId id)
        {
            DropOverlay();
            if (current != null) current.OnLeave();
            pageHost.Children.Clear();
            current = GetPage(id);
            pageHost.Children.Add(current);
            current.OnEnter();
            current.OnStatus(status);
            current.Scope.EnsureValid();
            hintSignature = null;
            RefreshHints();
            RaiseSurfaceChanged();
        }

        private UiPage GetPage(PageId id)
        {
            UiPage page;
            if (pages.TryGetValue(id, out page)) return page;
            switch (id)
            {
                case PageId.Setup: page = new SetupPage(services, this); break;
                case PageId.Online: page = new OnlinePage(services, this); break;
                case PageId.Join: page = new JoinPage(services, this); break;
                case PageId.Busy: page = new BusyPage(services, this); break;
                case PageId.Lobby: page = new LobbyPage(services, this); break;
                case PageId.InGame: page = new InGamePage(services, this); break;
                case PageId.ConnectionTest: page = new ConnectionTestPage(services, this); break;
                case PageId.Settings: page = new SettingsPage(services, this); break;
                default: page = new MainMenuPage(services, this); break;
            }
            pages[id] = page;
            return page;
        }

        private void ShowOverlay(Overlay next)
        {
            DropOverlay();
            overlay = next;
            next.CloseRequested += OnOverlayClose;
            overlayHost.Children.Add(next);
            next.Scope.EnsureValid();
            hintSignature = null;
            RefreshHints();
            RaiseSurfaceChanged();
        }

        private void OnOverlayClose(Overlay which)
        {
            if (overlay != which) return;
            DropOverlay();
            if (current != null) current.Scope.EnsureValid();
            hintSignature = null;
            RefreshHints();
            RaiseSurfaceChanged();
        }

        private void DropOverlay()
        {
            if (overlay == null) return;
            overlay.CloseRequested -= OnOverlayClose;
            overlayHost.Children.Clear();
            overlay = null;
        }

        private void RaiseSurfaceChanged()
        {
            Action handler = SurfaceChanged;
            if (handler != null) handler();
        }
    }
}
