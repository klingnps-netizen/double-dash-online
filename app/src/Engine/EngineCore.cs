using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Ddo.Engine
{
    /// <summary>The integrator's way in (CONTRACTS.md section 13).</summary>
    public static class EngineFactory
    {
        /// <summary>
        /// Creates the engine for the app whose exe lies in exeDir. It works out the data folder,
        /// rotates and opens the two log files (IEngine.Log) and loads nothing else until asked.
        /// </summary>
        public static IEngine Create(string exeDir, IClock clock)
        {
            return new EngineCore(exeDir, clock, new EngineOptions());
        }

        /// <summary>
        /// The same, for extra instances on one PC (tests, the lab): dataRootOrNull plays the part of
        /// %APPDATA%, so the data folder is dataRootOrNull\DoubleDashOnline. Null = the usual place.
        /// A portable.txt beside the exe still wins.
        /// </summary>
        public static IEngine Create(string exeDir, IClock clock, string dataRootOrNull)
        {
            EngineOptions options = new EngineOptions();
            if (!string.IsNullOrEmpty(dataRootOrNull)) options.AppDataRoot = dataRootOrNull;
            return new EngineCore(exeDir, clock, options);
        }

        /// <summary>The same, with a folder that stands in for the player's normal Dolphin settings (tests with real games).</summary>
        public static IEngine Create(string exeDir, IClock clock, string dataRootOrNull, string normalDolphinUserDir)
        {
            EngineOptions options = new EngineOptions();
            if (!string.IsNullOrEmpty(dataRootOrNull)) options.AppDataRoot = dataRootOrNull;
            if (!string.IsNullOrEmpty(normalDolphinUserDir)) options.NormalDolphinUserDirs = new string[] { normalDolphinUserDir };
            return new EngineCore(exeDir, clock, options);
        }
    }

    /// <summary>
    /// Everything that touches the disk, Dolphin and the patched game (CONTRACTS.md section 11).
    /// Thread-safe; events are raised outside the lock, on whatever thread noticed the change
    /// (the setup worker thread, or the thread that called Tick / LaunchGame / StopGame).
    /// </summary>
    internal sealed partial class EngineCore : IEngine
    {
        public const string GameRunningText = "Close the game before running setup again.";
        public const string LaunchFailedText = "Couldn't start Dolphin. Check it still works on its own and isn't blocked by your antivirus, then try again.";
        public const string ProfileFailedText = "Couldn't write the game's settings. Check there is free disk space, then try again.";
        public const string QuickExitText = "Dolphin closed as soon as it started. Open Dolphin once on its own to check it works, then try again.";
        public const string CrashedText = "Dolphin stopped unexpectedly (it may have crashed).";
        public const string ClosedText = "The game was closed.";
        public const string NoWindowText = "Dolphin started but its window never appeared, so it was stopped. Try again.";
        public const string NotSetUpText = "The game hasn't been set up yet.";
        public const string NeedsRebuildText = "The game files need to be set up again for this version of Double Dash Online.";
        public const string ChooseDiscText = "Choose your Mario Kart: Double Dash!! disc image.";
        private const int QuickExitMs = 5000;
        private const int WindowPollMs = 250;

        private readonly object gate = new object();
        private readonly EngineOptions options;
        private readonly IClock clock;
        private readonly AppPaths paths;
        private readonly FileLog fileLog;
        private readonly SettingsFile settings;
        private readonly DolphinFinder finder;
        private bool disposed;

        // The game process.
        private JobObject job;
        private GameProcess game;
        private GameProcessState gameState = GameProcessState.NotRunning;
        private long gameStartedMs;
        private long gameStopDeadlineMs;
        private long lastWindowPollMs;
        private string lastGameProblem;

        // Small caches so GetSetupStatus can be called freely.
        private string lastLocatedDolphin;
        private string lastLoggedDolphin;
        private readonly Dictionary<string, string[]> hashCache = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        private string patchCacheKey;
        private PatchPackage patchCache;
        private string patchCacheProblem;

        public event Action<SetupProgress> SetupProgressChanged;
        public event Action<GameProcessState> GameStateChanged;

        internal EngineCore(string exeDir, IClock clock, EngineOptions options)
        {
            this.options = options ?? new EngineOptions();
            this.clock = clock ?? new SystemClock();
            paths = PathLayout.Build(exeDir, this.options.AppDataRoot);
            PathLayout.EnsureDir(paths.DataDir);
            fileLog = new FileLog(paths.LogsDir, this.clock);
            settings = new SettingsFile(paths.ConfigFile, fileLog);
            finder = new DolphinFinder(paths.ExeDir, this.options.DolphinSearchDirs, fileLog);
            fileLog.App("engine", "Data folder: " + LogSafe.PathText(paths.DataDir) + (paths.Portable ? " (portable mode)." : "."));
            // Leftovers of a finished or failed swap are never needed again.
            PathLayout.DeleteTree(Path.Combine(paths.TempDir, PathLayout.OldGameFolderName));
        }

        public AppPaths Paths { get { return paths; } }
        public ISettingsStore SettingsStore { get { return settings; } }
        public ILog Log { get { return fileLog; } }
        internal FileLog FileLog { get { return fileLog; } }

        // =========================================================================================
        //  Where setup stands
        // =========================================================================================

        public DolphinInfo LocateDolphin(string exePathOrNull)
        {
            DolphinInfo info;
            try
            {
                if (!string.IsNullOrEmpty(exePathOrNull))
                {
                    info = finder.Locate(exePathOrNull, null);
                    // The player's own pick is the Dolphin used from here on (VerifyDisc needs its tool).
                    if (info.Ok)
                    {
                        lock (gate) { lastLocatedDolphin = info.ExePath; }
                    }
                }
                else
                {
                    info = CurrentDolphin();
                }
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Looking for Dolphin failed (" + LogSafe.Error(e) + ").");
                info = new DolphinInfo();
                info.Problem = DolphinFinder.NotFoundText;
            }
            if (info.Ok) info = WithControllerCaution(info);
            string key = (info.ExePath ?? "") + "|" + info.Ok + "|" + info.Sha1 + "|" + info.Problem;
            bool logIt;
            lock (gate)
            {
                logIt = key != lastLoggedDolphin;
                lastLoggedDolphin = key;
            }
            if (logIt)
            {
                if (info.Ok)
                {
                    fileLog.App("engine", "Dolphin found at " + LogSafe.PathText(info.ExePath) + ", version "
                        + (info.Version.Length > 0 ? info.Version : "unknown") + ", fingerprint " + info.Sha1 + ".");
                    if (info.Problem != null) fileLog.App("engine", info.Problem);
                }
                else
                {
                    fileLog.App("engine", "Dolphin is not ready: " + (info.Problem ?? "unknown problem"));
                }
            }
            return info;
        }

        /// <summary>
        /// A good Dolphin in which no controller is set up stays good (Ok), but Problem then says so.
        /// Looked at afresh every time, so it goes away once the player has set one up. The answer is
        /// a copy: the finder hands out one shared DolphinInfo per Dolphin.exe.
        /// </summary>
        private DolphinInfo WithControllerCaution(DolphinInfo found)
        {
            string source = ProfileWriter.FindSource(paths.DolphinUserDir, NormalUserDirs(found.ExePath));
            string caution = ControllerCheck.Caution(paths.DolphinUserDir, source);
            if (caution == null) return found;
            DolphinInfo info = new DolphinInfo();
            info.Ok = found.Ok;
            info.ExePath = found.ExePath;
            info.ToolPath = found.ToolPath;
            info.Version = found.Version;
            info.Sha1 = found.Sha1;
            info.HasXlinkAdapter = found.HasXlinkAdapter;
            info.Problem = caution;
            return info;
        }

        private string[] NormalUserDirs(string dolphinExePath)
        {
            return options.NormalDolphinUserDirs ?? ProfileWriter.NormalUserDirs(dolphinExePath);
        }

        /// <summary>
        /// The Dolphin this install would use right now: the one picked or found this session, else
        /// the remembered one, else the first good one found.
        /// </summary>
        private DolphinInfo CurrentDolphin()
        {
            string hint;
            lock (gate) { hint = lastLocatedDolphin; }
            if (!string.IsNullOrEmpty(hint))
            {
                DolphinInfo picked = finder.Check(hint).Info;
                if (picked.Ok) return picked;
            }
            string remembered = settings.Load().DolphinPath;
            DolphinInfo info = finder.Locate(null, remembered);
            if (info.Ok)
            {
                lock (gate) { lastLocatedDolphin = info.ExePath; }
            }
            return info;
        }

        public DiscInfo VerifyDisc(string imagePath)
        {
            try
            {
                DolphinInfo dolphin = CurrentDolphin();
                string tool = dolphin.ToolPath;
                DiscInfo info = DiscChecker.Verify(tool, imagePath, options.HeaderTimeoutMs, null, fileLog);
                fileLog.App("engine", info.Ok
                    ? "Disc image checked: " + info.GameId + " revision " + info.Revision.ToString(CultureInfo.InvariantCulture) + "."
                    : "Disc image refused: " + (info.Problem ?? "unknown problem"));
                return info;
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Checking the disc image failed (" + LogSafe.Error(e) + ").");
                DiscInfo bad = new DiscInfo();
                bad.Path = imagePath ?? "";
                bad.Problem = DiscChecker.ToolFailedText;
                return bad;
            }
        }

        public SetupStatus GetSetupStatus()
        {
            SetupStatus status = new SetupStatus();
            try
            {
                AppSettings s = settings.Load();
                DolphinInfo dolphin = CurrentDolphin();
                status.DolphinOk = dolphin.Ok;

                string patchProblem;
                PatchPackage patch = LoadPatch(out patchProblem);
                GameMarker marker = ReadGameMarker();
                string dolSha = marker == null ? null : GameDolSha1();
                status.GameReady = patch != null && marker != null && dolSha != null
                    && string.Equals(marker.Patch, patch.Version, StringComparison.Ordinal)
                    && Hashing.SameHex(marker.DolSha1, dolSha)
                    && (patch.ResultDolSha1.Length == 0 || Hashing.SameHex(patch.ResultDolSha1, dolSha))
                    && ListedFilesArePatched(patch);

                bool discThere = false;
                try { discThere = !string.IsNullOrEmpty(s.DiscImagePath) && File.Exists(s.DiscImagePath); }
                catch (Exception) { discThere = false; }
                status.DiscChosen = status.GameReady || discThere;
                status.Complete = status.DolphinOk && status.GameReady;

                if (!status.DolphinOk) status.Problem = dolphin.Problem ?? DolphinFinder.NotFoundText;
                else if (patch == null) status.Problem = patchProblem ?? PatchPackage.MissingText;
                else if (!status.GameReady)
                {
                    if (marker != null) status.Problem = NeedsRebuildText;
                    else if (!status.DiscChosen) status.Problem = ChooseDiscText;
                    else status.Problem = NotSetUpText;
                }
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Reading the setup status failed (" + LogSafe.Error(e) + ").");
                status.Complete = false;
                status.Problem = NotSetUpText;
            }
            return status;
        }

        public BuildFingerprint GetFingerprint()
        {
            try
            {
                SetupStatus status = GetSetupStatus();
                if (!status.Complete) return null;
                GameMarker marker = ReadGameMarker();
                DolphinInfo dolphin = CurrentDolphin();
                string dolSha = GameDolSha1();
                if (marker == null || dolSha == null || !dolphin.Ok) return null;
                BuildFingerprint f = new BuildFingerprint();
                f.Protocol = Proto.ProtocolVersion;
                f.AppVersion = Proto.AppVersion;
                f.Game = marker.Game;
                f.Rev = marker.Rev;
                f.PatchVersion = marker.Patch;
                f.DolSha1 = dolSha;
                f.DolphinSha1 = dolphin.Sha1;
                f.DolphinVersion = dolphin.Version;
                return f;
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Building the fingerprint failed (" + LogSafe.Error(e) + ").");
                return null;
            }
        }

        // ---- the patch this app carries ---------------------------------------------------------

        private PatchPackage LoadPatch(out string problem)
        {
            problem = null;
            string file = PatchPackage.FindFile(paths.ExeDir);
            if (file == null)
            {
                problem = PatchPackage.MissingText;
                return null;
            }
            string key;
            try
            {
                FileInfo info = new FileInfo(file);
                key = file + "|" + info.Length.ToString(CultureInfo.InvariantCulture) + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                problem = PatchPackage.MissingText;
                return null;
            }
            lock (gate)
            {
                if (key == patchCacheKey)
                {
                    problem = patchCacheProblem;
                    return patchCache;
                }
            }
            PatchPackage loaded = null;
            string loadProblem = null;
            try
            {
                loaded = PatchPackage.Load(file);
                fileLog.App("engine", "Online patch " + loaded.Version + " loaded (" + loaded.Ops.Count.ToString(CultureInfo.InvariantCulture) + " changes).");
            }
            catch (PatchPackage.PatchFormatException e)
            {
                loadProblem = e.Message;
                fileLog.App("engine", "The online patch file can't be used: " + LogFormat.Clean(e.Detail ?? "") + ".");
            }
            lock (gate)
            {
                patchCacheKey = key;
                patchCache = loaded;
                patchCacheProblem = loadProblem;
            }
            problem = loadProblem;
            return loaded;
        }

        // ---- the private game copy --------------------------------------------------------------

        private sealed class GameMarker
        {
            public string Patch = "";
            public string DolSha1 = "";
            public string Game = "";
            public int Rev = -1;
        }

        private GameMarker ReadGameMarker()
        {
            try
            {
                string file = Path.Combine(paths.GameDir, PathLayout.GameMarkerName);
                if (!File.Exists(file)) return null;
                JsonObject obj;
                if (!Json.TryParseObject(File.ReadAllText(file, Encoding.UTF8), out obj)) return null;
                GameMarker m = new GameMarker();
                m.Patch = obj.GetString("patch", "") ?? "";
                m.DolSha1 = obj.GetString("dol_sha1", "") ?? "";
                m.Game = obj.GetString("game", "") ?? "";
                m.Rev = obj.GetInt("rev", -1);
                if (m.Patch.Length == 0 || !Hashing.IsSha1Hex(m.DolSha1)) return null;
                return m;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>SHA-1 of game\sys\main.dol, remembered until the file changes. Null when it is missing.</summary>
        private string GameDolSha1()
        {
            return CachedSha1(PathLayout.MainDol(paths.GameDir));
        }

        /// <summary>
        /// Every file the patch lists is the patched one - not only the program file: most of what
        /// patch 1.0.0 changes is artwork in archives (gamepatch/PATCH-FORMAT.md).
        /// </summary>
        private bool ListedFilesArePatched(PatchPackage patch)
        {
            for (int i = 0; i < patch.Files.Count; i++)
            {
                PatchFileRow row = patch.Files[i];
                string file = Path.Combine(paths.GameDir, row.Path.Replace('/', Path.DirectorySeparatorChar));
                string sha = CachedSha1(file);
                if (sha == null || !Hashing.SameHex(sha, row.NewSha1)) return false;
            }
            return true;
        }

        /// <summary>SHA-1 of a file, remembered until its size or time of last change differs. Null when it is missing.</summary>
        private string CachedSha1(string file)
        {
            try
            {
                FileInfo info = new FileInfo(file);
                if (!info.Exists) return null;
                string key = info.Length.ToString(CultureInfo.InvariantCulture) + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
                lock (gate)
                {
                    string[] known;
                    if (hashCache.TryGetValue(file, out known) && known[0] == key) return known[1];
                }
                string sha = string.Equals(file, PathLayout.MainDol(paths.GameDir), StringComparison.OrdinalIgnoreCase)
                    ? RacePatch.Fingerprint(file) : Hashing.Sha1HexOfFile(file);
                lock (gate)
                {
                    hashCache[file] = new string[] { key, sha };
                }
                return sha;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // =========================================================================================
        //  The game
        // =========================================================================================

        public GameProcessState GameState
        {
            get { lock (gate) { return gameState; } }
        }

        public int GameProcessId
        {
            get
            {
                lock (gate)
                {
                    bool alive = game != null && (gameState == GameProcessState.Starting || gameState == GameProcessState.Running || gameState == GameProcessState.Stopping);
                    return alive ? game.Id : 0;
                }
            }
        }

        /// <summary>No proven way to read the game's speed from outside Dolphin yet, so this stays -1.</summary>
        public int GameSpeedPercent { get { return -1; } }

        public string LastGameProblem
        {
            get { lock (gate) { return lastGameProblem; } }
        }

        public void LaunchGame(GameLaunch launch)
        {
            if (launch == null) throw new ArgumentNullException("launch");
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("engine");
                if (IsGameAlive()) throw new InvalidOperationException("A game is already running.");
                if (setupRunning) throw new InvalidOperationException("Setup is still running.");
            }
            SetupStatus status = GetSetupStatus();
            if (!status.Complete) throw new InvalidOperationException("Setup is not complete: " + (status.Problem ?? NotSetUpText));

            DolphinInfo dolphin = CurrentDolphin();
            string mainDol = PathLayout.MainDol(paths.GameDir);
            // Throws ArgumentException for a slot outside 0-7 or a non-loopback address: the caller's mistake.
            string[] args = LaunchCommand.BuildArguments(paths.DolphinUserDir, mainDol, launch);

            // Dolphin's XLink adapter talks to UDP 34523 and nothing else. If another program has that
            // port (the real XLink Kai, most likely) the game would be talking to it, not to us.
            PortHolder holder = PortProbe.Find(launch.DolphinPortAddress, options.DolphinUdpPort);
            if (holder.Other)
            {
                fileLog.App("engine", "Not starting the game: another program"
                    + (holder.OtherProcessName.Length > 0 ? " (" + holder.OtherProcessName + ")" : "")
                    + " is using the port the game needs.");
                FailLaunch(Texts.XlinkRunning);
                return;
            }
            if (holder.Free)
            {
                fileLog.App("engine", "Warning: nothing is listening for the game's network adapter yet. The game will start, but Online Race will not find anyone.");
            }

            try
            {
                ProfileResult profile = ProfileWriter.Write(BuildProfileRequest(dolphin.ExePath, SlotAddress.MacText(launch.Slot), launch.DolphinPortAddress, launch.Fullscreen));
                LogProfile(profile);
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Couldn't write the private Dolphin settings (" + LogSafe.Error(e) + ").");
                FailLaunch(ProfileFailedText);
                return;
            }

            try
            {
                if (!RacePatch.Write(mainDol, launch.InputDelayFrames))
                {
                    fileLog.App("engine", "The game's program is not the one the button delay belongs to.");
                    FailLaunch(NeedsRebuildText);
                    return;
                }
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Couldn't write the button delay into the game (" + LogSafe.Error(e) + ").");
                FailLaunch(ProfileFailedText);
                return;
            }

            GameProcess started;
            try
            {
                JobObject j = EnsureJob();
                started = GameProcess.Start(dolphin.ExePath, args, Path.GetDirectoryName(dolphin.ExePath), j, false);
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Dolphin could not be started (" + LogSafe.Error(e) + ").");
                FailLaunch(LaunchFailedText);
                return;
            }
            if (!started.InJob)
            {
                fileLog.App("engine", "Warning: Dolphin could not be tied to this app (Windows error "
                    + started.JobError.ToString(CultureInfo.InvariantCulture) + "). It will still be stopped when you leave, but not if this app crashes.");
            }
            started.OptOutOfPowerThrottling();
            bool tooLate = false;
            lock (gate)
            {
                if (disposed || game != null && IsGameAlive())
                {
                    tooLate = true;
                }
                else
                {
                    if (game != null) game.Dispose();
                    game = started;
                    gameStartedMs = clock.NowMs;
                    lastWindowPollMs = gameStartedMs;
                    lastGameProblem = null;
                    gameState = GameProcessState.Starting;
                }
            }
            if (tooLate)
            {
                started.Kill();
                started.Dispose();
                throw new InvalidOperationException("A game is already running.");
            }
            fileLog.App("engine", "Game started for " + LogFormat.Player(launch.Slot) + " (process " + started.Id.ToString(CultureInfo.InvariantCulture)
                + ", " + (launch.Fullscreen ? "full screen" : "window") + ", button delay " + launch.InputDelayFrames.ToString(CultureInfo.InvariantCulture) + ").");
            fileLog.Online("engine", "The game was started.");
            RaiseGameState(GameProcessState.Starting);
        }

        private void FailLaunch(string problem)
        {
            lock (gate)
            {
                lastGameProblem = problem;
                gameState = GameProcessState.ExitedUnexpectedly;
            }
            RaiseGameState(GameProcessState.ExitedUnexpectedly);
        }

        private bool IsGameAlive()
        {
            return gameState == GameProcessState.Starting || gameState == GameProcessState.Running || gameState == GameProcessState.Stopping;
        }

        private JobObject EnsureJob()
        {
            lock (gate)
            {
                if (job == null) job = new JobObject();
                return job;
            }
        }

        private bool MemoryCardWanted()
        {
            try
            {
                AppSettings s = settings.Load();
                return s == null || s.MemoryCard;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private ProfileRequest BuildProfileRequest(string dolphinExePath, string macText, string xlinkAddress, bool fullscreen)
        {
            ProfileRequest r = new ProfileRequest();
            r.UserDir = paths.DolphinUserDir;
            r.MacText = macText;
            r.XlinkAddress = xlinkAddress;
            r.Fullscreen = fullscreen;
            r.EscapeStopsGame = options.EscapeStopsGame;
            // Two switches, both must say yes: the build's (EngineOptions) and the player's config.json
            // ("memory_card", a developer switch; CONTRACTS.md 11.3).
            r.MemoryCard = options.MemoryCard && MemoryCardWanted();
            r.NormalUserDirs = NormalUserDirs(dolphinExePath);
            r.SaveSeedDirs = new string[]
            {
                Path.Combine(paths.DataDir, "save-seed"),
                Path.Combine(Path.Combine(paths.ExeDir, PathLayout.PatchFolderName), "save")
            };
            return r;
        }

        private void LogProfile(ProfileResult profile)
        {
            fileLog.App("engine", "Private Dolphin settings written" + (profile.ControllerCopied ? ", controller settings copied from your normal Dolphin" : "")
                + (profile.SaveFilesSeeded > 0 ? ", shared save file put in place" : "") + ".");
            for (int i = 0; i < profile.Notes.Count; i++) fileLog.App("engine", profile.Notes[i]);
        }

        public void StopGame()
        {
            GameProcessState? raise = null;
            lock (gate)
            {
                if (game == null || !IsGameAlive())
                {
                    if (gameState == GameProcessState.ExitedUnexpectedly)
                    {
                        gameState = GameProcessState.NotRunning;
                        raise = GameProcessState.NotRunning;
                    }
                }
                else if (gameState != GameProcessState.Stopping)
                {
                    int asked = 0;
                    try { asked = game.RequestClose(); } catch (Exception) { asked = 0; }
                    gameState = GameProcessState.Stopping;
                    raise = GameProcessState.Stopping;
                    if (asked > 0)
                    {
                        gameStopDeadlineMs = clock.NowMs + options.PoliteStopMs;
                    }
                    else
                    {
                        // No window to ask: stop it now.
                        gameStopDeadlineMs = clock.NowMs;
                        ForceStopLocked();
                    }
                }
            }
            if (raise.HasValue)
            {
                if (raise.Value == GameProcessState.Stopping) fileLog.App("engine", "Stopping the game.");
                RaiseGameState(raise.Value);
            }
            PollGame();
        }

        // Caller holds the lock.
        private void ForceStopLocked()
        {
            if (game == null) return;
            if (job != null && game.InJob) job.TerminateAll();
            game.Kill();
            game.WaitForExit(2000);
        }

        public void Tick()
        {
            PollGame();
        }

        /// <summary>Looks at the game process and moves the state on. Cheap; called from Tick and after StopGame.</summary>
        private void PollGame()
        {
            GameProcessState? raise = null;
            string logLine = null;
            lock (gate)
            {
                if (game == null || !IsGameAlive()) return;
                long now = clock.NowMs;
                if (game.HasExited)
                {
                    int code = game.ExitCode;
                    long lived = now - gameStartedMs;
                    bool wanted = gameState == GameProcessState.Stopping;
                    GameProcessState before = gameState;
                    game.Dispose();
                    game = null;
                    if (wanted)
                    {
                        gameState = GameProcessState.NotRunning;
                        logLine = "The game has stopped.";
                    }
                    else
                    {
                        gameState = GameProcessState.ExitedUnexpectedly;
                        if (before == GameProcessState.Starting && lived < QuickExitMs) lastGameProblem = QuickExitText;
                        else if (code == 0) lastGameProblem = ClosedText;
                        else lastGameProblem = CrashedText;
                        logLine = "The game ended on its own after " + (lived / 1000).ToString(CultureInfo.InvariantCulture)
                            + " seconds (exit code " + code.ToString(CultureInfo.InvariantCulture) + ").";
                    }
                    raise = gameState;
                }
                else if (gameState == GameProcessState.Stopping)
                {
                    if (now >= gameStopDeadlineMs)
                    {
                        ForceStopLocked();
                        if (game.HasExited)
                        {
                            game.Dispose();
                            game = null;
                            gameState = GameProcessState.NotRunning;
                            raise = gameState;
                            logLine = "The game did not close when asked, so it was stopped.";
                        }
                    }
                }
                else if (gameState == GameProcessState.Starting)
                {
                    if (now - lastWindowPollMs >= WindowPollMs)
                    {
                        lastWindowPollMs = now;
                        bool window = false;
                        try { window = game.HasWindow; } catch (Exception) { window = false; }
                        if (window)
                        {
                            gameState = GameProcessState.Running;
                            raise = gameState;
                            logLine = "The game window is up.";
                        }
                        else if (now - gameStartedMs >= Proto.GameStartTimeoutMs)
                        {
                            ForceStopLocked();
                            game.Dispose();
                            game = null;
                            gameState = GameProcessState.ExitedUnexpectedly;
                            lastGameProblem = NoWindowText;
                            raise = gameState;
                            logLine = "Dolphin showed no window for a minute and was stopped.";
                        }
                    }
                }
            }
            if (logLine != null) fileLog.App("engine", logLine);
            if (raise.HasValue)
            {
                if (raise.Value == GameProcessState.ExitedUnexpectedly) fileLog.Online("engine", "The game closed unexpectedly.");
                else if (raise.Value == GameProcessState.NotRunning) fileLog.Online("engine", "The game was stopped.");
                RaiseGameState(raise.Value);
            }
        }

        private void RaiseGameState(GameProcessState state)
        {
            Action<GameProcessState> handler = GameStateChanged;
            if (handler == null) return;
            try
            {
                handler(state);
            }
            catch (Exception e)
            {
                fileLog.App("engine", "A listener failed while handling a game state change (" + LogSafe.Error(e) + ").");
            }
        }

        // =========================================================================================
        //  Shutting down
        // =========================================================================================

        public void Dispose()
        {
            Thread worker;
            GameProcess g;
            JobObject j;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                setupCancel = true;
                worker = setupThread;
                g = game;
                j = job;
            }
            try
            {
                if (worker != null && worker != Thread.CurrentThread) worker.Join(5000);
            }
            catch (Exception) { }
            try
            {
                if (g != null && !g.HasExited)
                {
                    int asked = 0;
                    try { asked = g.RequestClose(); } catch (Exception) { asked = 0; }
                    if (asked == 0 || !g.WaitForExit(options.DisposeStopMs))
                    {
                        if (j != null && g.InJob) j.TerminateAll();
                        g.Kill();
                        g.WaitForExit(2000);
                    }
                }
            }
            catch (Exception) { }
            lock (gate)
            {
                if (game != null)
                {
                    game.Dispose();
                    game = null;
                }
                gameState = GameProcessState.NotRunning;
                if (job != null)
                {
                    // Closing the job handle ends anything that is somehow still in it.
                    job.Dispose();
                    job = null;
                }
            }
            fileLog.App("engine", "Engine closed.");
            fileLog.Dispose();
        }
    }
}
