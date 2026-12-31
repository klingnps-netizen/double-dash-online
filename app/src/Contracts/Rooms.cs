using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo
{
    // =============================================================================================
    //  Rooms package (WP-H): room service on the host, room client on guests, version gate, lobby
    //  state. Implemented in namespace Ddo.Rooms. Wire details: CONTRACTS.md section 7.
    // =============================================================================================

    /// <summary>
    /// What must match before two players may share a room (DESIGN 7.5, 7.7.7). Sent in HELLO.
    /// Blocks: Protocol, Game, Rev, PatchVersion, DolSha1. Warns only: DolphinSha1.
    /// </summary>
    public sealed class BuildFingerprint
    {
        public int Protocol = Proto.ProtocolVersion;
        /// <summary>Informational.</summary>
        public string AppVersion = Proto.AppVersion;
        public string Game = Proto.GameId;
        public int Rev = Proto.GameRevision;
        /// <summary>Version of the game patch that was applied, e.g. "1.0.0".</summary>
        public string PatchVersion = "";
        /// <summary>SHA-1 (40 lower-case hex) of the patched sys/main.dol.</summary>
        public string DolSha1 = "";
        /// <summary>SHA-1 (40 lower-case hex) of Dolphin.exe.</summary>
        public string DolphinSha1 = "";
        /// <summary>Informational, e.g. "2612".</summary>
        public string DolphinVersion = "";

        /// <summary>
        /// The host's gate: null if the guest may join, else RefuseCode.Version or RefuseCode.Build.
        /// </summary>
        public static string GateCode(BuildFingerprint host, BuildFingerprint guest)
        {
            if (host == null || guest == null) return RefuseCode.Build;
            if (host.Protocol != guest.Protocol) return RefuseCode.Version;
            if (!string.Equals(host.Game, guest.Game, StringComparison.Ordinal)) return RefuseCode.Build;
            if (host.Rev != guest.Rev) return RefuseCode.Build;
            if (!string.Equals(host.PatchVersion, guest.PatchVersion, StringComparison.Ordinal)) return RefuseCode.Build;
            if (!string.Equals(host.DolSha1, guest.DolSha1, StringComparison.OrdinalIgnoreCase)) return RefuseCode.Build;
            return null;
        }

        /// <summary>True when both Dolphin fingerprints are known and differ (a warning, not a block, unless the room says otherwise).</summary>
        public static bool DolphinDiffers(BuildFingerprint host, BuildFingerprint guest)
        {
            if (host == null || guest == null) return false;
            if (string.IsNullOrEmpty(host.DolphinSha1) || string.IsNullOrEmpty(guest.DolphinSha1)) return false;
            return !string.Equals(host.DolphinSha1, guest.DolphinSha1, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The "build" and "dolphin" parts of HELLO: {"game","rev","dol","patch"} and {"sha1","ver"}.</summary>
        public JsonObject BuildToJson()
        {
            return new JsonObject().Set("game", Game).Set("rev", Rev).Set("dol", DolSha1).Set("patch", PatchVersion);
        }

        public JsonObject DolphinToJson()
        {
            return new JsonObject().Set("sha1", DolphinSha1).Set("ver", DolphinVersion);
        }

        /// <summary>Reads the fingerprint back out of a HELLO object. Missing parts become empty.</summary>
        public static BuildFingerprint FromHello(JsonObject hello)
        {
            BuildFingerprint f = new BuildFingerprint();
            if (hello == null) return f;
            f.Protocol = hello.GetInt("proto", 0);
            f.AppVersion = hello.GetString("app", "");
            JsonObject build = hello.GetObject("build");
            if (build != null)
            {
                f.Game = build.GetString("game", "");
                f.Rev = build.GetInt("rev", -1);
                f.DolSha1 = build.GetString("dol", "");
                f.PatchVersion = build.GetString("patch", "");
            }
            else
            {
                f.Game = "";
                f.Rev = -1;
            }
            JsonObject dolphin = hello.GetObject("dolphin");
            if (dolphin != null)
            {
                f.DolphinSha1 = dolphin.GetString("sha1", "");
                f.DolphinVersion = dolphin.GetString("ver", "");
            }
            return f;
        }
    }

    public enum RoomPhase
    {
        /// <summary>wire "lobby": gathering; newcomers may join; start barrier holding.</summary>
        Lobby = 0,
        /// <summary>wire "linking": the host started; barrier released; the games are finding each other. Closed to newcomers.</summary>
        Linking = 1,
        /// <summary>wire "racing": every member's game reported linked. Closed to newcomers.</summary>
        Racing = 2
    }

    public static class RoomPhaseText
    {
        public static string ToWire(RoomPhase phase)
        {
            switch (phase)
            {
                case RoomPhase.Linking: return "linking";
                case RoomPhase.Racing: return "racing";
                default: return "lobby";
            }
        }

        public static RoomPhase FromWire(string text)
        {
            switch (text)
            {
                case "linking": return RoomPhase.Linking;
                case "racing": return RoomPhase.Racing;
                default: return RoomPhase.Lobby;
            }
        }
    }

    /// <summary>Settings the host owns. Travel in every room snapshot ("settings").</summary>
    public sealed class RoomSettings
    {
        /// <summary>"dup_send": send unicast game frames twice (broadcast and multicast are always sent twice).</summary>
        public bool DuplicateSend = true;
        /// <summary>"barrier": "dhcp", "frames" or "off".</summary>
        public BarrierMode Barrier = BarrierMode.HoldDhcp;
        /// <summary>"auto_start": the room starts the match by itself once WhyNotStart() has been null for AutoStartDelayMs. Off by default so a host can wait for late friends.</summary>
        public bool AutoStart;
        /// <summary>"strict_ports": frame filter port allow-list on.</summary>
        public bool StrictPorts;
        /// <summary>"input_delay": frames between a button and its effect, 2 to 4. A change restarts everybody's game; only possible in the lobby.</summary>
        public int InputDelayFrames = Proto.DefaultInputDelay;
        /// <summary>"same_dolphin": a member with a different Dolphin build blocks the start instead of only warning.</summary>
        public bool RequireSameDolphin;

        public RoomSettings Clone()
        {
            return (RoomSettings)MemberwiseClone();
        }

        public JsonObject ToJson()
        {
            return new JsonObject()
                .Set("dup_send", DuplicateSend)
                .Set("barrier", BarrierModeText.ToWire(Barrier))
                .Set("auto_start", AutoStart)
                .Set("strict_ports", StrictPorts)
                .Set("input_delay", InputDelayFrames)
                .Set("same_dolphin", RequireSameDolphin);
        }

        /// <summary>Missing fields keep their defaults. Null gives defaults.</summary>
        public static RoomSettings FromJson(JsonObject o)
        {
            RoomSettings s = new RoomSettings();
            if (o == null) return s;
            s.DuplicateSend = o.GetBool("dup_send", s.DuplicateSend);
            s.Barrier = BarrierModeText.FromWire(o.GetString("barrier", "dhcp"));
            s.AutoStart = o.GetBool("auto_start", s.AutoStart);
            s.StrictPorts = o.GetBool("strict_ports", s.StrictPorts);
            s.InputDelayFrames = o.GetInt("input_delay", s.InputDelayFrames);
            s.RequireSameDolphin = o.GetBool("same_dolphin", s.RequireSameDolphin);
            return s;
        }
    }

    /// <summary>One member's own measurement of its link to another member.</summary>
    public sealed class LinkReport
    {
        public int ToSlot;
        public LinkPath Path;
        /// <summary>-1 = not measured.</summary>
        public int RttMs = -1;
        public int JitterMs;
        public int LossPercent;
    }

    public sealed class RoomMember
    {
        public int Slot;
        /// <summary>Join epoch given by the host: a number never used before in this room.</summary>
        public int Epoch;
        public string Name = "";
        public GameStage Stage;
        /// <summary>How long this member's game has been waiting for its address, in ms (0 if not waiting).</summary>
        public long WaitingMs;
        /// <summary>Game speed in percent of full speed, or -1 if unknown.</summary>
        public int GameSpeedPercent = -1;
        /// <summary>This member's Dolphin build differs from the host's.</summary>
        public bool DolphinDiffers;
        /// <summary>Where the others can try to reach this member. For the overlay only - NEVER show or log.</summary>
        public IPEndPoint[] EndPoints = new IPEndPoint[0];
        /// <summary>This member's links to each other member, as it reported them.</summary>
        public LinkReport[] Links = new LinkReport[0];

        public bool IsHost { get { return Slot == Proto.HostSlot; } }

        /// <summary>This member's report about its link to another slot, or null.</summary>
        public LinkReport LinkTo(int slot)
        {
            for (int i = 0; i < Links.Length; i++)
            {
                if (Links[i].ToSlot == slot) return Links[i];
            }
            return null;
        }
    }

    /// <summary>
    /// The whole lobby. A new object on every change, never modified afterwards - safe to hand to
    /// the UI thread. Wire form: the "room" message, CONTRACTS.md 7.4.
    /// </summary>
    public sealed class RoomSnapshot
    {
        /// <summary>Counts up by one on every snapshot the host sends. Ignore a snapshot older than the one you have.</summary>
        public long Revision;
        /// <summary>The room code as shown (ABCD-EFGH-JKMN), or "" if the host has none. NEVER log.</summary>
        public string Code = "";
        public RoomPhase Phase;
        /// <summary>0 in a new room; +1 on every start.</summary>
        public int Match;
        public int HostSlot = Proto.HostSlot;
        /// <summary>Filled in locally by the receiver; not on the wire.</summary>
        public int MySlot = -1;
        public RoomSettings Settings = new RoomSettings();
        /// <summary>Ordered by slot.</summary>
        public RoomMember[] Members = new RoomMember[0];
        /// <summary>Why the host cannot start yet, in plain English; null when it can (or the match is running).</summary>
        public string WhyNotStart;

        public RoomMember Find(int slot)
        {
            for (int i = 0; i < Members.Length; i++)
            {
                if (Members[i].Slot == slot) return Members[i];
            }
            return null;
        }

        public RoomMember Me { get { return Find(MySlot); } }
        public bool IAmHost { get { return MySlot == HostSlot; } }

        /// <summary>Bit N set = slot N occupied.</summary>
        public int MemberMask
        {
            get
            {
                int mask = 0;
                for (int i = 0; i < Members.Length; i++) mask |= 1 << Members[i].Slot;
                return mask;
            }
        }

        /// <summary>True when a reports a verified path to b AND b reports one to a (DESIGN 7.7.4).</summary>
        public bool PairVerified(int a, int b)
        {
            return PathOneWay(a, b) != LinkPath.None && PathOneWay(b, a) != LinkPath.None;
        }

        /// <summary>The pair's path for display: None unless both ends are verified; ViaHost if either end says so.</summary>
        public LinkPath PairPath(int a, int b)
        {
            LinkPath ab = PathOneWay(a, b);
            LinkPath ba = PathOneWay(b, a);
            if (ab == LinkPath.None || ba == LinkPath.None) return LinkPath.None;
            if (ab == LinkPath.ViaHost || ba == LinkPath.ViaHost) return LinkPath.ViaHost;
            if (ab == LinkPath.Direct || ba == LinkPath.Direct) return LinkPath.Direct;
            return LinkPath.Lan;
        }

        /// <summary>The larger of the two ends' round-trip figures, or -1 if neither has one.</summary>
        public int PairRttMs(int a, int b)
        {
            return Math.Max(RttOneWay(a, b), RttOneWay(b, a));
        }

        public bool AllPairsVerified()
        {
            for (int i = 0; i < Members.Length; i++)
            {
                for (int j = i + 1; j < Members.Length; j++)
                {
                    if (!PairVerified(Members[i].Slot, Members[j].Slot)) return false;
                }
            }
            return true;
        }

        /// <summary>The worst round trip among all pairs, or -1 if nothing is measured.</summary>
        public int WorstRttMs()
        {
            int worst = -1;
            for (int i = 0; i < Members.Length; i++)
            {
                for (int j = i + 1; j < Members.Length; j++)
                {
                    worst = Math.Max(worst, PairRttMs(Members[i].Slot, Members[j].Slot));
                }
            }
            return worst;
        }

        private LinkPath PathOneWay(int from, int to)
        {
            RoomMember m = Find(from);
            LinkReport r = m == null ? null : m.LinkTo(to);
            return r == null ? LinkPath.None : r.Path;
        }

        private int RttOneWay(int from, int to)
        {
            RoomMember m = Find(from);
            LinkReport r = m == null ? null : m.LinkTo(to);
            return r == null ? -1 : r.RttMs;
        }

        /// <summary>The "room" control message, complete with "t".</summary>
        public JsonObject ToJson()
        {
            JsonArray members = new JsonArray();
            for (int i = 0; i < Members.Length; i++)
            {
                RoomMember m = Members[i];
                JsonArray ep = new JsonArray();
                for (int k = 0; k < m.EndPoints.Length; k++) ep.Add(EndPointText.ToWire(m.EndPoints[k]));
                JsonArray links = new JsonArray();
                for (int k = 0; k < m.Links.Length; k++)
                {
                    LinkReport r = m.Links[k];
                    links.Add(new JsonObject()
                        .Set("to", r.ToSlot)
                        .Set("path", LinkPathText.ToWire(r.Path))
                        .Set("rtt", r.RttMs)
                        .Set("jitter", r.JitterMs)
                        .Set("loss", r.LossPercent));
                }
                members.Add(new JsonObject()
                    .Set("slot", m.Slot)
                    .Set("epoch", m.Epoch)
                    .Set("name", m.Name)
                    .Set("stage", GameStageText.ToWire(m.Stage))
                    .Set("wait_ms", m.WaitingMs)
                    .Set("speed", m.GameSpeedPercent)
                    .Set("dolphin_differs", m.DolphinDiffers)
                    .Set("ep", ep)
                    .Set("links", links));
            }
            return new JsonObject()
                .Set("t", Msg.Room)
                .Set("rev", Revision)
                .Set("code", Code ?? "")
                .Set("phase", RoomPhaseText.ToWire(Phase))
                .Set("match", Match)
                .Set("host", HostSlot)
                .Set("settings", Settings.ToJson())
                .Set("members", members)
                .Set("why_not_start", WhyNotStart);
        }

        /// <summary>
        /// Reads a "room" message. Returns null if it is not usable (no members, bad slots).
        /// Unknown fields are ignored; missing fields get defaults.
        /// </summary>
        public static RoomSnapshot FromJson(JsonObject o, int mySlot)
        {
            if (o == null) return null;
            JsonArray members = o.GetArray("members");
            if (members == null || members.Count == 0 || members.Count > Proto.MaxPlayers) return null;
            RoomSnapshot s = new RoomSnapshot();
            s.Revision = o.GetLong("rev", 0);
            s.Code = o.GetString("code", "");
            s.Phase = RoomPhaseText.FromWire(o.GetString("phase", "lobby"));
            s.Match = o.GetInt("match", 0);
            s.HostSlot = o.GetInt("host", Proto.HostSlot);
            s.MySlot = mySlot;
            s.Settings = RoomSettings.FromJson(o.GetObject("settings"));
            s.WhyNotStart = o.GetString("why_not_start", null);

            List<RoomMember> list = new List<RoomMember>();
            int seen = 0;
            for (int i = 0; i < members.Count; i++)
            {
                JsonObject mo = members.GetObject(i);
                if (mo == null) return null;
                RoomMember m = new RoomMember();
                m.Slot = mo.GetInt("slot", -1);
                if (!SlotAddress.IsValidSlot(m.Slot) || (seen & (1 << m.Slot)) != 0) return null;
                seen |= 1 << m.Slot;
                m.Epoch = mo.GetInt("epoch", 0);
                m.Name = Texts.CleanName(mo.GetString("name", ""));
                m.Stage = GameStageText.FromWire(mo.GetString("stage", "idle"));
                m.WaitingMs = mo.GetLong("wait_ms", 0);
                m.GameSpeedPercent = mo.GetInt("speed", -1);
                m.DolphinDiffers = mo.GetBool("dolphin_differs", false);

                List<IPEndPoint> eps = new List<IPEndPoint>();
                JsonArray ep = mo.GetArray("ep");
                if (ep != null)
                {
                    for (int k = 0; k < ep.Count && eps.Count < 6; k++)
                    {
                        IPEndPoint parsed = EndPointText.FromWire(ep.GetString(k, null));
                        if (parsed != null) eps.Add(parsed);
                    }
                }
                m.EndPoints = eps.ToArray();

                List<LinkReport> reports = new List<LinkReport>();
                JsonArray links = mo.GetArray("links");
                if (links != null)
                {
                    for (int k = 0; k < links.Count && reports.Count < Proto.MaxPlayers; k++)
                    {
                        JsonObject lo = links.GetObject(k);
                        if (lo == null) continue;
                        LinkReport r = new LinkReport();
                        r.ToSlot = lo.GetInt("to", -1);
                        if (!SlotAddress.IsValidSlot(r.ToSlot)) continue;
                        r.Path = LinkPathText.FromWire(lo.GetString("path", "none"));
                        r.RttMs = lo.GetInt("rtt", -1);
                        r.JitterMs = lo.GetInt("jitter", 0);
                        r.LossPercent = lo.GetInt("loss", 0);
                        reports.Add(r);
                    }
                }
                m.Links = reports.ToArray();
                list.Add(m);
            }
            list.Sort(delegate(RoomMember a, RoomMember b) { return a.Slot.CompareTo(b.Slot); });
            s.Members = list.ToArray();
            return s;
        }
    }

    /// <summary>Something that happened in the room, for the lobby's message line and the log ("who left and why").</summary>
    public sealed class RoomNotice
    {
        /// <summary>"joined", "left" (said goodbye), "lost" (connection lost), "start", "lobby" (back to lobby), "warning".</summary>
        public string Kind = "";
        /// <summary>The member it is about, or -1.</summary>
        public int Slot = -1;
        public string Name = "";
        /// <summary>Plain English, complete sentence, may contain the name (so: screen only, not online.log).</summary>
        public string Text = "";
        public int Match;
    }

    public enum RoomCloseReason
    {
        /// <summary>You left.</summary>
        YouLeft = 0,
        /// <summary>wire "host_left": the host closed the room.</summary>
        HostClosed = 1,
        /// <summary>The host stopped answering.</summary>
        HostLost = 2,
        /// <summary>The host's app removed you (your connection to the host was lost on its side).</summary>
        Dropped = 3
    }

    public sealed class RoomClosedInfo
    {
        public RoomCloseReason Reason;
        /// <summary>Plain English for the screen.</summary>
        public string Text = "";
    }

    public sealed class CreateRoomRequest
    {
        public string PlayerName = Proto.DefaultPlayerName;
        public BuildFingerprint Build;
        /// <summary>From the connection test. Null if unknown (then there is no code, only a home-network invite).</summary>
        public IPEndPoint PublicEndPoint;
        public IPEndPoint[] LanEndPoints = new IPEndPoint[0];
        public RoomSettings Settings = new RoomSettings();
    }

    public sealed class RoomCreated
    {
        /// <summary>"ABCD-EFGH-JKMN", or null when the host's internet endpoint is unknown or does not fit a code.</summary>
        public string Code;
        /// <summary>"DDO1:..." - always present.</summary>
        public string Invite;
        public int RoomBits;
    }

    public sealed class JoinRequest
    {
        /// <summary>Decoded with JoinText.TryParse.</summary>
        public JoinTarget Target;
        public string PlayerName = Proto.DefaultPlayerName;
        public BuildFingerprint Build;
        /// <summary>My own home-network endpoints, sent in HELLO so members on my network can reach me directly.</summary>
        public IPEndPoint[] LanEndPoints = new IPEndPoint[0];
    }

    public sealed class JoinFinished
    {
        public bool Joined;
        /// <summary>Not joined: a RefuseCode value, or "noanswer", or "cancelled".</summary>
        public string Code;
        /// <summary>Not joined: plain English for the screen.</summary>
        public string Text;
        public int Slot = -1;
    }

    /// <summary>
    /// What host and guest have in common. One room at a time per object.
    /// Events may be raised on any thread (network thread or the Tick thread); handlers must be quick.
    /// </summary>
    public interface IRoomSession : ITickable, IDisposable
    {
        /// <summary>True from a successful Create/Join until Closed.</summary>
        bool InRoom { get; }
        bool IsHost { get; }
        /// <summary>-1 when not in a room.</summary>
        int MySlot { get; }
        /// <summary>The latest snapshot, or null when not in a room.</summary>
        RoomSnapshot Snapshot { get; }

        /// <summary>Raised for every new snapshot, before the session acts on it (so the frame switch can be updated first).</summary>
        event Action<RoomSnapshot> SnapshotChanged;
        event Action<RoomNotice> Notice;
        /// <summary>The host said go for this match number: release the start barrier now.</summary>
        event Action<int> Go;
        /// <summary>The room is over for this player. InRoom is already false.</summary>
        event Action<RoomClosedInfo> Closed;

        /// <summary>The integrator forwards IFrameSwitch.Stage / WaitingMs here (and Booted / NotRunning from the engine).</summary>
        void ReportLocalStage(GameStage stage, long waitingMs);
        /// <summary>-1 = unknown.</summary>
        void ReportLocalGameSpeed(int percent);

        /// <summary>Guest: say goodbye and leave. Host: close the room for everyone. Raises Closed(YouLeft).</summary>
        void Leave();
    }

    /// <summary>
    /// The room service, run inside the host's app. Uses IOverlay.StartHosting / HelloReceived /
    /// AcceptHello / RefuseHello / SendControl / SetPeers / SetMatch / GetLinkStats.
    /// </summary>
    public interface IRoomHost : IRoomSession
    {
        /// <summary>Creates the room and takes slot 0. The overlay must be open. Throws InvalidOperationException if already in a room.</summary>
        RoomCreated Create(CreateRoomRequest request);
        /// <summary>
        /// Null when Start() is allowed, else the one sentence shown beside the Start button. Rules and
        /// wording: CONTRACTS.md 7.6. The same text travels in every snapshot as WhyNotStart.
        /// </summary>
        string WhyNotStart();
        /// <summary>Starts a match: match + 1, phase "linking", wait for everyone's "armed", then "go". Does nothing if WhyNotStart() is not null.</summary>
        void Start();
        /// <summary>Back to the lobby with the room kept: phase "lobby", barrier holds again, newcomers may join.</summary>
        void ReturnToLobby();
        void SetSettings(RoomSettings settings);
    }

    /// <summary>The room client, run inside a guest's app. Uses IOverlay.BeginJoin / JoinCompleted / SendControl / SetPeers / SetMatch.</summary>
    public interface IRoomClient : IRoomSession
    {
        /// <summary>Starts joining. The result arrives through JoinCompleted. Throws InvalidOperationException if already in a room or joining.</summary>
        void Join(JoinRequest request);
        void CancelJoin();
        bool IsJoining { get; }
        event Action<JoinFinished> JoinCompleted;
    }
}
