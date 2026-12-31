using System;

namespace Ddo
{
    // =============================================================================================
    //  The facade between the window (Ui package, WP-F) and everything else. The Ui package talks
    //  ONLY to IAppController; the integrator implements it in src/App by wiring IEngine, IOverlay,
    //  IDolphinPort, IFrameSwitch, IRoomHost and IRoomClient. Ui builds its own fake for self-tests.
    // =============================================================================================

    public enum AppPhase
    {
        /// <summary>Setup is not complete: show the first-run pages.</summary>
        NeedsSetup = 0,
        /// <summary>Setup is running: show progress.</summary>
        SettingUp = 1,
        /// <summary>Main menu: Create a room / Join a room / Connection test / Settings.</summary>
        Ready = 2,
        /// <summary>Creating a room (connection test + room creation in progress).</summary>
        Creating = 3,
        /// <summary>Joining a room (waiting for the host's answer).</summary>
        Joining = 4,
        /// <summary>In a room: show the lobby.</summary>
        InRoom = 5
    }

    /// <summary>Everything the window needs to draw, in one immutable object. A new one after every change.</summary>
    public sealed class AppStatus
    {
        public AppPhase Phase;
        public SetupStatus Setup = new SetupStatus();
        /// <summary>The latest setup progress while Phase is SettingUp (or the final Failed line), else null.</summary>
        public SetupProgress SetupProgress;
        /// <summary>Null until a test has run.</summary>
        public ConnectionReport Connection;
        public bool ConnectionTestRunning;

        // ---- room (Phase == InRoom) ---------------------------------------------------------------
        /// <summary>Null when not in a room.</summary>
        public RoomSnapshot Room;
        public bool IsHost;
        public int MySlot = -1;
        /// <summary>Host only: "ABCD-EFGH-JKMN" or null. Show it; never log it.</summary>
        public string RoomCode;
        /// <summary>Host only: the long invite for the Copy invite button. Never log it.</summary>
        public string Invite;
        /// <summary>Host only: why Start is disabled, or null when it is enabled.</summary>
        public string WhyNotStart;

        // ---- game -----------------------------------------------------------------------------------
        public GameProcessState Game;
        public GameStage Stage;
        /// <summary>-1 = unknown.</summary>
        public int GameSpeedPercent = -1;
        /// <summary>Plain English: why the player's own game closed or did not start (from IEngine.LastGameProblem), else null.</summary>
        public string GameProblem;
    }

    public enum UiMessageKind
    {
        Info = 0,
        Warning = 1,
        /// <summary>Something failed; the player should read it.</summary>
        Error = 2
    }

    /// <summary>A sentence for the player: a toast, a banner or a dialog, as the window sees fit.</summary>
    public sealed class UiMessage
    {
        public UiMessageKind Kind;
        public string Text = "";
        /// <summary>The room slot of the player the sentence is about, or -1.</summary>
        public int Slot = -1;
    }

    /// <summary>
    /// The one interface the window uses. Every method returns at once (long work happens on worker
    /// threads). Events may be raised on ANY thread - the window marshals to its dispatcher.
    /// Methods called in the wrong phase do nothing and raise Message with a plain sentence.
    /// </summary>
    public interface IAppController : IDisposable
    {
        string AppVersion { get; }
        /// <summary>The current picture. Never null.</summary>
        AppStatus Status { get; }
        /// <summary>Raised after every change of Status (at most about 10 times a second).</summary>
        event Action<AppStatus> StatusChanged;
        /// <summary>One-off sentences: errors, "Ann joined.", "Ben lost connection.", join refusals.</summary>
        event Action<UiMessage> Message;

        // ---- settings -------------------------------------------------------------------------------
        /// <summary>A copy of the current settings.</summary>
        AppSettings GetSettings();
        void SaveSettings(AppSettings settings);

        // ---- first-run setup ------------------------------------------------------------------------
        /// <summary>Synchronous and quick. Null looks in the usual places.</summary>
        DolphinInfo CheckDolphin(string exePathOrNull);
        /// <summary>Synchronous, may take a second or two - call it off the UI thread.</summary>
        DiscInfo CheckDisc(string imagePath);
        void BeginSetup(string dolphinExePath, string discImagePath);
        void CancelSetup();

        // ---- connection -----------------------------------------------------------------------------
        void BeginConnectionTest();

        // ---- rooms ----------------------------------------------------------------------------------
        /// <summary>Phase goes Creating -> InRoom (or back to Ready with an Error message).</summary>
        void CreateRoom(string playerName);
        /// <summary>codeOrInvite is whatever the player typed or pasted. Phase goes Joining -> InRoom (or back to Ready with an Error message).</summary>
        void JoinRoom(string codeOrInvite, string playerName);
        void CancelJoin();
        /// <summary>Looks for rooms on the home network; each one found is reported through LanRoomSeen within about 1.5 s.</summary>
        void FindLanRooms();
        event Action<LanRoomEntry> LanRoomSeen;
        /// <summary>Joins a room found by FindLanRooms.</summary>
        void JoinLanRoom(LanRoomEntry room, string playerName);
        /// <summary>Guest: leave. Host: close the room for everyone. Also stops the game.</summary>
        void LeaveRoom();

        // ---- host only --------------------------------------------------------------------------------
        void StartMatch();
        void ReturnToLobby();
        void SetRoomSettings(RoomSettings settings);

        // ---- game -------------------------------------------------------------------------------------
        /// <summary>Starts (or restarts) the game for my slot. Normally automatic on entering a room; this is the "Restart game" button.</summary>
        void RestartGame();
        void StopGame();

        // ---- misc -------------------------------------------------------------------------------------
        /// <summary>Opens the logs folder in Explorer.</summary>
        void OpenLogsFolder();
        /// <summary>Stops the game, leaves the room, removes the port mapping, flushes logs. Call once when the window closes.</summary>
        void Shutdown();
    }

    /// <summary>A room seen on the home network.</summary>
    public sealed class LanRoomEntry
    {
        /// <summary>Opaque handle for JoinLanRoom.</summary>
        public long Id;
        public string HostName = "";
        public int Players;
        public int MaxPlayers = Proto.MaxPlayers;
        /// <summary>False when the match has started or the versions differ.</summary>
        public bool Joinable;
        /// <summary>Plain English when not joinable, else null.</summary>
        public string WhyNot;
    }
}
