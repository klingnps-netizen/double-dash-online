using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Ui.SelfTest
{
    /// <summary>Builds room snapshots for the scenes. Addresses are documentation addresses, never real ones.</summary>
    internal sealed class RoomBuilder
    {
        public static readonly string[] ShortNames = new string[] { "Ann", "Ben", "Cleo", "Dev", "Eli", "Fay", "Gus", "Hana" };
        /// <summary>Eight names of exactly 20 characters, including the widest and the narrowest a font can make.</summary>
        public static readonly string[] LongNames = new string[]
        {
            "WWWWWWWWWWWWWWWWWWWW", "Maximilian_the_Great", "xX_DriftKing_2004_Xx", "Bartholomew Jenkins!",
            "MMMMMMMMMMMMMMMMMMMM", "iiiiiiiiiiiiiiiiiiii", "The Quick Brown Fox1", "ABCDEFGHIJKLMNOPQRST"
        };

        public int Players = 2;
        public bool Long;
        public int MySlot;
        public RoomPhase Phase = RoomPhase.Lobby;
        public int Match = 1;
        public string Code = "XFGV-9Z91-KBXX";
        public string Why;
        public RoomSettings Settings = new RoomSettings();
        public GameStage[] Stages = new GameStage[Proto.MaxPlayers];
        public int[] Speeds = new int[Proto.MaxPlayers];
        public bool[] OtherDolphin = new bool[Proto.MaxPlayers];
        /// <summary>Round trip for a pair; default 8 ms plus a little per slot.</summary>
        public Func<int, int, int> Rtt;
        /// <summary>Path for a pair; default direct.</summary>
        public Func<int, int, LinkPath> Path;

        public RoomBuilder()
        {
            for (int i = 0; i < Proto.MaxPlayers; i++)
            {
                Stages[i] = GameStage.AskedForAddress;
                Speeds[i] = -1;
            }
        }

        public RoomSnapshot Build()
        {
            RoomSnapshot room = new RoomSnapshot();
            room.Revision = 7;
            room.Code = Code;
            room.Phase = Phase;
            room.Match = Match;
            room.MySlot = MySlot;
            room.Settings = Settings;
            room.WhyNotStart = Why;
            List<RoomMember> members = new List<RoomMember>();
            for (int slot = 0; slot < Players; slot++)
            {
                RoomMember m = new RoomMember();
                m.Slot = slot;
                m.Epoch = slot + 1;
                m.Name = Long ? LongNames[slot] : ShortNames[slot];
                m.Stage = Stages[slot];
                m.GameSpeedPercent = Speeds[slot];
                m.DolphinDiffers = OtherDolphin[slot];
                m.EndPoints = new IPEndPoint[] { new IPEndPoint(IPAddress.Parse("203.0.113." + (slot + 1)), 47820) };
                List<LinkReport> links = new List<LinkReport>();
                for (int other = 0; other < Players; other++)
                {
                    if (other == slot) continue;
                    int a = Math.Min(slot, other);
                    int b = Math.Max(slot, other);
                    LinkReport report = new LinkReport();
                    report.ToSlot = other;
                    report.Path = Path == null ? LinkPath.Direct : Path(a, b);
                    report.RttMs = report.Path == LinkPath.None ? -1 : (Rtt == null ? 8 + a + b : Rtt(a, b));
                    report.JitterMs = 1;
                    links.Add(report);
                }
                m.Links = links.ToArray();
                members.Add(m);
            }
            room.Members = members.ToArray();
            return room;
        }
    }

    /// <summary>Ready-made app states for the tests and the screenshots.</summary>
    internal static class Scenes
    {
        public const string Invite = "DDO1:045BR0PB01RGBEPCR2M0255TSG71A";

        public static AppStatus Copy(AppStatus from)
        {
            AppStatus to = new AppStatus();
            to.Phase = from.Phase;
            to.Setup = from.Setup;
            to.SetupProgress = from.SetupProgress;
            to.Connection = from.Connection;
            to.ConnectionTestRunning = from.ConnectionTestRunning;
            to.Room = from.Room;
            to.IsHost = from.IsHost;
            to.MySlot = from.MySlot;
            to.RoomCode = from.RoomCode;
            to.Invite = from.Invite;
            to.WhyNotStart = from.WhyNotStart;
            to.Game = from.Game;
            to.Stage = from.Stage;
            to.GameSpeedPercent = from.GameSpeedPercent;
            return to;
        }

        public static AppStatus Ready()
        {
            AppStatus status = new AppStatus();
            status.Phase = AppPhase.Ready;
            status.Setup.DolphinOk = true;
            status.Setup.DiscChosen = true;
            status.Setup.GameReady = true;
            status.Setup.Complete = true;
            return status;
        }

        public static AppStatus NeedsSetup()
        {
            AppStatus status = new AppStatus();
            status.Phase = AppPhase.NeedsSetup;
            status.Setup.Problem = "Choose your disc image.";
            return status;
        }

        public static AppStatus SettingUp(SetupStep step, int percent, string text)
        {
            AppStatus status = NeedsSetup();
            status.Phase = AppPhase.SettingUp;
            status.SetupProgress = new SetupProgress();
            status.SetupProgress.Step = step;
            status.SetupProgress.Percent = percent;
            status.SetupProgress.Text = text;
            return status;
        }

        public static AppStatus SetupFailed(string text)
        {
            AppStatus status = NeedsSetup();
            status.SetupProgress = new SetupProgress();
            status.SetupProgress.Step = SetupStep.Failed;
            status.SetupProgress.Percent = 40;
            status.SetupProgress.Text = text;
            return status;
        }

        public static AppStatus Creating()
        {
            AppStatus status = Ready();
            status.Phase = AppPhase.Creating;
            return status;
        }

        public static AppStatus Joining()
        {
            AppStatus status = Ready();
            status.Phase = AppPhase.Joining;
            return status;
        }

        /// <summary>In a room. The host gets the code, the invite and the start gate; a guest only the snapshot.</summary>
        public static AppStatus InRoom(RoomSnapshot room)
        {
            AppStatus status = Ready();
            status.Phase = AppPhase.InRoom;
            status.Room = room;
            status.MySlot = room.MySlot;
            status.IsHost = room.MySlot == room.HostSlot;
            if (status.IsHost)
            {
                status.RoomCode = string.IsNullOrEmpty(room.Code) ? null : room.Code;
                status.Invite = Invite;
                status.WhyNotStart = room.WhyNotStart;
            }
            RoomMember me = room.Me;
            status.Stage = me == null ? GameStage.NotRunning : me.Stage;
            status.Game = status.Stage == GameStage.NotRunning ? GameProcessState.Starting : GameProcessState.Running;
            status.GameSpeedPercent = me == null ? -1 : me.GameSpeedPercent;
            return status;
        }

        public static ConnectionReport Report(HostAbility ability, NatKind nat, bool upnp, string headline, params string[] details)
        {
            ConnectionReport report = new ConnectionReport();
            report.CanHost = ability;
            report.Nat = nat;
            report.UpnpMapped = upnp;
            report.Headline = headline;
            report.Details = details ?? new string[0];
            report.LocalPort = 47820;
            return report;
        }

        public static LanRoomEntry LanRoom(long id, string host, int players, bool joinable, string whyNot)
        {
            LanRoomEntry entry = new LanRoomEntry();
            entry.Id = id;
            entry.HostName = host;
            entry.Players = players;
            entry.Joinable = joinable;
            entry.WhyNot = whyNot;
            return entry;
        }

        /// <summary>A real, valid room code (for a documentation address), so the check bits are right.</summary>
        public static string ValidCode()
        {
            return RoomCode.Encode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), 0xABC);
        }
    }
}
