using System;
using System.Collections.Generic;

namespace Ddo.Ui
{
    public enum PageId
    {
        Setup = 0,
        MainMenu = 1,
        Online = 2,
        Join = 3,
        Busy = 4,
        Lobby = 5,
        InGame = 6,
        ConnectionTest = 7,
        Settings = 8
    }

    /// <summary>Which page the window shows. The app's phase decides; inside "Ready" the player moves freely.</summary>
    public static class Router
    {
        /// <summary>local = the page the player last chose while the app was Ready.</summary>
        public static PageId Resolve(AppStatus status, PageId local)
        {
            if (status == null) return PageId.MainMenu;
            switch (status.Phase)
            {
                case AppPhase.NeedsSetup:
                case AppPhase.SettingUp:
                    return PageId.Setup;
                case AppPhase.Creating:
                case AppPhase.Joining:
                    return PageId.Busy;
                case AppPhase.InRoom:
                    if (status.Room != null && status.Room.Phase != RoomPhase.Lobby) return PageId.InGame;
                    return PageId.Lobby;
                default:
                    return IsLocal(local) ? local : PageId.MainMenu;
            }
        }

        /// <summary>Pages the player can walk between while the app is Ready.</summary>
        public static bool IsLocal(PageId page)
        {
            return page == PageId.MainMenu || page == PageId.Online || page == PageId.Join
                || page == PageId.ConnectionTest || page == PageId.Settings;
        }

        /// <summary>Where B / Esc leads from a local page; the same page means "nowhere".</summary>
        public static PageId BackOf(PageId page)
        {
            switch (page)
            {
                case PageId.Online: return PageId.MainMenu;
                case PageId.Join: return PageId.Online;
                case PageId.ConnectionTest: return PageId.MainMenu;
                case PageId.Settings: return PageId.MainMenu;
                default: return page;
            }
        }
    }

    /// <summary>One line of "what happened" (joins, leaves, drops, warnings).</summary>
    public sealed class HistoryEntry
    {
        public UiMessageKind Kind;
        public string Text = "";
        public long AtMs;
    }

    public sealed class ToastItem
    {
        public UiMessageKind Kind;
        public string Text = "";
        public long ExpiresAtMs;
    }

    /// <summary>The little messages in the corner: at most four at once, each for a few seconds; errors stay longest.</summary>
    public sealed class ToastQueue
    {
        public const int MaxVisible = 4;
        public const int InfoMs = 4000;
        public const int WarningMs = 7000;
        public const int ErrorMs = 10000;

        private readonly List<ToastItem> items = new List<ToastItem>();

        public IList<ToastItem> Items { get { return items; } }

        public static int DurationOf(UiMessageKind kind)
        {
            switch (kind)
            {
                case UiMessageKind.Error: return ErrorMs;
                case UiMessageKind.Warning: return WarningMs;
                default: return InfoMs;
            }
        }

        public void Add(UiMessageKind kind, string text, long nowMs)
        {
            if (string.IsNullOrEmpty(text)) return;
            // The same sentence again just stays longer; it does not stack.
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Kind == kind && items[i].Text == text)
                {
                    ToastItem again = items[i];
                    again.ExpiresAtMs = nowMs + DurationOf(kind);
                    items.RemoveAt(i);
                    items.Add(again);
                    return;
                }
            }
            ToastItem item = new ToastItem();
            item.Kind = kind;
            item.Text = text;
            item.ExpiresAtMs = nowMs + DurationOf(kind);
            items.Add(item);
            while (items.Count > MaxVisible) items.RemoveAt(0);
        }

        /// <summary>Drops the ones whose time is up. True if anything changed.</summary>
        public bool Tick(long nowMs)
        {
            bool changed = false;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                if (nowMs >= items[i].ExpiresAtMs)
                {
                    items.RemoveAt(i);
                    changed = true;
                }
            }
            return changed;
        }

        public void Clear()
        {
            items.Clear();
        }
    }

    /// <summary>Shortens a long file path for display: "C:\...\Dolphin-x64\Dolphin.exe".</summary>
    public static class PathText
    {
        public static string Shorten(string path, int maxChars)
        {
            if (string.IsNullOrEmpty(path)) return "";
            if (maxChars < 12) maxChars = 12;
            if (path.Length <= maxChars) return path;
            string head = path.Length >= 3 && path[1] == ':' ? path.Substring(0, 3) : "";
            int keep = maxChars - head.Length - UiTexts.Ellipsis.Length;
            int cut = path.Length - keep;
            // Prefer to cut at a folder boundary, so the part that stays starts with a whole name.
            int slash = path.IndexOfAny(Separators, cut);
            if (slash >= 0 && slash < path.Length - 1) cut = slash;
            return head + UiTexts.Ellipsis + path.Substring(cut);
        }

        private static readonly char[] Separators = new char[] { '\\', '/' };
    }

    /// <summary>What one of the eight player cards shows.</summary>
    public sealed class PlayerCard
    {
        public int Slot;
        public bool Present;
        public string Name = "";
        public bool IsHost;
        public bool IsMe;
        public string StageText = "";
        public Tone StageTone = Tone.Dim;
        public string SpeedText = "";
        public Tone SpeedTone = Tone.Dim;
        public string LinkText = "";
        public Tone LinkTone = Tone.Dim;
        public bool DolphinDiffers;
    }

    /// <summary>The lobby, boiled down to what the page draws.</summary>
    public sealed class LobbySummary
    {
        public PlayerCard[] Cards = new PlayerCard[Proto.MaxPlayers];
        public int Players;
        public string HostName = "";
        /// <summary>One short line about the room's links ("Slowest link: 64 ms (through the host)").</summary>
        public string LinkHeadline = "";
        public Tone LinkTone = Tone.Dim;
        /// <summary>The plain-words verdict against what the stock game tolerates.</summary>
        public string LimitText = "";
        /// <summary>True when the worst pair is beyond the amber limit: show the warning.</summary>
        public bool LimitExceeded;
        public int WorstRttMs = -1;
        public int WorstSlotA = -1;
        public int WorstSlotB = -1;
        public int UnverifiedPairs;
    }

    /// <summary>
    /// Turns a room snapshot into cards and sentences. The per-pair ping matrix is summarised per
    /// player (their worst link, green / amber / red against Proto.RttGreenMs / RttAmberMs) and the
    /// worst pair of the whole room is called out by name.
    /// </summary>
    public static class LobbyView
    {
        public static Tone ToneOfRtt(int rttMs, int inputDelay)
        {
            if (rttMs < 0) return Tone.Dim;
            if (rttMs <= Proto.RttGreenMs(inputDelay)) return Tone.Good;
            if (rttMs <= Proto.RttAmberMs(inputDelay)) return Tone.Fair;
            return Tone.Poor;
        }

        public static Tone ToneOfSpeed(int percent)
        {
            if (percent < 0) return Tone.Dim;
            if (percent >= Proto.GoodGameSpeedPercent) return Tone.Good;
            if (percent >= 80) return Tone.Fair;
            return Tone.Poor;
        }

        public static string StageWords(GameStage stage)
        {
            switch (stage)
            {
                case GameStage.Booted: return UiTexts.StageBooted;
                case GameStage.AskedForAddress: return UiTexts.StageWaiting;
                case GameStage.Searching: return UiTexts.StageSearching;
                case GameStage.Linked: return UiTexts.StageLinked;
                case GameStage.Racing: return UiTexts.StageRacing;
                default: return UiTexts.StageNotRunning;
            }
        }

        public static Tone StageTone(GameStage stage, RoomPhase phase)
        {
            switch (stage)
            {
                case GameStage.NotRunning: return phase == RoomPhase.Lobby ? Tone.Dim : Tone.Poor;
                case GameStage.Booted: return phase == RoomPhase.Lobby ? Tone.Fair : Tone.Poor;
                case GameStage.AskedForAddress: return Tone.Good;
                case GameStage.Searching: return Tone.Fair;
                default: return Tone.Good;
            }
        }

        /// <summary>
        /// What the player should do next. Once a game has its address this goes by the room's phase:
        /// "linking" lasts until somebody pressed START in the game, "racing" from then on. My own game
        /// being linked means only that it has heard ONE other game, so it is no reason to go ahead.
        /// </summary>
        public static string Guide(AppStatus status)
        {
            if (status == null) return "";
            if (status.Game == GameProcessState.ExitedUnexpectedly)
            {
                return string.IsNullOrEmpty(status.GameProblem) ? UiTexts.GuideExited : UiTexts.GuideExitedBecause(status.GameProblem);
            }
            if (status.Game == GameProcessState.Starting) return UiTexts.GuideStarting;
            if (status.Stage == GameStage.NotRunning)
            {
                return status.Game == GameProcessState.Running ? UiTexts.GuideStarting : UiTexts.GuideNotRunning;
            }

            RoomPhase phase = status.Room == null ? RoomPhase.Lobby : status.Room.Phase;
            if (phase == RoomPhase.Racing)
            {
                if (status.Stage < GameStage.AskedForAddress) return status.IsHost ? UiTexts.GuideLeftOutHost : UiTexts.GuideLeftOutGuest;
                if (status.Stage < GameStage.Linked) return status.IsHost ? UiTexts.GuideNotInHost : UiTexts.GuideNotInGuest;
                int linked = GamesAt(status, GameStage.Linked);
                if (linked < 2) return status.IsHost ? UiTexts.GuideAloneHost : UiTexts.GuideAloneGuest;
                if (!status.IsHost) return UiTexts.GuideRacingGuest;
                int there = GamesAt(status, GameStage.AskedForAddress);
                if (there == linked) return UiTexts.GuideRacingHost;
                return UiTexts.GuideRacingHostWithout(NameOfOnly(status, GameStage.AskedForAddress, GameStage.Linked), there - linked, there);
            }
            if (status.Stage == GameStage.Booted) return UiTexts.GuideBooted;
            if (phase == RoomPhase.Linking)
            {
                if (status.Room.Members.Length < 2) return status.IsHost ? UiTexts.GuideAloneHost : UiTexts.GuideAloneGuest;
                return status.IsHost ? GuideLinkingHost(status) : UiTexts.GuideLinkingGuest;
            }
            if (status.Stage == GameStage.AskedForAddress) return status.IsHost ? UiTexts.GuideWaitingHost : UiTexts.GuideWaiting;
            return status.IsHost ? UiTexts.GuideAheadHost : UiTexts.GuideAheadGuest;
        }

        /// <summary>
        /// START in the game takes in the games that are connected at that moment and leaves out the rest:
        /// the host needs to know which number to wait for.
        /// </summary>
        private static string GuideLinkingHost(AppStatus status)
        {
            int all = status.Room.Members.Length;
            int there = GamesAt(status, GameStage.AskedForAddress);
            // One game cannot race, so there is nothing to choose while nobody else's is there.
            if (there < all && there >= 2)
            {
                return UiTexts.GuideLinkingHostWithout(NameOfOnly(status, GameStage.NotRunning, GameStage.AskedForAddress), all - there, all, there);
            }
            return GamesAt(status, GameStage.Linked) == all ? UiTexts.GuideLinkedHost(all) : UiTexts.GuideLinkingHost(all);
        }

        /// <summary>How many games are at this stage or further.</summary>
        private static int GamesAt(AppStatus status, GameStage least)
        {
            int count = 0;
            RoomMember[] members = status.Room.Members;
            for (int i = 0; i < members.Length; i++)
            {
                if (StageOf(status, members[i]) >= least) count++;
            }
            return count;
        }

        /// <summary>The player whose game is at one of these stages (below = not this one any more); null when there is more than one.</summary>
        private static string NameOfOnly(AppStatus status, GameStage from, GameStage below)
        {
            string name = null;
            RoomMember[] members = status.Room.Members;
            for (int i = 0; i < members.Length; i++)
            {
                GameStage stage = StageOf(status, members[i]);
                if (stage < from || stage >= below) continue;
                if (name != null) return null;
                name = members[i].Name;
            }
            return name;
        }

        /// <summary>My own stage is newer in the status than in the room's picture.</summary>
        private static GameStage StageOf(AppStatus status, RoomMember member)
        {
            return member.Slot == status.MySlot ? status.Stage : member.Stage;
        }

        public static LobbySummary Build(RoomSnapshot room, int mySlot, GameProcessState myGame)
        {
            LobbySummary summary = new LobbySummary();
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                PlayerCard empty = new PlayerCard();
                empty.Slot = slot;
                summary.Cards[slot] = empty;
            }
            if (room == null) return summary;

            RoomMember[] members = room.Members ?? new RoomMember[0];
            summary.Players = members.Length;
            RoomMember host = room.Find(room.HostSlot);
            summary.HostName = host == null ? "" : host.Name;

            for (int i = 0; i < members.Length; i++)
            {
                RoomMember m = members[i];
                if (m.Slot < 0 || m.Slot >= Proto.MaxPlayers) continue;
                PlayerCard card = summary.Cards[m.Slot];
                card.Present = true;
                card.Name = m.Name ?? "";
                card.IsHost = m.Slot == room.HostSlot;
                card.IsMe = m.Slot == mySlot;
                card.DolphinDiffers = m.DolphinDiffers;
                card.StageText = LobbyView.StageWords(m.Stage);
                card.StageTone = LobbyView.StageTone(m.Stage, room.Phase);
                if (card.IsMe && m.Stage == GameStage.NotRunning && myGame == GameProcessState.Starting)
                {
                    card.StageText = UiTexts.StageStarting;
                    card.StageTone = Tone.Fair;
                }
                if (m.GameSpeedPercent >= 0)
                {
                    card.SpeedText = UiTexts.Speed(m.GameSpeedPercent);
                    card.SpeedTone = ToneOfSpeed(m.GameSpeedPercent);
                }
                FillLink(card, room, m, members);
            }

            FillRoomLinks(summary, room, members);
            return summary;
        }

        private static void FillLink(PlayerCard card, RoomSnapshot room, RoomMember me, RoomMember[] members)
        {
            if (members.Length < 2)
            {
                card.LinkText = UiTexts.LinkAlone;
                card.LinkTone = Tone.Dim;
                return;
            }
            int unverified = 0;
            int worst = -1;
            bool viaHost = false;
            for (int i = 0; i < members.Length; i++)
            {
                RoomMember other = members[i];
                if (other.Slot == me.Slot) continue;
                if (!room.PairVerified(me.Slot, other.Slot))
                {
                    unverified++;
                    continue;
                }
                if (room.PairPath(me.Slot, other.Slot) == LinkPath.ViaHost) viaHost = true;
                worst = Math.Max(worst, room.PairRttMs(me.Slot, other.Slot));
            }
            if (unverified > 0)
            {
                card.LinkText = UiTexts.LinkConnectingTo(unverified);
                card.LinkTone = Tone.Fair;
                return;
            }
            if (worst < 0)
            {
                card.LinkText = UiTexts.LinkMeasuring;
                card.LinkTone = Tone.Dim;
                return;
            }
            card.LinkTone = ToneOfRtt(worst, room.Settings.InputDelayFrames);
            string word = card.LinkTone == Tone.Good ? UiTexts.LinkGood : (card.LinkTone == Tone.Fair ? UiTexts.LinkFair : UiTexts.LinkPoor);
            card.LinkText = UiTexts.LinkLine(word, worst, viaHost);
        }

        private static void FillRoomLinks(LobbySummary summary, RoomSnapshot room, RoomMember[] members)
        {
            if (members.Length < 2)
            {
                summary.LinkHeadline = UiTexts.LinksAlone;
                summary.LinkTone = Tone.Dim;
                return;
            }

            int firstA = -1;
            int firstB = -1;
            for (int i = 0; i < members.Length; i++)
            {
                for (int j = i + 1; j < members.Length; j++)
                {
                    int a = members[i].Slot;
                    int b = members[j].Slot;
                    if (!room.PairVerified(a, b))
                    {
                        summary.UnverifiedPairs++;
                        if (firstA < 0)
                        {
                            firstA = i;
                            firstB = j;
                        }
                        continue;
                    }
                    int rtt = room.PairRttMs(a, b);
                    if (rtt > summary.WorstRttMs)
                    {
                        summary.WorstRttMs = rtt;
                        summary.WorstSlotA = a;
                        summary.WorstSlotB = b;
                    }
                }
            }

            if (summary.WorstRttMs >= 0)
            {
                RoomMember ma = room.Find(summary.WorstSlotA);
                RoomMember mb = room.Find(summary.WorstSlotB);
                string nameA = ma == null ? "" : ma.Name;
                string nameB = mb == null ? "" : mb.Name;
                Tone tone = ToneOfRtt(summary.WorstRttMs, room.Settings.InputDelayFrames);
                summary.LinkTone = tone;
                summary.LinkHeadline = UiTexts.SlowestLink(summary.WorstRttMs, room.PairPath(summary.WorstSlotA, summary.WorstSlotB));
                if (tone == Tone.Good) summary.LimitText = UiTexts.LimitGood(room.Settings.InputDelayFrames);
                else if (tone == Tone.Fair) summary.LimitText = UiTexts.LimitFair(nameA, nameB, summary.WorstRttMs, room.Settings.InputDelayFrames);
                else
                {
                    summary.LimitText = UiTexts.LimitPoor(nameA, nameB, summary.WorstRttMs, room.Settings.InputDelayFrames);
                    summary.LimitExceeded = true;
                }
            }

            if (summary.UnverifiedPairs > 0)
            {
                // Not everyone is connected yet: that is the headline; the speed verdict (if any) stays below it.
                summary.LinkTone = Tone.Fair;
                summary.LinkHeadline = summary.UnverifiedPairs == 1
                    ? Texts.StillConnecting(members[firstA].Name, members[firstB].Name)
                    : UiTexts.LinksConnectingMany(summary.UnverifiedPairs);
                if (summary.WorstRttMs < 0) summary.LimitText = "";
            }
            else if (summary.WorstRttMs < 0)
            {
                summary.LinkTone = Tone.Dim;
                summary.LinkHeadline = UiTexts.LinksMeasuring;
            }
        }
    }

    /// <summary>The connection test result in the page's words.</summary>
    public sealed class ConnectionView
    {
        public string Headline = "";
        public Tone Tone = Tone.Dim;
        public List<string> Lines = new List<string>();

        public static ConnectionView Build(ConnectionReport report, bool running)
        {
            ConnectionView view = new ConnectionView();
            if (running)
            {
                view.Headline = UiTexts.TestRunning;
                view.Tone = Tone.Neutral;
                view.Lines.Add(UiTexts.TestRunningDetail);
                return view;
            }
            if (report == null)
            {
                view.Headline = UiTexts.TestIdle;
                view.Tone = Tone.Dim;
                view.Lines.Add(UiTexts.TestIdleDetail);
                return view;
            }

            switch (report.CanHost)
            {
                case HostAbility.Yes:
                    view.Tone = Tone.Good;
                    view.Headline = UiTexts.TestYes;
                    break;
                case HostAbility.Probably:
                    view.Tone = Tone.Good;
                    view.Headline = UiTexts.TestProbably;
                    break;
                case HostAbility.Unlikely:
                    view.Tone = Tone.Fair;
                    view.Headline = UiTexts.TestUnlikely;
                    break;
                default:
                    view.Tone = Tone.Poor;
                    view.Headline = UiTexts.TestHomeOnly;
                    break;
            }
            // The tester's own headline wins when it has one, so the page and the logs say the same thing.
            if (!string.IsNullOrEmpty(report.Headline)) view.Headline = report.Headline;

            bool hasDetails = report.Details != null && report.Details.Length > 0;
            if (hasDetails)
            {
                for (int i = 0; i < report.Details.Length && view.Lines.Count < 4; i++)
                {
                    if (!string.IsNullOrEmpty(report.Details[i])) view.Lines.Add(report.Details[i]);
                }
            }
            else
            {
                switch (report.Nat)
                {
                    case NatKind.Open: view.Lines.Add(UiTexts.TestNatOpen); break;
                    case NatKind.Easy: view.Lines.Add(UiTexts.TestNatEasy); break;
                    case NatKind.Difficult: view.Lines.Add(UiTexts.TestNatDifficult); break;
                    case NatKind.NoAnswer: view.Lines.Add(UiTexts.TestNatNoAnswer); break;
                }
                if (report.Nat != NatKind.Open && report.Nat != NatKind.NoAnswer)
                {
                    view.Lines.Add(report.UpnpMapped ? UiTexts.TestUpnpYes : UiTexts.TestUpnpNo);
                }
            }
            view.Lines.Add(UiTexts.TestJoinTip);
            view.Lines.Add(UiTexts.TestDistanceTip);
            return view;
        }
    }
}
