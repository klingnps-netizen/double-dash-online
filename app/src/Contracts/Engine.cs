using System;

namespace Ddo
{
    // =============================================================================================
    //  Engine package (WP-G): first-run setup, disc check, patch apply, Dolphin discovery / launch /
    //  supervision, settings, data folders, log files. Implemented in namespace Ddo.Engine.
    //  Details: CONTRACTS.md section 11.
    // =============================================================================================

    /// <summary>
    /// Where things live. DataDir is %APPDATA%\DoubleDashOnline, or the exe's own folder when an
    /// empty portable.txt lies beside the exe. All paths are absolute. Nothing is ever written to
    /// %APPDATA%\Dolphin Emulator.
    /// </summary>
    public sealed class AppPaths
    {
        public string ExeDir = "";
        public string DataDir = "";
        public bool Portable;
        /// <summary>DataDir\config.json</summary>
        public string ConfigFile = "";
        /// <summary>DataDir\game - the private patched copy (game\sys\main.dol, game\files\...).</summary>
        public string GameDir = "";
        /// <summary>DataDir\dolphin-user - the private Dolphin user folder passed with -u.</summary>
        public string DolphinUserDir = "";
        /// <summary>DataDir\logs - app.log, online.log, app.previous.log, online.previous.log.</summary>
        public string LogsDir = "";
        /// <summary>DataDir\temp - scratch space during setup; safe to delete.</summary>
        public string TempDir = "";
    }

    /// <summary>What the player chose. Stored as JSON in AppPaths.ConfigFile. Unknown keys in the file must survive a load + save.</summary>
    public sealed class AppSettings
    {
        public string PlayerName = Proto.DefaultPlayerName;
        /// <summary>Full path of Dolphin.exe, or "".</summary>
        public string DolphinPath = "";
        /// <summary>Full path of the player's own disc image, or "". Never modified.</summary>
        public string DiscImagePath = "";
        public bool Fullscreen = true;
        public int OverlayPort = Proto.OverlayPortFirst;
        /// <summary>Loopback address for the Dolphin port; "127.0.0.1" except for extra test instances.</summary>
        public string DolphinPortAddress = Proto.DolphinLoopbackAddress;
        /// <summary>The last code or invite the player joined with (kept on this PC only; never logged).</summary>
        public string LastJoinText = "";
        /// <summary>Host preference, copied into RoomSettings.DuplicateSend for new rooms.</summary>
        public bool DuplicateSend = true;
        /// <summary>Write a pcap of the game's frames to the logs folder (for developers).</summary>
        public bool CaptureFrames;
        /// <summary>The app window's own full screen (F11 / Alt+Enter). Fullscreen above is the game's.</summary>
        public bool WindowFullscreen;
        /// <summary>
        /// Developer switch. True (default): the private Dolphin profile has a memory-card folder of
        /// its own. False: no memory card at all (see CONTRACTS.md 11.3).
        /// </summary>
        public bool MemoryCard = true;

        public AppSettings Clone()
        {
            return (AppSettings)MemberwiseClone();
        }
    }

    public interface ISettingsStore
    {
        /// <summary>Never throws: a missing or damaged file gives defaults.</summary>
        AppSettings Load();
        void Save(AppSettings settings);
    }

    public sealed class DolphinInfo
    {
        /// <summary>True when Dolphin.exe and DolphinTool.exe were found and the XLink adapter option exists.</summary>
        public bool Ok;
        public string ExePath = "";
        public string ToolPath = "";
        /// <summary>As Dolphin reports it, e.g. "2612".</summary>
        public string Version = "";
        /// <summary>SHA-1 of Dolphin.exe (40 lower-case hex).</summary>
        public string Sha1 = "";
        public bool HasXlinkAdapter;
        /// <summary>Plain English when Ok is false, else null.</summary>
        public string Problem;
    }

    public sealed class DiscInfo
    {
        /// <summary>True only for GM4E01 revision 0.</summary>
        public bool Ok;
        public string Path = "";
        public string GameId = "";
        public int Revision = -1;
        /// <summary>Plain English when Ok is false, else null. E.g. "This is the European version. Double Dash Online needs the USA version."</summary>
        public string Problem;
    }

    public enum SetupStep
    {
        NotStarted = 0,
        CheckingDolphin = 1,
        CheckingDisc = 2,
        Extracting = 3,
        Patching = 4,
        PreparingProfile = 5,
        Done = 6,
        Failed = 7,
        Cancelled = 8
    }

    public sealed class SetupProgress
    {
        public SetupStep Step;
        /// <summary>0-100 across the whole setup.</summary>
        public int Percent;
        /// <summary>Plain English: what is happening, or (Failed) what went wrong and what to do.</summary>
        public string Text = "";
    }

    /// <summary>Where first-run setup stands, read from disk.</summary>
    public sealed class SetupStatus
    {
        public bool DolphinOk;
        public bool DiscChosen;
        /// <summary>The private patched copy exists and its main.dol matches the patch this app carries.</summary>
        public bool GameReady;
        /// <summary>Everything needed to launch the game is in place.</summary>
        public bool Complete;
        /// <summary>Plain English: the first thing still missing, or null.</summary>
        public string Problem;
    }

    public sealed class GameLaunch
    {
        /// <summary>Room slot 0-7. Decides the adapter address: SlotAddress.MacText(Slot).</summary>
        public int Slot;
        /// <summary>Where this app's Dolphin port listens (BBA_XLINK_IP), normally "127.0.0.1".</summary>
        public string DolphinPortAddress = Proto.DolphinLoopbackAddress;
        public bool Fullscreen = true;
        /// <summary>The room's input delay, written into the private copy of the game before it starts. 0 = the game as it is.</summary>
        public int InputDelayFrames;
    }

    public enum GameProcessState
    {
        NotRunning = 0,
        Starting = 1,
        Running = 2,
        Stopping = 3,
        /// <summary>Dolphin ended without StopGame being called (crash, or the player closed it).</summary>
        ExitedUnexpectedly = 4
    }

    /// <summary>
    /// The engine room: everything that touches the disk, Dolphin and the patched game.
    /// BeginSetup works on a worker thread; events may be raised on any thread.
    /// </summary>
    public interface IEngine : ITickable, IDisposable
    {
        AppPaths Paths { get; }
        ISettingsStore SettingsStore { get; }
        /// <summary>The file-backed log (logs\app.log and logs\online.log, previous session kept as *.previous.log).</summary>
        ILog Log { get; }

        // ---- first-run setup --------------------------------------------------------------------
        SetupStatus GetSetupStatus();
        /// <summary>Checks the given Dolphin.exe, or with null looks in the usual places. Never throws.</summary>
        DolphinInfo LocateDolphin(string exePathOrNull);
        /// <summary>Reads the disc image header with DolphinTool. Never throws. Needs a located Dolphin.</summary>
        DiscInfo VerifyDisc(string imagePath);
        /// <summary>
        /// Verifies, extracts the image to the private game folder, applies the patch manifest
        /// (refusing on any old-hash mismatch), prepares the private Dolphin user folder (locked-down
        /// profile, memory-card folder). Progress and the end (Done / Failed / Cancelled) arrive
        /// through SetupProgressChanged. The original image is never modified.
        /// </summary>
        void BeginSetup(string dolphinExePath, string discImagePath);
        void CancelSetup();
        bool IsSetupRunning { get; }
        event Action<SetupProgress> SetupProgressChanged;

        /// <summary>What this install would send in HELLO. Null until setup is complete.</summary>
        BuildFingerprint GetFingerprint();

        // ---- the game ---------------------------------------------------------------------------
        /// <summary>
        /// Starts Dolphin on the patched copy with the private user folder and the forced settings
        /// (CONTRACTS.md 11.3). The Dolphin port must already be listening. Throws
        /// InvalidOperationException if setup is not complete or a game is already running.
        /// </summary>
        void LaunchGame(GameLaunch launch);
        /// <summary>Stops the Dolphin this engine started (by process id), politely first. Safe to call when nothing runs.</summary>
        void StopGame();
        GameProcessState GameState { get; }
        /// <summary>Process id of the running Dolphin, or 0.</summary>
        int GameProcessId { get; }
        event Action<GameProcessState> GameStateChanged;
        /// <summary>Game speed in percent of full speed if the engine can tell, else -1.</summary>
        int GameSpeedPercent { get; }
        /// <summary>Plain English reason for the last launch failure or unexpected exit, or null.</summary>
        string LastGameProblem { get; }
    }
}
