using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Threading;
using Ddo.App;

namespace Ddo.Tests.Integration
{
    /// <summary>Settings that never touch the disk.</summary>
    internal sealed class MemorySettings : ISettingsStore
    {
        private readonly object gate = new object();
        private AppSettings value = new AppSettings();
        public int Saves;

        public AppSettings Load()
        {
            lock (gate) { return value.Clone(); }
        }

        public void Save(AppSettings settings)
        {
            lock (gate)
            {
                value = settings.Clone();
                Saves++;
            }
        }
    }

    /// <summary>
    /// An engine with no disc and no Dolphin: "starting the game" starts a made-up console. Keeps the
    /// rules of IEngine that the controller leans on.
    /// </summary>
    internal sealed class StandInEngine<TGame> : IEngine where TGame : class, IStandInGame
    {
        /// <summary>Makes the console for a launch: its own end of the cable, where the app listens, the launch, a clock in microseconds.</summary>
        internal delegate TGame Maker(ITransport cable, IPEndPoint app, GameLaunch launch, Func<long> nowUs);

        private readonly object gate = new object();
        private readonly Stopwatch watch = Stopwatch.StartNew();
        private readonly MemorySettings settings = new MemorySettings();
        private readonly MemoryLog log = new MemoryLog();
        private readonly AppPaths paths = new AppPaths();
        private readonly Maker make;
        private GameProcessState state = GameProcessState.NotRunning;
        private long stateSinceMs;
        private TGame game;
        private string problem;
        private bool disposed;

        public int Launches;
        public int Stops;
        public int LaunchesWhileAlive;
        public int LastSlot = -1;
        public int LastDelay = -1;
        public string LastAddress;
        public bool FailNextLaunch;
        public bool SetupComplete = true;

        public StandInEngine(string scratchDir, Maker make)
        {
            this.make = make;
            paths.ExeDir = scratchDir;
            paths.DataDir = scratchDir;
            paths.LogsDir = Path.Combine(scratchDir, "logs");
            paths.ConfigFile = Path.Combine(scratchDir, "config.json");
            paths.GameDir = Path.Combine(scratchDir, "game");
            paths.DolphinUserDir = Path.Combine(scratchDir, "dolphin-user");
            paths.TempDir = Path.Combine(scratchDir, "temp");
        }

        public AppPaths Paths { get { return paths; } }
        public ISettingsStore SettingsStore { get { return settings; } }
        public ILog Log { get { return log; } }
        public MemoryLog MemoryLog { get { return log; } }
        public MemorySettings Settings { get { return settings; } }
        public TGame Game { get { lock (gate) { return game; } } }
        public bool Disposed { get { lock (gate) { return disposed; } } }

        public event Action<SetupProgress> SetupProgressChanged;
        public event Action<GameProcessState> GameStateChanged;

        public SetupStatus GetSetupStatus()
        {
            SetupStatus s = new SetupStatus();
            s.DolphinOk = s.DiscChosen = s.GameReady = s.Complete = SetupComplete;
            if (!SetupComplete) s.Problem = "Not set up.";
            return s;
        }

        public DolphinInfo LocateDolphin(string exePathOrNull)
        {
            DolphinInfo d = new DolphinInfo();
            d.Ok = true;
            d.HasXlinkAdapter = true;
            d.ExePath = exePathOrNull ?? "fake";
            return d;
        }

        public DiscInfo VerifyDisc(string imagePath)
        {
            DiscInfo d = new DiscInfo();
            d.Ok = true;
            d.Path = imagePath ?? "";
            d.GameId = Proto.GameId;
            d.Revision = 0;
            return d;
        }

        public void BeginSetup(string dolphinExePath, string discImagePath)
        {
            SetupComplete = true;
            SetupProgress p = new SetupProgress();
            p.Step = SetupStep.Done;
            p.Percent = 100;
            Action<SetupProgress> h = SetupProgressChanged;
            if (h != null) h(p);
        }

        public void CancelSetup() { }
        public bool IsSetupRunning { get { return false; } }

        public BuildFingerprint GetFingerprint()
        {
            return SetupComplete ? RigBuild.Default() : null;
        }

        public void LaunchGame(GameLaunch launch)
        {
            bool failed = false;
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("engine");
                if (state == GameProcessState.Starting || state == GameProcessState.Running || state == GameProcessState.Stopping)
                {
                    LaunchesWhileAlive++;
                    throw new InvalidOperationException("A game is already running.");
                }
                Launches++;
                LastSlot = launch.Slot;
                LastDelay = launch.InputDelayFrames;
                LastAddress = launch.DolphinPortAddress;
                if (FailNextLaunch)
                {
                    FailNextLaunch = false;
                    problem = Texts.XlinkRunning;
                    state = GameProcessState.ExitedUnexpectedly;
                    failed = true;
                }
                else
                {
                    problem = null;
                    IPAddress address = IPAddress.Parse(launch.DolphinPortAddress);
                    game = make(new UdpLoopbackTransport(new IPEndPoint(address, 0)), new IPEndPoint(address, Proto.DolphinPort), launch, NowUs);
                    state = GameProcessState.Starting;
                    stateSinceMs = watch.ElapsedMilliseconds;
                }
            }
            Raise(failed ? GameProcessState.ExitedUnexpectedly : GameProcessState.Starting);
        }

        public void StopGame()
        {
            GameProcessState? raise = null;
            lock (gate)
            {
                if (state == GameProcessState.Starting || state == GameProcessState.Running)
                {
                    Stops++;
                    if (game != null) game.PowerOff();
                    state = GameProcessState.Stopping;
                    stateSinceMs = watch.ElapsedMilliseconds;
                    raise = state;
                }
                else if (state == GameProcessState.ExitedUnexpectedly)
                {
                    state = GameProcessState.NotRunning;
                    raise = state;
                }
            }
            if (raise.HasValue) Raise(raise.Value);
        }

        /// <summary>The player closed Dolphin, or it crashed.</summary>
        public void Crash()
        {
            lock (gate)
            {
                if (game != null)
                {
                    game.Kill();
                    game.Dispose();
                    game = null;
                }
                problem = "The game closed by itself.";
                state = GameProcessState.ExitedUnexpectedly;
            }
            Raise(GameProcessState.ExitedUnexpectedly);
        }

        public void Tick()
        {
            GameProcessState? raise = null;
            TGame toTick;
            lock (gate)
            {
                long now = watch.ElapsedMilliseconds;
                if (state == GameProcessState.Starting && now - stateSinceMs >= 120)
                {
                    state = GameProcessState.Running;
                    if (game != null) game.Boot();
                    raise = state;
                }
                else if (state == GameProcessState.Stopping && now - stateSinceMs >= 80)
                {
                    if (game != null) game.Dispose();
                    game = null;
                    state = GameProcessState.NotRunning;
                    raise = state;
                }
                toTick = game;
            }
            if (toTick != null) toTick.Tick();
            if (raise.HasValue) Raise(raise.Value);
        }

        public GameProcessState GameState { get { lock (gate) { return state; } } }
        public int GameProcessId { get { lock (gate) { return game == null ? 0 : 4242; } } }
        public int GameSpeedPercent { get { return -1; } }
        public string LastGameProblem { get { lock (gate) { return problem; } } }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                if (game != null) game.Dispose();
                game = null;
                state = GameProcessState.NotRunning;
            }
        }

        private long NowUs()
        {
            return watch.ElapsedTicks * 1000000L / Stopwatch.Frequency;
        }

        private void Raise(GameProcessState s)
        {
            Action<GameProcessState> h = GameStateChanged;
            if (h != null) h(s);
        }
    }

    /// <summary>
    /// One copy of the app without its window: the real controller with the real packages and real
    /// loopback sockets behind it. The test plays the window (it calls IAppController) and the player
    /// (it presses the buttons of the made-up console). Nothing leaves this PC: the test network
    /// environment refuses and counts any datagram for an address outside 127.0.0.0/8.
    /// </summary>
    internal class AppSeat<TGame> : IDisposable where TGame : class, IStandInGame
    {
        private readonly object gate = new object();
        private readonly List<UiMessage> messages = new List<UiMessage>();
        private readonly List<string> story = new List<string>();
        private readonly List<LanRoomEntry> lanRooms = new List<LanRoomEntry>();
        private readonly Stopwatch watch = Stopwatch.StartNew();
        public readonly string Name;
        public readonly StandInEngine<TGame> Engine;
        public readonly AppController App;
        public readonly LoopbackEnvironment Net;
        public readonly string Dir;
        public int StatusEvents;
        public int StatusEventsOutOfOrder;

        /// <summary>switches: more words for the app's command line. wrap (may be null): something between the app and its network.</summary>
        public AppSeat(string name, string address, string[] switches, StandInEngine<TGame>.Maker make, LinkImpairment link, Func<LoopbackEnvironment, INetworkEnvironment> wrap)
        {
            Name = name;
            Dir = Path.Combine(Path.GetTempPath(), "ddo-apptest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            Engine = new StandInEngine<TGame>(Dir, make);
            AppSettings s = Engine.SettingsStore.Load();
            s.PlayerName = name;
            Engine.SettingsStore.Save(s);

            List<string> args = new List<string>();
            args.Add("--test-loopback");
            args.Add(address);
            if (switches != null) args.AddRange(switches);
            AppOptions options = AppOptions.Parse(args.ToArray());
            if (options.Problem != null) throw new InvalidOperationException(options.Problem);
            Net = new LoopbackEnvironment(Engine.Log, options.TestLoopback, options.TestPeers, options.TestPublic, link);
            App = new AppController(options, Engine, new SystemClock(), wrap == null ? Net : wrap(Net));
            App.Message += delegate(UiMessage m)
            {
                lock (gate)
                {
                    messages.Add(m);
                    story.Add(Num.F2(watch.ElapsedMilliseconds / 1000.0) + " s " + m.Kind + ": " + m.Text);
                }
            };
            App.LanRoomSeen += delegate(LanRoomEntry e) { lock (gate) { lanRooms.Add(e); } };
            App.StatusChanged += delegate(AppStatus st)
            {
                lock (gate)
                {
                    StatusEvents++;
                    if (st == null) StatusEventsOutOfOrder++;
                }
            };
            App.Start();
        }

        public AppStatus Status { get { return App.Status; } }
        public UiMessage[] Messages { get { lock (gate) { return messages.ToArray(); } } }
        public LanRoomEntry[] LanRooms { get { lock (gate) { return lanRooms.ToArray(); } } }

        /// <summary>
        /// The room of this host among those that answered the search, or null. A search also reaches a real copy of
        /// the app that somebody has open on this PC; its room is none of a test's business.
        /// </summary>
        public LanRoomEntry LanRoomOf(string hostName)
        {
            LanRoomEntry[] all = LanRooms;
            for (int i = 0; i < all.Length; i++) if (all[i].HostName == hostName) return all[i];
            return null;
        }
        /// <summary>Everything the window was asked to show since the last ClearMessages, with times.</summary>
        public string[] Story { get { lock (gate) { return story.ToArray(); } } }

        public void ClearMessages()
        {
            lock (gate)
            {
                messages.Clear();
                story.Clear();
            }
        }

        public bool Heard(string text)
        {
            return TimesHeard(text) > 0;
        }

        public int TimesHeard(string text)
        {
            int count = 0;
            lock (gate)
            {
                for (int i = 0; i < messages.Count; i++)
                {
                    if (messages[i].Text != null && messages[i].Text.IndexOf(text, StringComparison.Ordinal) >= 0) count++;
                }
            }
            return count;
        }

        public bool Heard(UiMessageKind kind, string text)
        {
            lock (gate)
            {
                for (int i = 0; i < messages.Count; i++)
                {
                    if (messages[i].Kind == kind && messages[i].Text != null && messages[i].Text.IndexOf(text, StringComparison.Ordinal) >= 0) return true;
                }
                return false;
            }
        }

        public int Members
        {
            get
            {
                AppStatus s = Status;
                return s.Room == null ? 0 : s.Room.Members.Length;
            }
        }

        public void Dispose()
        {
            try { App.Shutdown(); }
            catch (Exception e) { RigFaults.Record("app shutdown", e); }
            try { Directory.Delete(Dir, true); }
            catch (Exception) { }
        }
    }

    internal static class AppTest
    {
        public static bool Wait(Func<bool> done, int ms)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < ms)
            {
                if (done()) return true;
                Thread.Sleep(10);
            }
            return done();
        }

        public static string YesNo(bool b)
        {
            return b ? "yes" : "no";
        }
    }
}
