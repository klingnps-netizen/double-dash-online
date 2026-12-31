using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.App
{
    /// <summary>Sentences this layer adds (everything else comes from Ddo.Texts or the packages).</summary>
    internal static class AppTexts
    {
        public const string NotSetUp = "Finish the setup first.";
        public const string FreshGame = "Your game is starting again, ready for the next race.";
        public const string AlreadyInRoom = "You are already in a room. Leave it first.";
        public const string Busy = "Hold on - the last thing you asked for is still going.";
        public const string NotInRoom = "You are not in a room.";
        public const string HostOnly = "Only the host can do that.";
        public const string NetworkClosed = "This PC would not let the app use the network. Close other copies of Double Dash Online, check your firewall, and try again.";
        public const string RoomFailed = "The room could not be created. Try again.";
        public const string JoinFailed = "Couldn't join the room. Try again.";
        public const string LanRoomGone = "That room is no longer there. Look again.";
        public const string SetupWhileInRoom = "Leave the room before changing the setup.";
        public const string GameNotStartedInTest = "Test run: the game is not started.";
        public const string GameStartFailed = "The game could not be started. Press Restart game to try again.";
        public const string HostPressesStart = "The games are linking up. When your game shows everyone connected, you - the host - press START in the game.";
        public const string GuestWaitsForStart = "The games are linking up. Leave the game alone on its waiting screen: the host presses START.";
        public const string EveryoneLinkedHost = "Everyone is connected. Press START in the game now - only you, the host.";
        public const string EveryoneLinkedGuest = "Everyone is connected. The host presses START in the game now.";
        public const string StartedWithoutYou = "The race has started without your game.";
        public const string OutOfTheRace = "Your game is out of this race. The others race on.";
        public const string JoinInLater = " You can join in after the host presses \"Back to lobby\".";
        public const string YouEndTheRace = " When they have finished, press \"Back to lobby\".";
        public const string LanDifferentVersion = "Different version of the online mod.";
        public const string LanDifferentGame = "Different game files.";
        public const string LanStarted = "Already started.";
        public const string LanFull = "Full.";

        public static string NotInThisRace(string name) { return name + " is not in this race. They can join in after \"Back to lobby\"."; }
        /// <summary>reason = the room's own sentence, for example "Waiting for Dan to choose Online Race in the game."</summary>
        public static string MayStartWithout(string reason) { return reason + " You can start without them: press START RACE."; }
        public static string PressStartAgain(string reason) { return reason + " Press START RACE again to start without them."; }
    }

    /// <summary>
    /// The one object behind the window: wires Engine + NetL2 + NetOverlay + Rooms into a running
    /// app (CONTRACTS.md 13) and shows it to the Ui package as IAppController.
    ///
    /// Threads: the window calls in on its own thread; the packages call back on the tick thread or
    /// a network thread. This class keeps its own state under one lock and NEVER calls a package or
    /// raises an event while holding it. Everything that starts or stops Dolphin happens on the tick
    /// thread, from GameControl().
    /// </summary>
    internal sealed class AppController : IAppController
    {
        private const int TickMs = 5;
        private const int PublishIntervalMs = 100;
        private const int CreateTimeoutMs = 20000;
        private const int ShutdownGameWaitMs = 6000;
        private const int LanForwardMs = 2500;

        /// <summary>How often a port that another program has is tried again.</summary>
        private const int PortRetryMs = 1000;
        /// <summary>The second press of START RACE has to come within this time to start without somebody.</summary>
        private const int StartAgainMs = 10000;
        private const int SessionLookMs = 50;
        /// <summary>The race speed (percent) from which on a game that stood still for a while is in the race again.</summary>
        private const int RaceGoesOnPercent = 50;
        /// <summary>A game that was in the session and is not linked any more: out after this (its own app has made sure before it said so).</summary>
        private const int OutAfterMs = 500;
        /// <summary>A game nobody has seen linked when the session began: out after this. The news of it may still be on their way.</summary>
        private const int NeverInAfterMs = 6000;
        private const int SeenBeforeStartMs = 3000;
        /// <summary>
        /// When this PC's own game has been silent for this long, it may have quit online play together with the others,
        /// and its own app is about to notice. But on a loading screen every game is silent, and somebody's game may hang
        /// just there: its app says so after ten seconds, and the games give up by themselves after fifteen. So the
        /// others are given the benefit of the doubt for two seconds only.
        /// </summary>
        private const int OwnSilenceMs = 250;
        private const int OwnSilenceLimitMs = 2000;
        private const int LeftOutAfterMs = 6000, DroppedOutAfterMs = 3000;
        private const int AdviceMs = 250;

        private readonly AppOptions options;
        private readonly IClock clock;
        private readonly IEngine engine;
        private readonly ILog log;
        private readonly INetworkEnvironment environment;
        private readonly IOverlay overlay;
        private readonly IDolphinPort port;
        private readonly IFrameSwitch sw;
        private readonly IRoomHost host;
        private readonly IRoomClient client;
        private readonly string dolphinPortAddress;
        private readonly object gate = new object();
        private readonly object publishGate = new object();

        // ---- state (under gate) -------------------------------------------------------------------
        private AppPhase phase = AppPhase.NeedsSetup;
        private SetupStatus setup = new SetupStatus();
        private SetupProgress setupProgress;
        private ConnectionReport connection;
        private bool connectionTestRunning;
        private IRoomSession session;
        private bool isHost;
        private int mySlot = -1;
        private string roomCode;
        private string invite;
        private string pendingCreateName;
        private long createStartedMs;
        private bool entered;
        private RoomPhase lastRoomPhase;
        private string gameProblem;
        private bool wantGame;
        private bool launchPending;
        private bool stopIssued;
        private int launchSlot;
        /// <summary>The room's input delay (0 = not known yet) and the one the current game was started with.</summary>
        private int wantedDelay;
        private int launchedDelay;
        /// <summary>The game started last has asked its way online: it cannot be used for another match (see OnSnapshot).</summary>
        private bool onlineSinceLaunch;
        private bool offlineSinceLaunch;
        /// <summary>Another program has the port the game needs; no game is started until it is free.</summary>
        private bool portTaken;
        private bool sayPortTaken;
        private long portTriedMs = -100000;
        /// <summary>What the room wants of the switch; the tick thread adds who is out and passes it on.</summary>
        private RoomSettings wantedOptions;
        private long startAskedMs = -100000;
        private string startAskedWhy;
        private readonly GameScreen screen = new GameScreen();

        // ---- the online session of this PC's game: from START in the game until the game leaves it.
        // ---- Tick thread only (inSession is read everywhere). See WatchSession.
        private volatile bool inSession;
        private long sessionAtMs;
        private long lastLookMs = -100000;
        private int raceLooks;
        /// <summary>My game stood still in the session for so long that the others may have gone on without it.</summary>
        private bool stoodStill;
        /// <summary>When a snapshot last showed each game linked or in the race, and since when it has not been (-1 = never / it is).</summary>
        private readonly long[] linkedMs = new long[Proto.MaxPlayers];
        private readonly long[] outSinceMs = new long[Proto.MaxPlayers];
        /// <summary>Members whose game is out of this session (bit = slot), and everybody who was in it.</summary>
        private int absentMask;
        private int racersMask;
        private bool saidHostEndsRace;
        private RoomSettings appliedOptions;
        private int appliedAbsent;

        // ---- what has been said about the match (tick thread only)
        private long lastAdviceMs = -100000;
        private bool saidEveryoneLinked;
        private long leftOutSinceMs = -1;
        private int leftOutMatch = -1, sessionMatch = -1;
        private string saidMayStartWhy;

        private long lastSecondMs = -100000;
        private long lastPublishMs = -100000;
        private long lanSearchAtMs = -100000;
        private long nextLanId = 1;
        private readonly Dictionary<string, long> lanIds = new Dictionary<string, long>();
        private readonly Dictionary<long, JoinTarget> lanTargets = new Dictionary<long, JoinTarget>();
        private readonly HashSet<int> warningsShown = new HashSet<int>();
        private int windowErrorsLogged;
        private volatile bool disposed;

        private volatile AppStatus current = new AppStatus();
        private int dirty;
        private Thread tickThread;
        private volatile bool stopTicking;
        private volatile bool shuttingDown;
        private int shutdownStarted;

        public event Action<AppStatus> StatusChanged;
        public event Action<UiMessage> Message;
        public event Action<LanRoomEntry> LanRoomSeen;

        public AppController(AppOptions options, IEngine engine, IClock clock, INetworkEnvironment environment)
        {
            if (options == null) throw new ArgumentNullException("options");
            if (engine == null) throw new ArgumentNullException("engine");
            this.options = options;
            this.engine = engine;
            this.clock = clock;
            this.environment = environment;
            log = engine.Log ?? NullLog.Instance;

            AppSettings settings = engine.SettingsStore.Load();
            dolphinPortAddress = options.TestMode
                ? options.TestLoopback.ToString()
                : (LooksLikeLoopback(settings.DolphinPortAddress) ? settings.DolphinPortAddress : Proto.DolphinLoopbackAddress);

            overlay = Ddo.NetOverlay.OverlayFactory.CreateOverlay(environment, clock, log);
            DolphinPortOptions portOptions = new DolphinPortOptions();
            portOptions.BindAddress = dolphinPortAddress;
            portOptions.Port = Proto.DolphinPort;
            port = Ddo.NetL2.L2Factory.CreateDolphinPort(portOptions, clock, log);
            sw = Ddo.NetL2.L2Factory.CreateSwitch(clock, log);
            sw.Attach(port, overlay);
            host = Ddo.Rooms.RoomFactory.CreateHost(overlay, clock, log);
            client = Ddo.Rooms.RoomFactory.CreateClient(overlay, clock, log);

            engine.SetupProgressChanged += OnSetupProgress;
            engine.GameStateChanged += OnGameState;
            overlay.ConnectionTestCompleted += OnConnectionTest;
            overlay.LanRoomFound += OnLanRoomFound;
            host.SnapshotChanged += delegate(RoomSnapshot s) { OnSnapshot(host, s); };
            client.SnapshotChanged += delegate(RoomSnapshot s) { OnSnapshot(client, s); };
            host.Notice += OnNotice;
            client.Notice += OnNotice;
            host.Go += OnGo;
            client.Go += OnGo;
            host.Closed += delegate(RoomClosedInfo i) { OnClosed(host, i); };
            client.Closed += delegate(RoomClosedInfo i) { OnClosed(client, i); };
            client.JoinCompleted += OnJoinCompleted;
            sw.StageChanged += delegate(GameStage s) { ReportStage(); Touch(); };
            sw.Warning += OnSwitchWarning;

            SetupStatus now = ReadSetupStatus();
            lock (gate)
            {
                setup = now;
                phase = now.Complete ? AppPhase.Ready : AppPhase.NeedsSetup;
            }
            for (int i = 0; i < linkedMs.Length; i++)
            {
                linkedMs[i] = -1;
                outSinceMs[i] = -1;
            }
            current = BuildStatus();
        }

        /// <summary>Opens the network and starts the tick thread. Call once, before the window.</summary>
        public void Start()
        {
            log.App("app", Proto.AppName + " " + BuildNumber.Text + " started"
                + (options.TestMode ? " in TEST MODE (this PC only)" : "")
                + (options.NoGame ? ", game start switched off" : "") + ".");
            OpenOverlay();
            tickThread = new Thread(TickLoop);
            tickThread.IsBackground = true;
            tickThread.Name = "ddo-tick";
            try { tickThread.Priority = ThreadPriority.AboveNormal; }
            catch (Exception) { }
            tickThread.Start();
        }

        public string AppVersion { get { return BuildNumber.Text; } }
        public AppStatus Status { get { return current; } }
        internal ILog Log { get { return log; } }
        internal IEngine Engine { get { return engine; } }

        // =============================================================================================
        //  settings
        // =============================================================================================

        public AppSettings GetSettings()
        {
            return engine.SettingsStore.Load().Clone();
        }

        public void SaveSettings(AppSettings settings)
        {
            if (settings == null) return;
            AppSettings copy = settings.Clone();
            copy.PlayerName = Texts.CleanName(copy.PlayerName);
            try
            {
                engine.SettingsStore.Save(copy);
            }
            catch (Exception e)
            {
                log.App("app", "The settings could not be saved (" + e.GetType().Name + ").");
            }
            bool inRoom;
            lock (gate) { inRoom = entered; }
            if (inRoom) ApplyCapture(copy.CaptureFrames);
        }

        private void Remember(Action<AppSettings> change)
        {
            try
            {
                AppSettings s = engine.SettingsStore.Load();
                change(s);
                engine.SettingsStore.Save(s);
            }
            catch (Exception e)
            {
                log.App("app", "The settings could not be saved (" + e.GetType().Name + ").");
            }
        }

        // =============================================================================================
        //  first-run setup
        // =============================================================================================

        public DolphinInfo CheckDolphin(string exePathOrNull)
        {
            return engine.LocateDolphin(exePathOrNull);
        }

        public DiscInfo CheckDisc(string imagePath)
        {
            return engine.VerifyDisc(imagePath);
        }

        public void BeginSetup(string dolphinExePath, string discImagePath)
        {
            bool refuse = false;
            lock (gate)
            {
                if (phase == AppPhase.SettingUp) return;
                if (phase == AppPhase.InRoom || phase == AppPhase.Creating || phase == AppPhase.Joining)
                {
                    refuse = true;
                }
                else
                {
                    phase = AppPhase.SettingUp;
                    setupProgress = new SetupProgress();
                    setupProgress.Step = SetupStep.CheckingDolphin;
                }
            }
            if (refuse)
            {
                Say(UiMessageKind.Warning, AppTexts.SetupWhileInRoom);
                return;
            }
            PublishNow();
            try
            {
                engine.BeginSetup(dolphinExePath, discImagePath);
            }
            catch (Exception e)
            {
                log.App("app", "Setup could not start (" + e.GetType().Name + ").");
                SetupProgress failed = new SetupProgress();
                failed.Step = SetupStep.Failed;
                failed.Text = "Setup could not start. Try again.";
                OnSetupProgress(failed);
            }
        }

        public void CancelSetup()
        {
            engine.CancelSetup();
        }

        private void OnSetupProgress(SetupProgress p)
        {
            if (p == null) return;
            bool ended = p.Step == SetupStep.Done || p.Step == SetupStep.Failed || p.Step == SetupStep.Cancelled;
            SetupStatus now = ended ? ReadSetupStatus() : null;
            lock (gate)
            {
                if (phase != AppPhase.SettingUp && phase != AppPhase.NeedsSetup && phase != AppPhase.Ready) return;
                setupProgress = p.Step == SetupStep.Done || p.Step == SetupStep.Cancelled ? null : p;
                if (ended)
                {
                    setup = now;
                    phase = now.Complete ? AppPhase.Ready : AppPhase.NeedsSetup;
                }
            }
            if (ended) PublishNow();
            else Touch();
        }

        private SetupStatus ReadSetupStatus()
        {
            SetupStatus s;
            try
            {
                s = engine.GetSetupStatus() ?? new SetupStatus();
            }
            catch (Exception)
            {
                s = new SetupStatus();
            }
            if (options.TestSkipSetup && !s.Complete)
            {
                s = new SetupStatus();
                s.DolphinOk = true;
                s.DiscChosen = true;
                s.GameReady = true;
                s.Complete = true;
            }
            return s;
        }

        private BuildFingerprint Fingerprint()
        {
            BuildFingerprint f = null;
            try { f = engine.GetFingerprint(); }
            catch (Exception) { f = null; }
            if (f == null && options.TestSkipSetup)
            {
                // TEST MODE: no game files on this data folder. Every test instance says the same thing.
                f = new BuildFingerprint();
                f.PatchVersion = "test";
                f.DolSha1 = "0000000000000000000000000000000000000000";
                f.DolphinSha1 = "0000000000000000000000000000000000000000";
                f.DolphinVersion = "test";
            }
            return f;
        }

        // =============================================================================================
        //  connection test
        // =============================================================================================

        public void BeginConnectionTest()
        {
            if (!OpenOverlay())
            {
                Say(UiMessageKind.Error, AppTexts.NetworkClosed);
                return;
            }
            lock (gate)
            {
                if (connectionTestRunning) return;
                connectionTestRunning = true;
            }
            PublishNow();
            overlay.BeginConnectionTest();
        }

        private void OnConnectionTest(ConnectionReport report)
        {
            string creating;
            bool keepMapping;
            lock (gate)
            {
                connection = report;
                connectionTestRunning = false;
                creating = phase == AppPhase.Creating ? pendingCreateName : null;
                pendingCreateName = null;
                keepMapping = creating != null || entered && isHost;
            }
            // A port on the router stays open only while a room is being hosted.
            if (!keepMapping) overlay.ReleasePortMapping();
            if (creating != null) FinishCreate(creating, report);
            else PublishNow();
        }

        // =============================================================================================
        //  rooms
        // =============================================================================================

        public void CreateRoom(string playerName)
        {
            string name = Texts.CleanName(playerName);
            string refuse = null;
            bool alreadyTesting = false;
            lock (gate)
            {
                if (phase == AppPhase.InRoom) refuse = AppTexts.AlreadyInRoom;
                else if (phase == AppPhase.Creating || phase == AppPhase.Joining) refuse = AppTexts.Busy;
                else if (phase != AppPhase.Ready) refuse = AppTexts.NotSetUp;
            }
            if (refuse == null && Fingerprint() == null) refuse = AppTexts.NotSetUp;
            if (refuse == null && !OpenOverlay()) refuse = AppTexts.NetworkClosed;
            if (refuse != null)
            {
                Say(UiMessageKind.Error, refuse);
                return;
            }
            Remember(delegate(AppSettings s) { s.PlayerName = name; });
            lock (gate)
            {
                if (phase != AppPhase.Ready) return;
                phase = AppPhase.Creating;
                pendingCreateName = name;
                createStartedMs = clock.NowMs;
                alreadyTesting = connectionTestRunning;
                connectionTestRunning = true;
            }
            PublishNow();
            // A fresh test every time: the address may have changed, and the router's port was given back.
            if (!alreadyTesting) overlay.BeginConnectionTest();
        }

        private void FinishCreate(string name, ConnectionReport report)
        {
            BuildFingerprint build = Fingerprint();
            AppSettings settings = engine.SettingsStore.Load();
            CreateRoomRequest request = new CreateRoomRequest();
            request.PlayerName = name;
            request.Build = build;
            request.PublicEndPoint = report == null ? null : report.PublicEndPoint;
            request.LanEndPoints = report != null && report.LanEndPoints != null && report.LanEndPoints.Length > 0
                ? report.LanEndPoints : MyLanEndPoints();
            request.Settings = new RoomSettings();
            request.Settings.DuplicateSend = settings.DuplicateSend;

            lock (gate)
            {
                if (phase != AppPhase.Creating) return;
                session = host;
                isHost = true;
                mySlot = Proto.HostSlot;
                roomCode = null;
                invite = null;
            }
            RoomCreated created = null;
            try
            {
                if (build == null) throw new InvalidOperationException("no fingerprint");
                created = host.Create(request);
            }
            catch (Exception e)
            {
                log.App("app", "The room could not be created (" + e.GetType().Name + ").");
            }
            if (created == null)
            {
                lock (gate)
                {
                    session = null;
                    isHost = false;
                    mySlot = -1;
                    phase = AppPhase.Ready;
                }
                overlay.ReleasePortMapping();
                Say(UiMessageKind.Error, AppTexts.RoomFailed);
                PublishNow();
                return;
            }
            lock (gate)
            {
                roomCode = string.IsNullOrEmpty(created.Code) ? null : RoomCode.Format(created.Code);
                invite = created.Invite;
                phase = AppPhase.InRoom;
            }
            log.Online("app", "Room created" + (created.Code == null ? " (invite only: no internet address a code could carry)." : "."));
            EnterRoom(Proto.HostSlot);
            PublishNow();
        }

        public void JoinRoom(string codeOrInvite, string playerName)
        {
            JoinTarget target;
            string problem;
            if (!JoinText.TryParse(codeOrInvite, out target, out problem))
            {
                Say(UiMessageKind.Error, problem ?? Texts.BadCode);
                return;
            }
            string text = (codeOrInvite ?? "").Trim();
            Remember(delegate(AppSettings s) { s.LastJoinText = text; });
            BeginJoin(target, playerName);
        }

        public void JoinLanRoom(LanRoomEntry room, string playerName)
        {
            JoinTarget target = null;
            lock (gate)
            {
                if (room != null) lanTargets.TryGetValue(room.Id, out target);
            }
            if (target == null)
            {
                Say(UiMessageKind.Error, AppTexts.LanRoomGone);
                return;
            }
            BeginJoin(target, playerName);
        }

        private void BeginJoin(JoinTarget target, string playerName)
        {
            string name = Texts.CleanName(playerName);
            string refuse = null;
            lock (gate)
            {
                if (phase == AppPhase.InRoom) refuse = AppTexts.AlreadyInRoom;
                else if (phase == AppPhase.Creating || phase == AppPhase.Joining) refuse = AppTexts.Busy;
                else if (phase != AppPhase.Ready) refuse = AppTexts.NotSetUp;
            }
            BuildFingerprint build = refuse == null ? Fingerprint() : null;
            if (refuse == null && build == null) refuse = AppTexts.NotSetUp;
            if (refuse == null && !OpenOverlay()) refuse = AppTexts.NetworkClosed;
            if (refuse != null)
            {
                Say(UiMessageKind.Error, refuse);
                return;
            }
            Remember(delegate(AppSettings s) { s.PlayerName = name; });

            JoinRequest request = new JoinRequest();
            request.Target = target;
            request.PlayerName = name;
            request.Build = build;
            request.LanEndPoints = MyLanEndPoints();
            lock (gate)
            {
                if (phase != AppPhase.Ready) return;
                phase = AppPhase.Joining;
                session = client;
                isHost = false;
                mySlot = -1;
                roomCode = null;
                invite = null;
            }
            PublishNow();
            try
            {
                client.Join(request);
            }
            catch (Exception e)
            {
                log.App("app", "Joining could not start (" + e.GetType().Name + ").");
                lock (gate)
                {
                    if (phase == AppPhase.Joining)
                    {
                        phase = AppPhase.Ready;
                        session = null;
                    }
                }
                Say(UiMessageKind.Error, AppTexts.JoinFailed);
                PublishNow();
            }
        }

        private void OnJoinCompleted(JoinFinished f)
        {
            if (f == null) return;
            bool wanted;
            lock (gate) { wanted = phase == AppPhase.Joining && ReferenceEquals(session, client); }
            if (f.Joined)
            {
                if (!wanted)
                {
                    // The player cancelled a moment before the host said yes: say goodbye again.
                    try { client.Leave(); }
                    catch (Exception) { }
                    return;
                }
                lock (gate)
                {
                    mySlot = f.Slot;
                    phase = AppPhase.InRoom;
                }
                log.Online("app", "Joined the room as " + LogFormat.Player(f.Slot) + ".");
                EnterRoom(f.Slot);
                PublishNow();
                return;
            }
            if (!wanted) return;
            lock (gate)
            {
                phase = AppPhase.Ready;
                session = null;
                mySlot = -1;
            }
            if (!string.Equals(f.Code, "cancelled", StringComparison.Ordinal))
            {
                string text = string.IsNullOrEmpty(f.Text) ? Texts.ForRefusal(f.Code) : f.Text;
                Say(UiMessageKind.Error, string.IsNullOrEmpty(text) ? Texts.NoAnswer : text);
            }
            PublishNow();
        }

        public void CancelJoin()
        {
            bool joining;
            lock (gate)
            {
                joining = phase == AppPhase.Joining;
                if (joining)
                {
                    phase = AppPhase.Ready;
                    session = null;
                    mySlot = -1;
                }
            }
            if (!joining) return;
            try { client.CancelJoin(); }
            catch (Exception) { }
            PublishNow();
        }

        public void FindLanRooms()
        {
            if (!OpenOverlay()) return;
            lock (gate) { lanSearchAtMs = clock.NowMs; }
            overlay.BeginLanSearch();
        }

        private void OnLanRoomFound(LanRoom room)
        {
            if (room == null || room.From == null || room.Json == null || room.Json.Length > 2048) return;
            if (!NetText.IsPrivate(room.From.Address) && !NetText.IsCarrierGradeNat(room.From.Address)) return;
            JsonObject o;
            if (!Json.TryParseObject(room.Json, out o)) return;
            int bits = o.GetInt("bits", -1);
            int roomPort = o.GetInt("port", Proto.OverlayPortFirst);
            if (bits < 0 || roomPort < 1 || roomPort > 65535) return;

            LanRoomEntry entry = new LanRoomEntry();
            entry.HostName = Texts.CleanName(o.GetString("name", ""));
            entry.Players = Math.Max(0, Math.Min(Proto.MaxPlayers, o.GetInt("players", 0)));
            entry.MaxPlayers = Math.Max(1, Math.Min(Proto.MaxPlayers, o.GetInt("max", Proto.MaxPlayers)));
            BuildFingerprint mine = Fingerprint();
            string why = null;
            if (o.GetInt("proto", 0) != Proto.ProtocolVersion) why = AppTexts.LanDifferentVersion;
            else if (mine != null && (!string.Equals(o.GetString("patch", ""), mine.PatchVersion, StringComparison.Ordinal)
                || !string.Equals(o.GetString("dol", ""), mine.DolSha1, StringComparison.OrdinalIgnoreCase))) why = AppTexts.LanDifferentGame;
            else if (!string.Equals(o.GetString("phase", "lobby"), "lobby", StringComparison.Ordinal)) why = AppTexts.LanStarted;
            else if (entry.Players >= entry.MaxPlayers) why = AppTexts.LanFull;
            entry.Joinable = why == null;
            entry.WhyNot = why;

            IPEndPoint ep = new IPEndPoint(room.From.Address, roomPort);
            JoinTarget target = new JoinTarget();
            target.RoomBits = bits;
            target.EndPoints = new IPEndPoint[] { ep };
            bool forward;
            lock (gate)
            {
                // The room client runs searches of its own while joining by code; only a search the
                // window asked for fills the window's list.
                forward = phase == AppPhase.Ready && clock.NowMs - lanSearchAtMs <= LanForwardMs;
                string key = ep.ToString() + "/" + bits.ToString(CultureInfo.InvariantCulture);
                long id;
                if (!lanIds.TryGetValue(key, out id))
                {
                    if (lanIds.Count > 200)
                    {
                        lanIds.Clear();
                        lanTargets.Clear();
                    }
                    id = nextLanId++;
                    lanIds[key] = id;
                }
                lanTargets[id] = target;
                entry.Id = id;
            }
            if (!forward) return;
            Action<LanRoomEntry> h = LanRoomSeen;
            if (h != null) Raise(delegate { h(entry); });
        }

        public void LeaveRoom()
        {
            IRoomSession s;
            lock (gate) { s = phase == AppPhase.InRoom ? session : null; }
            if (s == null) return;
            try
            {
                s.Leave();          // raises Closed(YouLeft), which does the rest
            }
            catch (Exception e)
            {
                log.App("app", "Leaving went wrong (" + e.GetType().Name + ").");
                OnClosed(s, null);
            }
        }

        // ---- host only --------------------------------------------------------------------------------

        public void StartMatch()
        {
            if (!HostAction()) return;
            string why = null;
            string missing = null;
            try
            {
                why = host.WhyNotStart();
                RoomSnapshot room = host.Snapshot;
                if (why == null && room != null) missing = room.WhyNotStart;
            }
            catch (Exception) { }
            if (why != null)
            {
                Say(UiMessageKind.Info, why);
                return;
            }
            if (missing != null)
            {
                // Somebody is not ready, and has not been for a while. Leaving a friend behind takes two presses.
                long now = clock.NowMs;
                bool again;
                lock (gate)
                {
                    again = now - startAskedMs <= StartAgainMs && string.Equals(startAskedWhy, missing, StringComparison.Ordinal);
                    startAskedMs = again ? -100000 : now;
                    startAskedWhy = missing;
                }
                if (!again)
                {
                    Say(UiMessageKind.Info, AppTexts.PressStartAgain(missing));
                    return;
                }
            }
            host.Start();
        }

        public void ReturnToLobby()
        {
            if (!HostAction()) return;
            host.ReturnToLobby();
        }

        public void SetRoomSettings(RoomSettings settings)
        {
            if (settings == null || !HostAction()) return;
            host.SetSettings(settings.Clone());
            bool dup = settings.DuplicateSend;
            Remember(delegate(AppSettings s) { s.DuplicateSend = dup; });
        }

        private bool HostAction()
        {
            string refuse = null;
            lock (gate)
            {
                if (phase != AppPhase.InRoom || session == null) refuse = AppTexts.NotInRoom;
                else if (!isHost) refuse = AppTexts.HostOnly;
            }
            if (refuse == null) return true;
            Say(UiMessageKind.Warning, refuse);
            return false;
        }

        // =============================================================================================
        //  the wiring (CONTRACTS.md 13, steps 6-10)
        // =============================================================================================

        private void EnterRoom(int slot)
        {
            lock (gate)
            {
                if (entered) return;
                entered = true;
                lastRoomPhase = RoomPhase.Lobby;
                gameProblem = null;
                screen.Clear();
                wantedDelay = 0;
                launchedDelay = 0;
                wantedOptions = null;
                onlineSinceLaunch = false;
                portTaken = false;
                sayPortTaken = true;
                portTriedMs = -100000;
                startAskedMs = -100000;
                warningsShown.Clear();
            }
            sw.SetSlotTable(new SlotTable(slot, 1 << slot));
            sw.Hold();
            ApplyCapture(engine.SettingsStore.Load().CaptureFrames);
            lock (gate)
            {
                // GameControl opens the port the game needs and then starts the game.
                wantGame = entered;
                launchPending = entered;
                stopIssued = false;
                launchSlot = slot;
            }
            ReportStage();
        }

        private void OnSnapshot(IRoomSession from, RoomSnapshot s)
        {
            if (s == null) return;
            lock (gate)
            {
                if (!ReferenceEquals(from, session)) return;
            }
            if (!from.InRoom) return;
            EnterRoom(s.MySlot);
            bool toLobby;
            bool toLinking;
            bool amHost;
            bool newDelay;
            bool freshGame = false;
            bool closed = engine.GameState == GameProcessState.ExitedUnexpectedly;
            lock (gate)
            {
                mySlot = s.MySlot;
                wantedOptions = s.Settings;
                // Every console must run with the same delay, and a game takes it on only when it starts.
                newDelay = wantedDelay != s.Settings.InputDelayFrames;
                if (newDelay && launchedDelay != 0 && wantGame && launchedDelay != s.Settings.InputDelayFrames)
                {
                    launchPending = true;
                    stopIssued = false;
                }
                wantedDelay = s.Settings.InputDelayFrames;
                toLobby = s.Phase == RoomPhase.Lobby && lastRoomPhase != RoomPhase.Lobby;
                toLinking = s.Phase != RoomPhase.Lobby && lastRoomPhase == RoomPhase.Lobby;
                lastRoomPhase = s.Phase;
                if (toLobby && wantGame && (onlineSinceLaunch || closed) && !options.PlainRing)
                {
                    // The game is in the old session, which ends here, or has just left it, or hangs, or shows its
                    // communication error, or is gone. What it does at this moment does not matter: once it has been
                    // online, only a new one is sure to stand at its title screen.
                    freshGame = true;
                    launchPending = true;
                    stopIssued = false;
                }
                amHost = isHost;
            }
            sw.SetSlotTable(new SlotTable(s.MySlot, s.MemberMask));
            if (freshGame) Say(UiMessageKind.Info, AppTexts.FreshGame);
            if (newDelay) ReportStage();
            overlay.SetLobby(s.Phase == RoomPhase.Lobby);
            if (toLobby)
            {
                sw.Hold();
                // The room wants the stage again after a return to the lobby.
                ReportStage();
            }
            if (toLinking && s.Members.Length > 1)
            {
                // In the game, whoever presses START on the "systems connected" screen becomes the
                // game's own host; with everyone pressing, the lowest address (slot 0, the room's host)
                // wins. Tell people, so only one of them presses it.
                Say(UiMessageKind.Info, amHost ? AppTexts.HostPressesStart : AppTexts.GuestWaitsForStart);
            }
            Touch();
        }

        private void OnNotice(RoomNotice n)
        {
            if (n == null || string.IsNullOrEmpty(n.Text)) return;
            UiMessageKind kind = UiMessageKind.Info;
            if (n.Kind == "lost" || n.Kind == "warning") kind = UiMessageKind.Warning;
            Say(kind, n.Text, n.Slot);
            TellGame(n.Text);
        }

        private void OnGo(int match)
        {
            sw.Release();
            Touch();
        }

        private void OnSwitchWarning(SwitchWarning w)
        {
            if (w == null || string.IsNullOrEmpty(w.Text)) return;
            lock (gate)
            {
                if (!warningsShown.Add((int)w.Kind)) return;     // once per room
            }
            Say(UiMessageKind.Warning, w.Text);
            // (For a game that was let through early the switch writes a shorter line on its screen itself.)
            if (w.Kind != SwitchWarningKind.BarrierExpired) TellGame(w.Text);
        }

        private void OnClosed(IRoomSession from, RoomClosedInfo info)
        {
            bool wasHost;
            lock (gate)
            {
                if (!ReferenceEquals(from, session)) return;
                wasHost = isHost;
                session = null;
                entered = false;
                isHost = false;
                mySlot = -1;
                roomCode = null;
                invite = null;
                wantGame = false;
                launchPending = false;
                stopIssued = false;
                gameProblem = null;
                portTaken = false;
                wantedOptions = null;
                screen.Clear();
                if (phase == AppPhase.InRoom || phase == AppPhase.Joining || phase == AppPhase.Creating) phase = AppPhase.Ready;
            }
            sw.SetSlotTable(null);
            sw.SetCaptureFile(null);
            try { port.Stop(); }
            catch (Exception) { }
            if (wasHost)
            {
                overlay.ReleasePortMapping();
                overlay.SetLanAnnouncement(null);
            }
            log.Online("app", "Left the room (" + (info == null ? "unknown" : info.Reason.ToString()) + ").");
            if (info != null && info.Reason != RoomCloseReason.YouLeft)
            {
                string text = string.IsNullOrEmpty(info.Text) ? Texts.ForClose(info.Reason) : info.Text;
                Say(UiMessageKind.Warning, text);
            }
            PublishNow();
        }

        private GameStage StageNow()
        {
            GameStage stage = sw.Stage;
            lock (gate)
            {
                // A game that still has the old button delay is about to be closed: it is not ready for anything.
                if (launchedDelay != 0 && launchedDelay != wantedDelay) return GameStage.NotRunning;
            }
            GameProcessState process = engine.GameState;
            if (!options.NoGame && process != GameProcessState.Running && process != GameProcessState.Starting)
            {
                // The game link takes many seconds to notice a game that just stopped existing; the others are waiting for it.
                return GameStage.NotRunning;
            }
            if (stage == GameStage.NotRunning && process == GameProcessState.Running) stage = GameStage.Booted;
            // The traffic of the game's "N systems connected" screen looks like a race. It is one from START in the
            // game on, and stays one on the loading screens, where nearly nothing is sent.
            if (stage >= GameStage.Linked && !options.PlainRing) stage = inSession ? GameStage.Racing : GameStage.Linked;
            return stage;
        }

        private int SpeedNow()
        {
            int measured = inSession ? sw.GetStats().RaceSpeedPercent : -1;
            return measured >= 0 ? measured : engine.GameSpeedPercent;
        }

        private void ReportStage()
        {
            IRoomSession s;
            lock (gate) { s = entered ? session : null; }
            if (s == null || !s.InRoom) return;
            try
            {
                s.ReportLocalStage(StageNow(), sw.WaitingMs);
            }
            catch (Exception) { }
        }

        private void ApplyCapture(bool wanted)
        {
            try
            {
                if (!wanted)
                {
                    sw.SetCaptureFile(null);
                    return;
                }
                string file = Path.Combine(engine.Paths.LogsDir,
                    "frames-" + clock.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".pcap");
                sw.SetCaptureFile(file);
            }
            catch (Exception e)
            {
                log.App("app", "The frame capture could not be started (" + e.GetType().Name + ").");
            }
        }

        // =============================================================================================
        //  the game
        // =============================================================================================

        public void RestartGame()
        {
            bool inRoom;
            lock (gate)
            {
                inRoom = entered;
                if (inRoom)
                {
                    wantGame = true;
                    launchPending = true;
                    stopIssued = false;
                    launchSlot = mySlot < 0 ? launchSlot : mySlot;
                    if (!portTaken) gameProblem = null;
                    sayPortTaken = true;            // still taken? Then say so again.
                    portTriedMs = -100000;
                }
            }
            if (!inRoom) Say(UiMessageKind.Warning, AppTexts.NotInRoom);
            else Touch();
        }

        public void StopGame()
        {
            lock (gate)
            {
                wantGame = false;
                launchPending = false;
                stopIssued = false;
            }
            Touch();
        }

        private void OnGameState(GameProcessState state)
        {
            if (state == GameProcessState.ExitedUnexpectedly)
            {
                string why = null;
                try { why = engine.LastGameProblem; }
                catch (Exception) { }
                lock (gate) { gameProblem = why; }
            }
            ReportStage();
            Touch();
        }

        /// <summary>
        /// Tick thread only. The port the game talks to; another program (XLink Kai) may have it. The game says
        /// hello to it once, while it boots, so a game started without it could never go online: it waits until the
        /// port is free, which is tried once a second.
        /// </summary>
        private bool OpenGamePort()
        {
            if (port.IsRunning) return true;
            long now = clock.NowMs;
            lock (gate)
            {
                if (now - portTriedMs < PortRetryMs) return false;
                portTriedMs = now;
            }
            bool open = false;
            try
            {
                port.Stop();
                port.Start();
                open = port.IsRunning;
            }
            catch (PortBusyException) { }
            catch (Exception e)
            {
                log.App("app", "The game link could not be opened (" + e.GetType().Name + ").");
            }
            bool stillWanted;
            bool say = false;
            bool wasTaken;
            lock (gate)
            {
                stillWanted = entered;
                wasTaken = portTaken;
                if (stillWanted)
                {
                    portTaken = !open;
                    if (!open)
                    {
                        gameProblem = Texts.XlinkRunning;
                        say = sayPortTaken;
                        sayPortTaken = false;
                    }
                    else if (wasTaken) gameProblem = null;
                }
            }
            if (open && !stillWanted)
            {
                // The room was left at this very moment, and OnClosed has already closed the port.
                port.Stop();
                return false;
            }
            if (!open && !wasTaken) log.App("app", "The game is not started: the port the game needs on this PC is taken.");
            if (open && wasTaken) log.App("app", "The port the game needs is free now.");
            if (say) Say(UiMessageKind.Error, Texts.XlinkRunning);
            if (open == wasTaken || say) Touch();
            return open;
        }

        /// <summary>Tick thread only: moves Dolphin towards what the room wants. The one place that starts or stops it.</summary>
        private void GameControl()
        {
            bool want;
            bool pending;
            bool stopSent;
            int slot;
            int delay;
            lock (gate)
            {
                delay = wantedDelay;
                want = wantGame && entered;
                pending = launchPending;
                stopSent = stopIssued;
                slot = launchSlot;
            }
            GameProcessState state = engine.GameState;
            bool alive = state == GameProcessState.Starting || state == GameProcessState.Running;

            if (!want)
            {
                if ((alive || state == GameProcessState.ExitedUnexpectedly) && !stopSent)
                {
                    engine.StopGame();
                    lock (gate) { stopIssued = true; }
                }
                else if (state == GameProcessState.NotRunning && stopSent)
                {
                    lock (gate) { stopIssued = false; }
                }
                return;
            }
            bool canConnect = OpenGamePort();
            if (!pending) return;

            // A (re)start was asked for: it must be a fresh game, so first get to "not running".
            if (state == GameProcessState.Stopping) return;
            if (alive || state == GameProcessState.ExitedUnexpectedly)
            {
                if (!stopSent)
                {
                    engine.StopGame();
                    lock (gate) { stopIssued = true; }
                }
                else if (state == GameProcessState.ExitedUnexpectedly)
                {
                    // StopGame clears this state; if it is back, a start just failed. Do not spin.
                    lock (gate)
                    {
                        launchPending = false;
                        stopIssued = false;
                    }
                }
                return;
            }

            // Not running: start it, once it can reach us and the room has said with which button delay.
            if (!canConnect || delay == 0) return;
            lock (gate)
            {
                launchedDelay = delay;
                launchPending = false;
                stopIssued = false;
                onlineSinceLaunch = false;
                offlineSinceLaunch = false;
            }
            if (options.NoGame)
            {
                log.App("app", AppTexts.GameNotStartedInTest);
                return;
            }
            try
            {
                AppSettings settings = engine.SettingsStore.Load();
                GameLaunch launch = new GameLaunch();
                launch.Slot = slot;
                launch.DolphinPortAddress = dolphinPortAddress;
                launch.Fullscreen = settings.Fullscreen;
                launch.InputDelayFrames = options.PlainRing ? 0 : delay;
                lock (gate) { gameProblem = null; }
                engine.LaunchGame(launch);
                log.Online("app", "Game start asked for " + LogFormat.Player(slot) + ".");
            }
            catch (Exception e)
            {
                log.App("app", "The game could not be started (" + e.GetType().Name + ").");
                lock (gate) { gameProblem = AppTexts.GameStartFailed; }
                Say(UiMessageKind.Error, AppTexts.GameStartFailed);
            }
            Touch();
        }

        // =============================================================================================
        //  the online session
        // =============================================================================================

        /// <summary>
        /// Tick thread only. Follows the online session of this PC's game: from the moment somebody presses START
        /// in the game until the game leaves it. Everything that has to do with "who is still in the race" is
        /// decided from it, and only while it lasts:
        ///
        /// - Before START a game that is not linked is simply waited for. Its player may have pressed B on the
        ///   "N systems connected" screen and come back; whoever is linked when START is pressed is in.
        /// - During the session a game that is no longer linked is out, for this PC's switch as for everybody's:
        ///   the race goes on without it, and it cannot come back into this session.
        /// - When the players quit online play in the game, every game leaves within a second. Nobody has crashed,
        ///   and the next session (perhaps in the same match) begins with nobody out.
        ///
        /// The switch cannot tell the "N systems connected" screen from a race by the amount of traffic, but it
        /// measures the speed of the races and menus it carries, and has none before START.
        /// </summary>
        private void WatchSession()
        {
            IRoomSession s;
            RoomSettings wanted;
            lock (gate)
            {
                s = entered ? session : null;
                wanted = wantedOptions;
            }
            RoomSnapshot room = s != null && s.InRoom ? s.Snapshot : null;
            long now = clock.NowMs;
            GameStage raw = sw.Stage;
            lock (gate)
            {
                // (The link to a game that was closed a moment ago may still be there when the next one starts.)
                if (raw < GameStage.Searching) offlineSinceLaunch = true;
                else if (offlineSinceLaunch) onlineSinceLaunch = true;
            }

            bool was = inSession;
            if (room == null || room.Phase == RoomPhase.Lobby || raw < GameStage.Linked || options.PlainRing)
            {
                if (inSession) stoodStill = raw > GameStage.NotRunning && room != null && room.Phase != RoomPhase.Lobby;
                inSession = false;
                raceLooks = 0;
            }
            else if (!inSession && now - lastLookMs >= SessionLookMs)
            {
                lastLookMs = now;
                // A session counts from its first moment, even if somebody holds everybody up right there. But a game
                // that has just stood still is back in the race only when the race goes on for it, and not only
                // through the few frames that had still reached this PC.
                int speed = sw.GetStats().RaceSpeedPercent;
                if (speed < 0 || speed >= RaceGoesOnPercent) stoodStill = false;
                raceLooks = speed >= 0 && !stoodStill ? raceLooks + 1 : 0;
                if (raceLooks >= 2)
                {
                    sessionAtMs = now;
                    inSession = true;
                }
            }
            if (inSession != was)
            {
                log.Online("app", inSession ? "The game is in the online session." : "The game is not in the online session any more.");
                ReportStage();
                Touch();
            }

            FollowTheOthers(room, now);
            if (wanted == null || ReferenceEquals(wanted, appliedOptions) && absentMask == appliedAbsent) return;
            appliedOptions = wanted;
            appliedAbsent = absentMask;
            SwitchOptions o = new SwitchOptions();
            o.Barrier = wanted.Barrier;
            o.Filter = new FilterOptions();
            o.Filter.StrictPorts = wanted.StrictPorts;
            o.Filter.DuplicateUnicast = wanted.DuplicateSend;
            o.InputDelayFrames = options.PlainRing ? 0 : wanted.InputDelayFrames;
            o.AbsentMask = absentMask;
            sw.SetOptions(o);
        }

        /// <summary>Who of the others is in this PC's session, and who is out of it.</summary>
        private void FollowTheOthers(RoomSnapshot room, long now)
        {
            bool lobby = room == null || room.Phase == RoomPhase.Lobby;
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                RoomMember m = lobby ? null : room.Find(slot);
                if (m == null)
                {
                    linkedMs[slot] = -1;
                    outSinceMs[slot] = -1;
                }
                else if (m.Stage >= GameStage.Linked)
                {
                    linkedMs[slot] = now;
                    outSinceMs[slot] = -1;
                }
                else if (outSinceMs[slot] < 0) outSinceMs[slot] = now;
            }
            if (lobby || !inSession)
            {
                absentMask = 0;
                racersMask = 0;
                saidHostEndsRace = false;
                return;
            }

            long heard = sw.GetStats().LastFrameFromSlotMs[room.MySlot];
            bool silent = heard >= 0 && now - heard >= OwnSilenceMs;
            for (int i = 0; i < room.Members.Length; i++)
            {
                RoomMember m = room.Members[i];
                int bit = 1 << m.Slot;
                bool wasIn = m.Slot == room.MySlot || (racersMask & bit) != 0 || linkedMs[m.Slot] >= 0 && linkedMs[m.Slot] >= sessionAtMs - SeenBeforeStartMs;
                if (wasIn) racersMask |= bit;
                if (m.Slot == room.MySlot || (absentMask & bit) != 0 || outSinceMs[m.Slot] < 0) continue;
                bool gone = m.Stage == GameStage.NotRunning;
                if (!gone)
                {
                    // It runs, but has left the session: it hangs, shows its communication error, or was reset. If
                    // everybody has quit online play in the game, this PC's game has been silent for as long.
                    long outFor = now - (wasIn ? outSinceMs[m.Slot] : Math.Max(outSinceMs[m.Slot], sessionAtMs));
                    gone = outFor >= (wasIn ? OutAfterMs : NeverInAfterMs) && (!silent || now - outSinceMs[m.Slot] >= OwnSilenceLimitMs);
                }
                if (!gone) continue;
                absentMask |= bit;
                string text = wasIn ? Texts.RaceGoesOnGameClosed(m.Name) : AppTexts.NotInThisRace(m.Name);
                Say(wasIn ? UiMessageKind.Warning : UiMessageKind.Info, text, m.Slot);
                TellGame(text);
            }
            absentMask &= room.MemberMask;
            int left = racersMask & ~(room.MemberMask & ~absentMask);
            if ((left & (left - 1)) != 0 && !saidHostEndsRace)
            {
                saidHostEndsRace = true;
                Say(UiMessageKind.Info, Texts.RaceNeedsHostToEnd);
                TellGame(Texts.RaceNeedsHostToEnd);
            }
        }

        /// <summary>
        /// Tick thread only. What the player should know or do now, in the window and on the game's own screen
        /// (GameScreen), which covers the window most of the time.
        /// </summary>
        private void Advise(long now)
        {
            IRoomSession s;
            ScreenFacts f = new ScreenFacts();
            lock (gate)
            {
                s = entered ? session : null;
                f.Code = isHost ? roomCode : null;
            }
            RoomSnapshot room = s != null && s.InRoom ? s.Snapshot : null;
            if (room == null || room.Me == null)
            {
                saidEveryoneLinked = false;
                saidMayStartWhy = null;
                leftOutSinceMs = -1;
                leftOutMatch = -1;
                sessionMatch = -1;
                return;
            }

            // Somebody is not ready, and the host may start without them.
            string missing = null;
            if (ReferenceEquals(s, host) && room.Phase == RoomPhase.Lobby)
            {
                f.MayStart = host.WhyNotStart() == null;
                if (f.MayStart) missing = room.WhyNotStart;
            }
            if (missing != null && missing != saidMayStartWhy) Say(UiMessageKind.Info, AppTexts.MayStartWithout(missing));
            saidMayStartWhy = missing;

            // Everybody is on the "N systems connected" screen.
            bool racing = false;
            bool linked = room.Phase == RoomPhase.Linking && room.Members.Length > 1;
            for (int i = 0; i < room.Members.Length; i++)
            {
                if (room.Members[i].Stage != GameStage.Linked) linked = false;
                if (room.Members[i].Stage == GameStage.Racing && room.Members[i].Slot != room.MySlot) racing = true;
            }
            if (linked && !saidEveryoneLinked) Say(UiMessageKind.Info, room.IAmHost ? AppTexts.EveryoneLinkedHost : AppTexts.EveryoneLinkedGuest);
            saidEveryoneLinked = linked;

            // The others race, and this PC's game is not among them.
            f.InSession = options.PlainRing ? sw.Stage == GameStage.Racing : inSession;
            if (f.InSession) sessionMatch = room.Match;
            f.WasIn = sessionMatch == room.Match;
            bool out_ = room.Phase == RoomPhase.Racing && racing && !f.InSession && engine.GameState == GameProcessState.Running && !options.PlainRing;
            if (!out_) leftOutSinceMs = -1;
            else if (leftOutSinceMs < 0) leftOutSinceMs = now;
            f.LeftOut = out_ && now - leftOutSinceMs >= (f.WasIn ? DroppedOutAfterMs : LeftOutAfterMs);
            if (f.LeftOut && leftOutMatch != room.Match)
            {
                leftOutMatch = room.Match;
                Say(UiMessageKind.Warning, (f.WasIn ? AppTexts.OutOfTheRace : AppTexts.StartedWithoutYou) + (room.IAmHost ? AppTexts.YouEndTheRace : AppTexts.JoinInLater));
            }

            f.Room = room;
            string standing = GameScreen.Standing(f);
            bool attached = port.IsClientAttached;
            string line = null;
            lock (gate)
            {
                if (attached) line = screen.Next(standing, now);
                else screen.Clear();
            }
            if (line != null) port.Osd(line);
        }

        /// <summary>News for the game's own screen.</summary>
        private void TellGame(string text)
        {
            lock (gate) { screen.Tell(text); }
        }

        // =============================================================================================
        //  misc
        // =============================================================================================

        public void OpenLogsFolder()
        {
            string dir = engine.Paths.LogsDir;
            if (options.Scripted || options.TestMode)
            {
                log.App("app", "Test run: the logs folder is not opened.");
                return;
            }
            try
            {
                Directory.CreateDirectory(dir);
                ProcessStartInfo info = new ProcessStartInfo("explorer.exe", "\"" + dir + "\"");
                info.UseShellExecute = false;
                using (Process p = Process.Start(info)) { }
            }
            catch (Exception e)
            {
                log.App("app", "The logs folder could not be opened (" + e.GetType().Name + ").");
            }
        }

        public void Shutdown()
        {
            if (Interlocked.Exchange(ref shutdownStarted, 1) != 0) return;
            shuttingDown = true;
            log.App("app", "Closing.");

            // 1. Say goodbye (a host closes the room for everyone). The tick thread is still running,
            //    so the goodbye goes out and the game is asked to stop.
            IRoomSession s;
            bool joining;
            lock (gate)
            {
                s = session;
                joining = phase == AppPhase.Joining;
            }
            try
            {
                if (joining) client.CancelJoin();
                else if (s != null && s.InRoom) s.Leave();
            }
            catch (Exception e)
            {
                log.App("app", "Leaving went wrong while closing (" + e.GetType().Name + ").");
            }
            lock (gate)
            {
                wantGame = false;
                launchPending = false;
                stopIssued = false;
            }
            try { engine.CancelSetup(); }
            catch (Exception) { }

            // 2. Give Dolphin a moment to close politely (the engine ends it by process id if it won't).
            long until = clock.NowMs + ShutdownGameWaitMs;
            bool ticking = tickThread != null && tickThread.IsAlive && Thread.CurrentThread != tickThread;
            Thread.Sleep(60);
            while (clock.NowMs < until)
            {
                GameProcessState g = engine.GameState;
                if (g == GameProcessState.NotRunning) break;
                if (!ticking)
                {
                    try
                    {
                        if (g != GameProcessState.Stopping) engine.StopGame();
                        engine.Tick();
                    }
                    catch (Exception) { }
                }
                Thread.Sleep(20);
            }

            // 3. Stop the heartbeat, then close everything: the router's port is given back in Close().
            stopTicking = true;
            try
            {
                if (ticking) tickThread.Join(2000);
            }
            catch (Exception) { }
            Safely("room host", delegate { host.Dispose(); });
            Safely("room client", delegate { client.Dispose(); });
            Safely("frame switch", delegate { sw.SetCaptureFile(null); sw.Dispose(); });
            Safely("game link", delegate { port.Dispose(); });
            Safely("port mapping", delegate { overlay.ReleasePortMapping(); });
            Safely("network", delegate { overlay.Close(); overlay.Dispose(); });
            log.App("app", "Closed.");
            Safely("engine", delegate { engine.Dispose(); });       // stops a game that is somehow still there; flushes the logs
            disposed = true;
        }

        public void Dispose()
        {
            Shutdown();
        }

        /// <summary>Crash path: no goodbyes, just make sure the Dolphin this app started does not outlive it.</summary>
        internal void EmergencyStop()
        {
            try { engine.StopGame(); }
            catch (Exception) { }
            try { overlay.ReleasePortMapping(); }
            catch (Exception) { }
            try { engine.Dispose(); }
            catch (Exception) { }
        }

        private void Safely(string what, Action work)
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                try { log.App("app", "Closing the " + what + " went wrong (" + e.GetType().Name + ")."); }
                catch (Exception) { }
            }
        }

        // =============================================================================================
        //  heartbeat
        // =============================================================================================

        private void TickLoop()
        {
            int faults = 0;
            // Windows' timer normally wakes a sleeping thread only every 15.6 ms; ask for 1 ms so the
            // 5 ms heartbeat really is 5 ms (room messages, keep-alives and retransmissions ride on it).
            bool fine = NativeTimer.Begin();
            try
            {
                TickUntilStopped(ref faults);
            }
            finally
            {
                if (fine) NativeTimer.End();
            }
        }

        private void TickUntilStopped(ref int faults)
        {
            while (!stopTicking)
            {
                try
                {
                    overlay.Tick();
                    host.Tick();
                    client.Tick();
                    sw.Tick();
                    port.Tick();
                    engine.Tick();
                    WatchSession();
                    GameControl();
                    Housekeeping();
                }
                catch (Exception e)
                {
                    // One bad tick must not end the heartbeat (and with it everybody's race).
                    faults++;
                    if (faults <= 20)
                    {
                        try { log.App("app", "A tick went wrong (" + e.GetType().Name + " at " + CrashReport.FirstFrame(e) + ")."); }
                        catch (Exception) { }
                    }
                }
                Thread.Sleep(TickMs);
            }
        }

        private void Housekeeping()
        {
            long now = clock.NowMs;
            bool second = false;
            bool publish = false;
            string createTimedOut = null;
            lock (gate)
            {
                if (now - lastSecondMs >= 1000)
                {
                    lastSecondMs = now;
                    second = true;
                }
                if (now - lastPublishMs >= PublishIntervalMs && Interlocked.CompareExchange(ref dirty, 0, 1) == 1)
                {
                    publish = true;
                }
                if (phase == AppPhase.Creating && pendingCreateName != null && now - createStartedMs > CreateTimeoutMs)
                {
                    createTimedOut = pendingCreateName;
                    pendingCreateName = null;
                    connectionTestRunning = false;
                }
            }
            if (createTimedOut != null)
            {
                // The test never reported back. A room on the home network is still possible.
                log.App("app", "The connection test did not finish; creating the room without it.");
                FinishCreate(createTimedOut, overlay.LastConnectionReport);
            }
            if (now - lastAdviceMs >= AdviceMs)
            {
                lastAdviceMs = now;
                Advise(now);
            }
            if (second) EverySecond(now);
            if (publish) PublishNow();
        }

        private void EverySecond(long now)
        {
            int errors = Ddo.Ui.UiFactory.WindowErrors;
            if (errors != windowErrorsLogged)
            {
                windowErrorsLogged = errors;
                log.App("ui", "The window hit a problem and carried on (" + (Ddo.Ui.UiFactory.LastWindowError ?? "unknown") + "); " + errors.ToString(CultureInfo.InvariantCulture) + " so far.");
            }

            IRoomSession s;
            lock (gate) { s = entered ? session : null; }
            if (s == null || !s.InRoom) return;
            ReportStage();
            try { s.ReportLocalGameSpeed(SpeedNow()); }
            catch (Exception) { }
            Touch();        // link figures and waiting times move every second while in a room
        }

        // =============================================================================================
        //  status and messages
        // =============================================================================================

        private void Touch()
        {
            Interlocked.Exchange(ref dirty, 1);
        }

        private void PublishNow()
        {
            if (disposed) return;
            AppStatus status;
            // One publisher at a time, so the window never gets an older picture after a newer one.
            lock (publishGate)
            {
                Interlocked.Exchange(ref dirty, 0);
                status = BuildStatus();
                current = status;
                lock (gate) { lastPublishMs = clock.NowMs; }
            }
            Action<AppStatus> h = StatusChanged;
            if (h != null) Raise(delegate { h(status); });
        }

        private AppStatus BuildStatus()
        {
            // Package reads first (no lock of ours held), then one consistent copy of our own state.
            GameProcessState game = GameProcessState.NotRunning;
            GameStage stage = GameStage.NotRunning;
            int speed = -1;
            string hostWhy = null;
            RoomSnapshot snap = null;
            IRoomSession s;
            lock (gate) { s = session; }
            try
            {
                game = engine.GameState;
                speed = SpeedNow();
                stage = StageNow();
                if (s != null && s.InRoom)
                {
                    snap = s.Snapshot;
                    if (ReferenceEquals(s, host)) hostWhy = host.WhyNotStart();
                }
            }
            catch (Exception) { }

            AppStatus st = new AppStatus();
            lock (gate)
            {
                st.Phase = phase;
                st.Setup = setup ?? new SetupStatus();
                st.SetupProgress = setupProgress;
                st.Connection = connection;
                st.ConnectionTestRunning = connectionTestRunning;
                if (phase == AppPhase.InRoom && ReferenceEquals(s, session) && snap != null)
                {
                    st.Room = snap;
                    st.IsHost = isHost;
                    st.MySlot = snap.MySlot >= 0 ? snap.MySlot : mySlot;
                    st.RoomCode = isHost ? roomCode : null;
                    st.Invite = isHost ? invite : null;
                    st.WhyNotStart = isHost ? hostWhy : null;
                }
                else if (phase == AppPhase.InRoom)
                {
                    // In the room, first picture not here yet: the window still needs to know whose room it is.
                    st.IsHost = isHost;
                    st.MySlot = mySlot;
                    st.RoomCode = isHost ? roomCode : null;
                    st.Invite = isHost ? invite : null;
                }
                st.Game = game;
                st.Stage = stage;
                st.GameSpeedPercent = speed;
                st.GameProblem = gameProblem;
                // No game runs, and none will until the player has done something about it.
                if (portTaken && game == GameProcessState.NotRunning) st.Game = GameProcessState.ExitedUnexpectedly;
            }
            return st;
        }

        private void Say(UiMessageKind kind, string text)
        {
            Say(kind, text, -1);
        }

        private void Say(UiMessageKind kind, string text, int slot)
        {
            if (string.IsNullOrEmpty(text)) return;
            UiMessage m = new UiMessage();
            m.Kind = kind;
            m.Text = text;
            m.Slot = slot;
            Action<UiMessage> h = Message;
            if (h != null) Raise(delegate { h(m); });
        }

        /// <summary>A listener that throws must not hurt the thread that had news for it.</summary>
        private void Raise(Action call)
        {
            try
            {
                call();
            }
            catch (Exception e)
            {
                try { log.App("app", "A listener went wrong (" + e.GetType().Name + " at " + CrashReport.FirstFrame(e) + ")."); }
                catch (Exception) { }
            }
        }

        // =============================================================================================
        //  small helpers
        // =============================================================================================

        private bool OpenOverlay()
        {
            if (shuttingDown) return false;
            try
            {
                if (overlay.IsOpen) return true;
                AppSettings settings = engine.SettingsStore.Load();
                OverlayOptions o = new OverlayOptions();
                o.BindAddress = options.TestMode ? options.TestLoopback.ToString() : "0.0.0.0";
                o.PreferredPort = settings.OverlayPort >= 1024 && settings.OverlayPort <= 65535 - Proto.OverlayPortCount
                    ? settings.OverlayPort : Proto.OverlayPortFirst;
                o.PortCount = Proto.OverlayPortCount;
                overlay.Open(o);
                return overlay.IsOpen;
            }
            catch (Exception e)
            {
                log.App("app", "The network could not be opened (" + e.GetType().Name + ").");
                return false;
            }
        }

        private IPEndPoint[] MyLanEndPoints()
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            try
            {
                IPEndPoint local = overlay.LocalEndPoint;
                IPAddress[] mine = environment.GetLanAddresses() ?? new IPAddress[0];
                if (local != null)
                {
                    for (int i = 0; i < mine.Length && list.Count < 4; i++) list.Add(new IPEndPoint(mine[i], local.Port));
                }
            }
            catch (Exception) { }
            return list.ToArray();
        }

        private static bool LooksLikeLoopback(string text)
        {
            IPAddress a;
            return !string.IsNullOrEmpty(text) && IPAddress.TryParse(text, out a)
                && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && IPAddress.IsLoopback(a);
        }

        /// <summary>
        /// For the scripted test run: the state of this instance in words. No address, no code, no
        /// invite - only whether there is one.
        /// </summary>
        internal string DescribeForTest(string tag)
        {
            AppStatus st = BuildStatus();
            StringBuilder sb = new StringBuilder();
            sb.Append("STATUS ").Append(tag)
                .Append(" phase=").Append(st.Phase)
                .Append(" host=").Append(st.IsHost ? "yes" : "no")
                .Append(" slot=").Append(st.MySlot.ToString(CultureInfo.InvariantCulture))
                .Append(" code=").Append(string.IsNullOrEmpty(st.RoomCode) ? "no" : "yes")
                .Append(" invite=").Append(string.IsNullOrEmpty(st.Invite) ? "no" : "yes")
                .Append(" game=").Append(st.Game)
                .Append(" stage=").Append(GameStageText.ToWire(st.Stage))
                .Append(" in_session=").Append(inSession ? "yes" : "no")
                .Append(" why_not_start=").Append(st.WhyNotStart == null ? "(none)" : "\"" + st.WhyNotStart + "\"");
            if (st.Room != null)
            {
                sb.Append("\r\n  room phase=").Append(RoomPhaseText.ToWire(st.Room.Phase))
                    .Append(" match=").Append(st.Room.Match.ToString(CultureInfo.InvariantCulture))
                    .Append(" members=").Append(st.Room.Members.Length.ToString(CultureInfo.InvariantCulture))
                    .Append(" all_pairs_verified=").Append(st.Room.AllPairsVerified() ? "yes" : "no");
                for (int i = 0; i < st.Room.Members.Length; i++)
                {
                    RoomMember m = st.Room.Members[i];
                    sb.Append("\r\n  member slot=").Append(m.Slot.ToString(CultureInfo.InvariantCulture))
                        .Append(" name=\"").Append(m.Name).Append('"')
                        .Append(" stage=").Append(GameStageText.ToWire(m.Stage));
                    for (int k = 0; k < m.Links.Length; k++)
                    {
                        sb.Append(" link").Append(m.Links[k].ToSlot.ToString(CultureInfo.InvariantCulture)).Append('=')
                            .Append(LinkPathText.ToWire(m.Links[k].Path)).Append('/')
                            .Append(m.Links[k].RttMs.ToString(CultureInfo.InvariantCulture)).Append("ms");
                    }
                }
            }
            try
            {
                OverlayCounters c = overlay.GetCounters();
                SwitchStats w = sw.GetStats();
                DolphinPortStats p = port.GetStats();
                sb.Append("\r\n  overlay sent=").Append(c.DatagramsSent).Append(" received=").Append(c.DatagramsReceived)
                    .Append(" bad_auth=").Append(c.FailedAuthentication).Append(" too_big=").Append(c.FramesTooBig)
                    .Append(" no_path=").Append(c.FramesSkippedNoPath);
                sb.Append("\r\n  switch from_game=").Append(w.FromGameTotal).Append(" forwarded=").Append(w.FromGameForwarded)
                    .Append(" from_peer=").Append(w.FromPeerTotal).Append(" delivered=").Append(w.FromPeerDelivered)
                    .Append(" dhcp_requests=").Append(w.DhcpRequests).Append(" dhcp_answers=").Append(w.DhcpAnswers)
                    .Append(" barrier_holding=").Append(sw.Barrier.IsHolding ? "yes" : "no");
                sb.Append("\r\n  game_link listening=").Append(port.IsRunning ? "yes" : "no")
                    .Append(" attached=").Append(port.IsClientAttached ? "yes" : "no")
                    .Append(" frames_from_game=").Append(p.FramesFromGame).Append(" frames_to_game=").Append(p.FramesToGame);
            }
            catch (Exception) { }
            LoopbackEnvironment test = environment as LoopbackEnvironment;
            if (test != null)
            {
                sb.Append("\r\n  test_network sends_refused_because_not_this_pc=").Append(test.RefusedSends.ToString(CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }
    }
}
