using System;
using System.Collections.Generic;

namespace Ddo.Ui.SelfTest
{
    /// <summary>
    /// A scripted stand-in for the whole app behind the window: no network, no game, no disk.
    /// Tests set the status they want to see, and read back which controller methods the window
    /// called. With AutoPhases on it also makes the obvious phase changes by itself (Create ->
    /// Creating, Join -> Joining, Cancel -> Ready ...), the way the real controller would.
    /// </summary>
    internal sealed class FakeAppController : IAppController
    {
        public readonly List<string> Calls = new List<string>();
        public bool AutoPhases = true;
        /// <summary>What CheckDolphin answers; null = "found, fine".</summary>
        public DolphinInfo DolphinAnswer;
        /// <summary>What CheckDisc answers; null = "the right game".</summary>
        public DiscInfo DiscAnswer;
        public RoomSettings LastRoomSettings;
        public bool ShutdownCalled;

        private AppStatus status = new AppStatus();
        private AppSettings settings = new AppSettings();

        public FakeAppController()
        {
            settings.PlayerName = "Ann";
            settings.DolphinPath = "C:\\Games\\Dolphin-x64\\Dolphin.exe";
            settings.DiscImagePath = "D:\\Discs\\Double Dash (USA).rvz";
            status.Phase = AppPhase.Ready;
            status.Setup.Complete = true;
        }

        public string AppVersion { get { return Proto.AppVersion; } }
        public AppStatus Status { get { return status; } }
        public event Action<AppStatus> StatusChanged;
        public event Action<UiMessage> Message;
        public event Action<LanRoomEntry> LanRoomSeen;

        // ---- what a test does to it -----------------------------------------------------------------

        public void Set(AppStatus next)
        {
            status = next;
            Action<AppStatus> handler = StatusChanged;
            if (handler != null) handler(next);
        }

        public void Say(UiMessageKind kind, string text)
        {
            UiMessage message = new UiMessage();
            message.Kind = kind;
            message.Text = text;
            Action<UiMessage> handler = Message;
            if (handler != null) handler(message);
        }

        public void SeeLanRoom(LanRoomEntry room)
        {
            Action<LanRoomEntry> handler = LanRoomSeen;
            if (handler != null) handler(room);
        }

        public void SetSettingsQuietly(AppSettings next)
        {
            settings = next.Clone();
        }

        public int CountCalls(string prefix)
        {
            int count = 0;
            for (int i = 0; i < Calls.Count; i++)
            {
                if (Calls[i].StartsWith(prefix, StringComparison.Ordinal)) count++;
            }
            return count;
        }

        public string LastCall { get { return Calls.Count == 0 ? "" : Calls[Calls.Count - 1]; } }

        // ---- IAppController -------------------------------------------------------------------------

        public AppSettings GetSettings()
        {
            return settings.Clone();
        }

        public void SaveSettings(AppSettings next)
        {
            settings = next.Clone();
            Calls.Add("SaveSettings:" + settings.PlayerName + "|" + settings.Fullscreen + "|" + settings.DuplicateSend + "|" + settings.DolphinPath);
        }

        public DolphinInfo CheckDolphin(string exePathOrNull)
        {
            Calls.Add("CheckDolphin:" + (exePathOrNull ?? "(usual places)"));
            if (DolphinAnswer != null) return DolphinAnswer;
            DolphinInfo info = new DolphinInfo();
            info.Ok = true;
            info.ExePath = exePathOrNull ?? "C:\\Games\\Dolphin-x64\\Dolphin.exe";
            info.ToolPath = "C:\\Games\\Dolphin-x64\\DolphinTool.exe";
            info.Version = "2612";
            info.HasXlinkAdapter = true;
            return info;
        }

        public DiscInfo CheckDisc(string imagePath)
        {
            Calls.Add("CheckDisc:" + imagePath);
            if (DiscAnswer != null) return DiscAnswer;
            DiscInfo info = new DiscInfo();
            info.Ok = true;
            info.Path = imagePath;
            info.GameId = Proto.GameId;
            info.Revision = 0;
            return info;
        }

        public void BeginSetup(string dolphinExePath, string discImagePath)
        {
            Calls.Add("BeginSetup:" + dolphinExePath + "|" + discImagePath);
            if (!AutoPhases) return;
            AppStatus next = Scenes.NeedsSetup();
            next.Phase = AppPhase.SettingUp;
            next.SetupProgress = new SetupProgress();
            next.SetupProgress.Step = SetupStep.CheckingDolphin;
            next.SetupProgress.Percent = 2;
            next.SetupProgress.Text = "Checking Dolphin...";
            Set(next);
        }

        public void CancelSetup()
        {
            Calls.Add("CancelSetup");
            if (!AutoPhases) return;
            AppStatus next = Scenes.NeedsSetup();
            next.SetupProgress = new SetupProgress();
            next.SetupProgress.Step = SetupStep.Cancelled;
            Set(next);
        }

        public void BeginConnectionTest()
        {
            Calls.Add("BeginConnectionTest");
            if (!AutoPhases) return;
            AppStatus next = Scenes.Copy(status);
            next.ConnectionTestRunning = true;
            Set(next);
        }

        public void CreateRoom(string playerName)
        {
            Calls.Add("CreateRoom:" + playerName);
            if (!AutoPhases) return;
            AppStatus next = Scenes.Copy(status);
            next.Phase = AppPhase.Creating;
            Set(next);
        }

        public void JoinRoom(string codeOrInvite, string playerName)
        {
            Calls.Add("JoinRoom:" + codeOrInvite + "|" + playerName);
            if (!AutoPhases) return;
            AppStatus next = Scenes.Copy(status);
            next.Phase = AppPhase.Joining;
            Set(next);
        }

        public void CancelJoin()
        {
            Calls.Add("CancelJoin");
            if (!AutoPhases) return;
            AppStatus next = Scenes.Copy(status);
            next.Phase = AppPhase.Ready;
            Set(next);
        }

        public void FindLanRooms()
        {
            Calls.Add("FindLanRooms");
        }

        public void JoinLanRoom(LanRoomEntry room, string playerName)
        {
            Calls.Add("JoinLanRoom:" + (room == null ? "null" : room.Id.ToString()) + "|" + playerName);
            if (!AutoPhases) return;
            AppStatus next = Scenes.Copy(status);
            next.Phase = AppPhase.Joining;
            Set(next);
        }

        public void LeaveRoom()
        {
            Calls.Add("LeaveRoom");
            if (!AutoPhases) return;
            Set(Scenes.Ready());
        }

        public void StartMatch()
        {
            Calls.Add("StartMatch");
        }

        public void ReturnToLobby()
        {
            Calls.Add("ReturnToLobby");
        }

        public void SetRoomSettings(RoomSettings next)
        {
            LastRoomSettings = next;
            Calls.Add("SetRoomSettings:" + next.DuplicateSend + "|" + next.AutoStart + "|" + next.RequireSameDolphin);
        }

        public void RestartGame()
        {
            Calls.Add("RestartGame");
        }

        public void StopGame()
        {
            Calls.Add("StopGame");
        }

        public void OpenLogsFolder()
        {
            Calls.Add("OpenLogsFolder");
        }

        public void Shutdown()
        {
            ShutdownCalled = true;
            Calls.Add("Shutdown");
        }

        public void Dispose()
        {
        }
    }
}
