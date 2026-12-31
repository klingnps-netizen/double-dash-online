using System;
using System.Collections.Generic;
using System.Net;
using System.Security.Cryptography;

namespace Ddo.Tests.Reference
{
    /// <summary>
    /// Shared by the reference room host and client: state changes happen under one lock and queue
    /// their outside effects (overlay calls, events); Flush() runs the queue in order, one thread at
    /// a time, so snapshots can never be seen out of order.
    /// </summary>
    public abstract class RefRoomBase
    {
        protected readonly object Gate = new object();
        private readonly object dispatch = new object();
        private List<Action> queued = new List<Action>();

        protected void Later(Action action)
        {
            queued.Add(action);
        }

        protected void Flush()
        {
            lock (dispatch)
            {
                while (true)
                {
                    List<Action> run;
                    lock (Gate)
                    {
                        if (queued.Count == 0) return;
                        run = queued;
                        queued = new List<Action>();
                    }
                    for (int i = 0; i < run.Count; i++) run[i]();
                }
            }
        }

        protected static LinkReport[] LinksFrom(LinkStats[] stats)
        {
            if (stats == null) return new LinkReport[0];
            LinkReport[] r = new LinkReport[stats.Length];
            for (int i = 0; i < stats.Length; i++)
            {
                LinkReport l = new LinkReport();
                l.ToSlot = stats[i].Slot;
                l.Path = stats[i].Path;
                l.RttMs = stats[i].RttMs;
                l.JitterMs = stats[i].JitterMs;
                l.LossPercent = stats[i].LossPercent;
                r[i] = l;
            }
            return r;
        }

        protected static JsonArray LinksToJson(LinkReport[] links)
        {
            JsonArray a = new JsonArray();
            for (int i = 0; i < links.Length; i++)
            {
                a.Add(new JsonObject()
                    .Set("to", links[i].ToSlot)
                    .Set("path", LinkPathText.ToWire(links[i].Path))
                    .Set("rtt", links[i].RttMs)
                    .Set("jitter", links[i].JitterMs)
                    .Set("loss", links[i].LossPercent));
            }
            return a;
        }

        protected static LinkReport[] LinksFromJson(JsonArray a)
        {
            List<LinkReport> list = new List<LinkReport>();
            if (a != null)
            {
                for (int i = 0; i < a.Count && list.Count < Proto.MaxPlayers; i++)
                {
                    JsonObject o = a.GetObject(i);
                    if (o == null) continue;
                    LinkReport l = new LinkReport();
                    l.ToSlot = o.GetInt("to", -1);
                    if (!SlotAddress.IsValidSlot(l.ToSlot)) continue;
                    l.Path = LinkPathText.FromWire(o.GetString("path", "none"));
                    l.RttMs = o.GetInt("rtt", -1);
                    l.JitterMs = o.GetInt("jitter", 0);
                    l.LossPercent = o.GetInt("loss", 0);
                    list.Add(l);
                }
            }
            return list.ToArray();
        }
    }

    /// <summary>
    /// Reference fake of the room service (host side), written from CONTRACTS.md section 7 by the
    /// test-rig builder. Not the product. It knows the rules for a match that every scenario relies on (when it
    /// counts as a race, that it goes on without somebody who drops, that it ends when no game is in it), but
    /// not the start without a player who is not ready, and it lets nobody back in while the games link.
    /// </summary>
    public sealed class RefRoomHost : RefRoomBase, IRoomHost
    {
        private sealed class Member
        {
            public int Slot;
            public int Epoch;
            public string Name = "";
            public GameStage Stage;
            public long WaitingMs;
            public int Speed = -1;
            public bool DolphinDiffers;
            public IPEndPoint[] Lan = new IPEndPoint[0];
            public LinkReport[] Links = new LinkReport[0];
            public long StageValidFromRev;
            public int ArmedMatch = -1;
        }

        private readonly IOverlay overlay;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly SortedDictionary<int, Member> members = new SortedDictionary<int, Member>();
        private bool inRoom;
        private long rev;
        private string code;
        private int roomBits;
        private RoomPhase phase;
        private int match;
        private RoomSettings settings = new RoomSettings();
        private BuildFingerprint build;
        private IPEndPoint publicEndPoint;
        private IPEndPoint[] lanEndPoints = new IPEndPoint[0];
        private int epochCounter;
        private RoomSnapshot snapshot;
        private string lastSignature;
        private long lastNumbersMs;
        private bool goSent = true;
        private long armDeadlineMs;
        private long linkingStartMs;
        /// <summary>Since when no game has been in the online session of this race, or -1.</summary>
        private long nobodyInSinceMs = -1;
        private bool warnedLinking;
        private long okSinceMs = -1;
        private int sentMatch = -1;
        private bool disposed;

        public RefRoomHost(IOverlay overlay, IClock clock, ILog log)
        {
            this.overlay = overlay;
            this.clock = clock;
            this.log = log;
            overlay.HelloReceived += OnHello;
            overlay.ControlReceived += OnControl;
            overlay.PeerLost += OnPeerLost;
        }

        public event Action<RoomSnapshot> SnapshotChanged;
        public event Action<RoomNotice> Notice;
        public event Action<int> Go;
        public event Action<RoomClosedInfo> Closed;

        public bool InRoom { get { lock (Gate) { return inRoom; } } }
        public bool IsHost { get { return true; } }
        public int MySlot { get { lock (Gate) { return inRoom ? Proto.HostSlot : -1; } } }
        public RoomSnapshot Snapshot { get { lock (Gate) { return inRoom ? snapshot : null; } } }

        public RoomCreated Create(CreateRoomRequest request)
        {
            if (request == null) throw new ArgumentNullException("request");
            RoomCreated created = new RoomCreated();
            lock (Gate)
            {
                if (inRoom) throw new InvalidOperationException("Already in a room.");
                if (!overlay.IsOpen) throw new InvalidOperationException("The overlay socket is not open.");
                roomBits = RoomCode.NewRoomBits();
                byte[] secret = new byte[32];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(secret);
                HostingInfo info = new HostingInfo();
                info.RoomBits = roomBits;
                info.RoomSecret = secret;
                info.HostEpoch = 1;
                overlay.StartHosting(info);

                build = request.Build ?? new BuildFingerprint();
                publicEndPoint = request.PublicEndPoint;
                lanEndPoints = request.LanEndPoints ?? new IPEndPoint[0];
                settings = (request.Settings ?? new RoomSettings()).Clone();
                members.Clear();
                Member host = new Member();
                host.Slot = Proto.HostSlot;
                host.Epoch = 1;
                host.Name = Texts.CleanName(request.PlayerName);
                members[0] = host;
                epochCounter = 1;
                rev = 0;
                phase = RoomPhase.Lobby;
                match = 0;
                sentMatch = -1;
                goSent = true;
                okSinceMs = -1;
                lastSignature = null;
                inRoom = true;

                code = RoomCode.CanEncode(publicEndPoint) ? RoomCode.Format(RoomCode.Encode(publicEndPoint, roomBits)) : null;
                created.Code = code;
                created.Invite = Invite.Encode(roomBits, publicEndPoint, lanEndPoints);
                created.RoomBits = roomBits;
                log.Online("rooms", "Room created.");
                PublishLocked();
            }
            Flush();
            return created;
        }

        private string AnnouncementLocked()
        {
            Member host = members[0];
            IPEndPoint local = overlay.LocalEndPoint;
            return Json.Write(new JsonObject()
                .Set("name", host.Name)
                .Set("players", members.Count)
                .Set("max", Proto.MaxPlayers)
                .Set("phase", RoomPhaseText.ToWire(phase))
                .Set("bits", roomBits)
                .Set("port", local == null ? Proto.OverlayPortFirst : local.Port)
                .Set("proto", Proto.ProtocolVersion)
                .Set("patch", build.PatchVersion)
                .Set("dol", build.DolSha1));
        }

        // ---- snapshots ------------------------------------------------------------------------------

        private RoomSnapshot BuildLocked(long revision)
        {
            RoomSnapshot s = new RoomSnapshot();
            s.Revision = revision;
            s.Code = code ?? "";
            s.Phase = phase;
            s.Match = match;
            s.HostSlot = Proto.HostSlot;
            s.MySlot = Proto.HostSlot;
            s.Settings = settings.Clone();
            List<RoomMember> list = new List<RoomMember>();
            foreach (Member m in members.Values)
            {
                RoomMember rm = new RoomMember();
                rm.Slot = m.Slot;
                rm.Epoch = m.Epoch;
                rm.Name = m.Name;
                rm.Stage = m.Stage;
                rm.WaitingMs = m.WaitingMs;
                rm.GameSpeedPercent = m.Speed;
                rm.DolphinDiffers = m.DolphinDiffers;
                List<IPEndPoint> eps = new List<IPEndPoint>();
                if (m.Slot == Proto.HostSlot)
                {
                    if (publicEndPoint != null) eps.Add(publicEndPoint);
                    eps.AddRange(lanEndPoints);
                }
                else
                {
                    IPEndPoint seen = overlay.GetObservedEndPoint(m.Slot);
                    if (seen != null) eps.Add(seen);
                    for (int i = 0; i < m.Lan.Length; i++) if (!eps.Contains(m.Lan[i])) eps.Add(m.Lan[i]);
                }
                rm.EndPoints = eps.ToArray();
                rm.Links = m.Links;
                list.Add(rm);
            }
            s.Members = list.ToArray();
            s.WhyNotStart = WhyNotLocked(s);
            return s;
        }

        private string WhyNotLocked(RoomSnapshot s)
        {
            if (phase != RoomPhase.Lobby) return Texts.MatchRunning;
            if (s.Members.Length < 2) return Texts.WaitingForFriend;
            for (int i = 0; i < s.Members.Length; i++)
            {
                for (int j = i + 1; j < s.Members.Length; j++)
                {
                    if (!s.PairVerified(s.Members[i].Slot, s.Members[j].Slot)) return Texts.StillConnecting(s.Members[i].Name, s.Members[j].Name);
                }
            }
            if (settings.Barrier != BarrierMode.Off)
            {
                for (int i = 0; i < s.Members.Length; i++)
                {
                    if (s.Members[i].Stage == GameStage.NotRunning) return Texts.WaitingForGame(s.Members[i].Name);
                }
                for (int i = 0; i < s.Members.Length; i++)
                {
                    if (s.Members[i].Stage == GameStage.Booted) return Texts.WaitingForOnlineRace(s.Members[i].Name);
                }
            }
            if (settings.RequireSameDolphin)
            {
                for (int i = 0; i < s.Members.Length; i++)
                {
                    if (s.Members[i].DolphinDiffers) return Texts.DifferentDolphin(s.Members[i].Name);
                }
            }
            return null;
        }

        private static string Signature(RoomSnapshot s)
        {
            JsonObject o = s.ToJson();
            o.Set("rev", 0);
            return Json.Write(o);
        }

        /// <summary>Makes a new snapshot and queues its effects in the order the contract demands.</summary>
        private void PublishLocked()
        {
            rev++;
            RoomSnapshot s = BuildLocked(rev);
            snapshot = s;
            lastSignature = Signature(s);
            lastNumbersMs = clock.NowMs;
            string json = Json.Write(s.ToJson());
            List<PeerInfo> infos = new List<PeerInfo>();
            List<int> guests = new List<int>();
            for (int i = 0; i < s.Members.Length; i++)
            {
                if (s.Members[i].Slot == Proto.HostSlot) continue;
                PeerInfo p = new PeerInfo();
                p.Slot = s.Members[i].Slot;
                p.Epoch = s.Members[i].Epoch;
                p.EndPoints = s.Members[i].EndPoints;
                infos.Add(p);
                guests.Add(p.Slot);
            }
            bool matchChanged = sentMatch != match;
            sentMatch = match;
            int matchNow = match;
            string announcement = AnnouncementLocked();
            Later(delegate
            {
                Action<RoomSnapshot> h = SnapshotChanged;
                if (h != null) h(s);
                overlay.SetPeers(infos.ToArray());
                if (matchChanged) overlay.SetMatch(matchNow);
                for (int i = 0; i < guests.Count; i++) overlay.SendControl(guests[i], json);
                overlay.SetLanAnnouncement(announcement);
            });
        }

        private void NoticeLocked(string kind, int slot, string name, string text)
        {
            RoomNotice n = new RoomNotice();
            n.Kind = kind;
            n.Slot = slot;
            n.Name = name ?? "";
            n.Text = text ?? "";
            n.Match = match;
            string json = Json.Write(new JsonObject().Set("t", Msg.Notice).Set("kind", kind).Set("slot", slot)
                .Set("name", n.Name).Set("text", n.Text).Set("match", match));
            List<int> guests = new List<int>();
            foreach (Member m in members.Values) if (m.Slot != Proto.HostSlot) guests.Add(m.Slot);
            Later(delegate
            {
                for (int i = 0; i < guests.Count; i++) overlay.SendControl(guests[i], json);
                Action<RoomNotice> h = Notice;
                if (h != null) h(n);
            });
        }

        private void ToLobbyLocked()
        {
            phase = RoomPhase.Lobby;
            goSent = true;
            okSinceMs = -1;
            foreach (Member m in members.Values)
            {
                m.StageValidFromRev = rev + 1;
                if (m.Stage > GameStage.Booted) m.Stage = GameStage.Booted;
                m.WaitingMs = 0;
            }
        }

        // ---- overlay events ----------------------------------------------------------------------------

        private void OnHello(HelloRequest request)
        {
            lock (Gate)
            {
                if (!inRoom)
                {
                    overlay.RefuseHello(request, RefuseCode.Closed, Texts.RefusedClosed);
                    return;
                }
                JsonObject hello;
                if (!Json.TryParseObject(request.Json, out hello))
                {
                    overlay.RefuseHello(request, RefuseCode.Version, Texts.RefusedVersion);
                    return;
                }
                BuildFingerprint guest = BuildFingerprint.FromHello(hello);
                string gateCode = BuildFingerprint.GateCode(build, guest);
                if (gateCode != null)
                {
                    overlay.RefuseHello(request, gateCode, Texts.ForRefusal(gateCode));
                    return;
                }
                if (phase != RoomPhase.Lobby)
                {
                    overlay.RefuseHello(request, RefuseCode.Closed, Texts.RefusedClosed);
                    return;
                }
                int slot = -1;
                for (int i = 1; i < Proto.MaxPlayers; i++)
                {
                    if (!members.ContainsKey(i)) { slot = i; break; }
                }
                if (slot < 0 || epochCounter >= 65000)
                {
                    overlay.RefuseHello(request, RefuseCode.Full, Texts.RefusedFull);
                    return;
                }
                Member m = new Member();
                m.Slot = slot;
                m.Epoch = ++epochCounter;
                m.Name = Texts.CleanName(hello.GetString("name", null));
                m.DolphinDiffers = BuildFingerprint.DolphinDiffers(build, guest);
                List<IPEndPoint> lan = new List<IPEndPoint>();
                JsonArray lanJson = hello.GetArray("lan");
                if (lanJson != null)
                {
                    for (int i = 0; i < lanJson.Count && lan.Count < 4; i++)
                    {
                        IPEndPoint ep = EndPointText.FromWire(lanJson.GetString(i, null));
                        if (ep != null) lan.Add(ep);
                    }
                }
                m.Lan = lan.ToArray();
                string joined = Json.Write(new JsonObject()
                    .Set("code", code ?? "")
                    .Set("host_name", members[0].Name)
                    .Set("match", match)
                    .Set("dolphin_differs", m.DolphinDiffers));
                overlay.AcceptHello(request, slot, m.Epoch, joined);
                members[slot] = m;
                log.Online("rooms", LogFormat.Player(slot) + " joined.");
                PublishLocked();
                NoticeLocked("joined", slot, m.Name, Texts.Joined(m.Name));
            }
            Flush();
        }

        private void OnControl(int fromSlot, string json)
        {
            lock (Gate)
            {
                Member m;
                JsonObject o;
                if (!inRoom || fromSlot == Proto.HostSlot || !members.TryGetValue(fromSlot, out m)) return;
                if (!Json.TryParseObject(json, out o)) return;
                string t = o.GetString("t", "");
                if (t == Msg.Stats || t == Msg.Stage)
                {
                    long seen = o.GetLong("seen", 0);
                    GameStage reported = GameStageText.FromWire(o.GetString("stage", "idle"));
                    if (seen < m.StageValidFromRev && reported > GameStage.Booted) reported = GameStage.Booted;
                    bool stageChanged = reported != m.Stage;
                    m.Stage = reported;
                    m.WaitingMs = reported == GameStage.AskedForAddress ? o.GetLong("wait_ms", 0) : 0;
                    if (t == Msg.Stats)
                    {
                        m.Speed = o.GetInt("speed", -1);
                        m.Links = LinksFromJson(o.GetArray("links"));
                    }
                    if (stageChanged) PublishLocked();
                }
                else if (t == Msg.Armed)
                {
                    m.ArmedMatch = o.GetInt("match", -1);
                }
                else if (t == Msg.Leave)
                {
                    RemoveLocked(fromSlot, "left");
                }
            }
            Flush();
        }

        private void OnPeerLost(int slot, string why)
        {
            lock (Gate)
            {
                if (!inRoom) return;
                RemoveLocked(slot, why == "bye" ? "left" : "lost");
            }
            Flush();
        }

        private void RemoveLocked(int slot, string kind)
        {
            Member m;
            if (slot == Proto.HostSlot || !members.TryGetValue(slot, out m)) return;
            members.Remove(slot);
            // 7.5 step 6: a race goes on without them; linking ends only when one player is left.
            bool racedOn = phase == RoomPhase.Racing && m.Stage >= GameStage.Linked;
            bool ends = phase == RoomPhase.Linking && members.Count < 2;
            if (ends) ToLobbyLocked();
            log.Online("rooms", LogFormat.Player(slot) + (kind == "left" ? " left." : " lost connection."));
            PublishLocked();
            string text;
            if (racedOn) text = kind == "left" ? Texts.RaceGoesOnLeft(m.Name) : Texts.RaceGoesOnLost(m.Name);
            else if (ends) text = kind == "left" ? Texts.LeftDuringMatch(m.Name) : Texts.BackToLobbyBecause(m.Name);
            else text = kind == "left" ? Texts.Left(m.Name) : Texts.Lost(m.Name);
            NoticeLocked(kind, slot, m.Name, text);
        }

        // ---- host actions --------------------------------------------------------------------------------

        public string WhyNotStart()
        {
            lock (Gate)
            {
                if (!inRoom) return Texts.WaitingForFriend;
                return WhyNotLocked(BuildLocked(rev));
            }
        }

        public void Start()
        {
            lock (Gate)
            {
                StartLocked();
            }
            Flush();
        }

        private void StartLocked()
        {
            if (!inRoom) return;
            if (WhyNotLocked(BuildLocked(rev)) != null) return;
            match++;
            phase = RoomPhase.Linking;
            goSent = false;
            armDeadlineMs = clock.NowMs + Proto.ArmTimeoutMs;
            linkingStartMs = clock.NowMs;
            warnedLinking = false;
            okSinceMs = -1;
            log.Online("rooms", "Match " + match + ": the host started.");
            PublishLocked();
            NoticeLocked("start", -1, "", "The host started the match.");
        }

        public void ReturnToLobby()
        {
            lock (Gate)
            {
                if (!inRoom || phase == RoomPhase.Lobby) return;
                ToLobbyLocked();
                log.Online("rooms", "Match " + match + ": back to the lobby.");
                PublishLocked();
                NoticeLocked("lobby", -1, "", "Everyone is back in the lobby.");
            }
            Flush();
        }

        public void SetSettings(RoomSettings newSettings)
        {
            if (newSettings == null) return;
            lock (Gate)
            {
                if (!inRoom) return;
                settings = newSettings.Clone();
                PublishLocked();
            }
            Flush();
        }

        public void ReportLocalStage(GameStage stage, long waitingMs)
        {
            lock (Gate)
            {
                Member host;
                if (!inRoom || !members.TryGetValue(Proto.HostSlot, out host)) return;
                bool changed = host.Stage != stage;
                host.Stage = stage;
                host.WaitingMs = stage == GameStage.AskedForAddress ? waitingMs : 0;
                if (changed) PublishLocked();
            }
            Flush();
        }

        public void ReportLocalGameSpeed(int percent)
        {
            lock (Gate)
            {
                Member host;
                if (inRoom && members.TryGetValue(Proto.HostSlot, out host)) host.Speed = percent;
            }
        }

        public void Leave()
        {
            lock (Gate)
            {
                if (!inRoom) return;
                inRoom = false;
                string json = Json.Write(new JsonObject().Set("t", Msg.Closed).Set("reason", "host_left").Set("text", Texts.HostClosed));
                List<int> guests = new List<int>();
                foreach (Member m in members.Values) if (m.Slot != Proto.HostSlot) guests.Add(m.Slot);
                members.Clear();
                log.Online("rooms", "The host closed the room.");
                Later(delegate
                {
                    for (int i = 0; i < guests.Count; i++) overlay.SendControl(guests[i], json);
                    overlay.SetLanAnnouncement(null);
                    overlay.LeaveSession();
                    RoomClosedInfo info = new RoomClosedInfo();
                    info.Reason = RoomCloseReason.YouLeft;
                    info.Text = Texts.YouLeft;
                    Action<RoomClosedInfo> h = Closed;
                    if (h != null) h(info);
                });
            }
            Flush();
        }

        public void Tick()
        {
            lock (Gate)
            {
                if (!inRoom) return;
                long now = clock.NowMs;
                if (!goSent)
                {
                    bool all = true;
                    foreach (Member m in members.Values)
                    {
                        if (m.Slot != Proto.HostSlot && m.ArmedMatch != match) all = false;
                    }
                    if (all || now >= armDeadlineMs)
                    {
                        goSent = true;
                        int matchNow = match;
                        string json = Json.Write(new JsonObject().Set("t", Msg.Go).Set("match", matchNow));
                        List<int> guests = new List<int>();
                        foreach (Member m in members.Values) if (m.Slot != Proto.HostSlot) guests.Add(m.Slot);
                        log.Online("rooms", "Match " + matchNow + ": start released.");
                        Later(delegate
                        {
                            for (int i = 0; i < guests.Count; i++) overlay.SendControl(guests[i], json);
                            Action<int> h = Go;
                            if (h != null) h(matchNow);
                        });
                    }
                }
                if (phase == RoomPhase.Linking)
                {
                    // 7.5 step 5: the first game in the session makes it a race.
                    bool allLinked = true, oneRaces = false;
                    foreach (Member m in members.Values)
                    {
                        if (m.Stage < GameStage.Linked) allLinked = false;
                        if (m.Stage == GameStage.Racing) oneRaces = true;
                    }
                    if (allLinked) linkingStartMs = now;
                    if (oneRaces && goSent)
                    {
                        phase = RoomPhase.Racing;
                        nobodyInSinceMs = -1;
                        PublishLocked();
                    }
                    else if (!warnedLinking && now - linkingStartMs >= Proto.LinkingWarnMs)
                    {
                        warnedLinking = true;
                        NoticeLocked("warning", -1, "", Texts.LinkingSlow);
                    }
                }
                if (phase == RoomPhase.Racing)
                {
                    // 7.5: no game has been in the session for 3 s (60 s while somebody is on the way back in).
                    bool anyIn = false, onTheWay = false;
                    foreach (Member m in members.Values)
                    {
                        if (m.Stage >= GameStage.Linked) anyIn = true;
                        else if (m.Stage >= GameStage.AskedForAddress) onTheWay = true;
                    }
                    if (anyIn) nobodyInSinceMs = -1;
                    else if (nobodyInSinceMs < 0) nobodyInSinceMs = now;
                    else if (now - nobodyInSinceMs >= (onTheWay ? 60000 : 3000))
                    {
                        ToLobbyLocked();
                        PublishLocked();
                        NoticeLocked("lobby", -1, "", "Everyone is back in the lobby.");
                    }
                }
                if (now - lastNumbersMs >= (phase == RoomPhase.Racing ? 10000 : Proto.SnapshotMinIntervalMs))
                {
                    lastNumbersMs = now;
                    Member host;
                    if (members.TryGetValue(Proto.HostSlot, out host)) host.Links = LinksFrom(overlay.GetAllLinkStats());
                    RoomSnapshot candidate = BuildLocked(rev + 1);
                    if (Signature(candidate) != lastSignature) PublishLocked();
                }
                if (settings.AutoStart && phase == RoomPhase.Lobby)
                {
                    if (snapshot != null && snapshot.WhyNotStart == null && WhyNotLocked(BuildLocked(rev)) == null)
                    {
                        if (okSinceMs < 0) okSinceMs = now;
                        else if (now - okSinceMs >= Proto.AutoStartDelayMs) StartLocked();
                    }
                    else
                    {
                        okSinceMs = -1;
                    }
                }
            }
            Flush();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Leave();
            overlay.HelloReceived -= OnHello;
            overlay.ControlReceived -= OnControl;
            overlay.PeerLost -= OnPeerLost;
        }
    }

    /// <summary>Reference fake of the room client (guest side), CONTRACTS.md section 7. Not the product.</summary>
    public sealed class RefRoomClient : RefRoomBase, IRoomClient
    {
        private readonly IOverlay overlay;
        private readonly IClock clock;
        private readonly ILog log;
        private bool inRoom;
        private bool joining;
        private bool searching;
        private long searchUntilMs;
        private JoinRequest request;
        private readonly List<IPEndPoint> found = new List<IPEndPoint>();
        private int mySlot = -1;
        private RoomSnapshot snapshot;
        private long lastRev = -1;
        private int currentMatch = -1;
        private GameStage localStage;
        private long localWaitingMs;
        private int localSpeed = -1;
        private long lastStatsMs = -1;
        private bool disposed;

        public RefRoomClient(IOverlay overlay, IClock clock, ILog log)
        {
            this.overlay = overlay;
            this.clock = clock;
            this.log = log;
            overlay.JoinCompleted += OnJoinResult;
            overlay.ControlReceived += OnControl;
            overlay.PeerLost += OnPeerLost;
            overlay.LanRoomFound += OnLanRoom;
        }

        public event Action<RoomSnapshot> SnapshotChanged;
        public event Action<RoomNotice> Notice;
        public event Action<int> Go;
        public event Action<RoomClosedInfo> Closed;
        public event Action<JoinFinished> JoinCompleted;

        public bool InRoom { get { lock (Gate) { return inRoom; } } }
        public bool IsHost { get { return false; } }
        public int MySlot { get { lock (Gate) { return inRoom ? mySlot : -1; } } }
        public RoomSnapshot Snapshot { get { lock (Gate) { return inRoom ? snapshot : null; } } }
        public bool IsJoining { get { lock (Gate) { return joining; } } }

        public void Join(JoinRequest joinRequest)
        {
            if (joinRequest == null || joinRequest.Target == null) throw new ArgumentNullException("joinRequest");
            lock (Gate)
            {
                if (inRoom || joining) throw new InvalidOperationException("Already in a room or joining one.");
                request = joinRequest;
                joining = true;
                found.Clear();
                IPEndPoint[] eps = request.Target.EndPoints ?? new IPEndPoint[0];
                if (eps.Length <= 1)
                {
                    searching = true;
                    searchUntilMs = clock.NowMs + Proto.LanSearchMs / 4;
                    Later(delegate { overlay.BeginLanSearch(); });
                }
                else
                {
                    BeginLocked();
                }
            }
            Flush();
        }

        private void BeginLocked()
        {
            searching = false;
            List<IPEndPoint> eps = new List<IPEndPoint>(request.Target.EndPoints ?? new IPEndPoint[0]);
            for (int i = 0; i < found.Count; i++) if (!eps.Contains(found[i])) eps.Add(found[i]);
            if (eps.Count == 0)
            {
                joining = false;
                FinishLocked(false, "noanswer", Texts.HomeNetworkOnlyCode, -1);
                return;
            }
            JoinTarget target = new JoinTarget();
            target.RoomBits = request.Target.RoomBits;
            target.EndPoints = eps.ToArray();
            BuildFingerprint fp = request.Build ?? new BuildFingerprint();
            JsonArray lan = new JsonArray();
            IPEndPoint[] mine = request.LanEndPoints ?? new IPEndPoint[0];
            for (int i = 0; i < mine.Length && i < 4; i++) lan.Add(EndPointText.ToWire(mine[i]));
            string hello = Json.Write(new JsonObject()
                .Set("proto", fp.Protocol)
                .Set("app", fp.AppVersion)
                .Set("name", Texts.CleanName(request.PlayerName))
                .Set("build", fp.BuildToJson())
                .Set("dolphin", fp.DolphinToJson())
                .Set("lan", lan));
            Later(delegate { overlay.BeginJoin(target, hello); });
        }

        private void FinishLocked(bool joined, string code, string text, int slot)
        {
            JoinFinished f = new JoinFinished();
            f.Joined = joined;
            f.Code = code;
            f.Text = text;
            f.Slot = slot;
            Later(delegate
            {
                Action<JoinFinished> h = JoinCompleted;
                if (h != null) h(f);
            });
        }

        public void CancelJoin()
        {
            lock (Gate)
            {
                if (!joining) return;
                if (searching)
                {
                    searching = false;
                    joining = false;
                    FinishLocked(false, "cancelled", "", -1);
                }
                else
                {
                    Later(delegate { overlay.CancelJoin(); });
                }
            }
            Flush();
        }

        private void OnLanRoom(LanRoom room)
        {
            lock (Gate)
            {
                JsonObject o;
                if (!searching || room == null || room.From == null || !Json.TryParseObject(room.Json, out o)) return;
                if (o.GetInt("bits", -1) != request.Target.RoomBits) return;
                IPEndPoint ep = new IPEndPoint(room.From.Address, o.GetInt("port", room.From.Port));
                if (!found.Contains(ep)) found.Add(ep);
            }
        }

        private void OnJoinResult(JoinResult r)
        {
            lock (Gate)
            {
                if (!joining || r == null) return;
                joining = false;
                if (r.Outcome == JoinOutcome.Joined)
                {
                    inRoom = true;
                    mySlot = r.Slot;
                    snapshot = null;
                    lastRev = -1;
                    currentMatch = -1;
                    lastStatsMs = -1;
                    log.Online("rooms", "Joined the room as " + LogFormat.Player(r.Slot) + ".");
                    FinishLocked(true, null, null, r.Slot);
                }
                else if (r.Outcome == JoinOutcome.Refused)
                {
                    FinishLocked(false, r.RefuseCode, Texts.ForRefusal(r.RefuseCode) ?? r.RefuseText, -1);
                }
                else if (r.Outcome == JoinOutcome.NoAnswer)
                {
                    FinishLocked(false, "noanswer", Texts.NoAnswer, -1);
                }
                else
                {
                    FinishLocked(false, "cancelled", "", -1);
                }
            }
            Flush();
        }

        private void OnControl(int fromSlot, string json)
        {
            lock (Gate)
            {
                JsonObject o;
                if (!inRoom || fromSlot != Proto.HostSlot || !Json.TryParseObject(json, out o)) return;
                string t = o.GetString("t", "");
                if (t == Msg.Room)
                {
                    RoomSnapshot s = RoomSnapshot.FromJson(o, mySlot);
                    if (s == null || s.Revision <= lastRev) return;
                    if (s.Find(mySlot) == null)
                    {
                        CloseLocked(RoomCloseReason.Dropped);
                    }
                    else
                    {
                        lastRev = s.Revision;
                        snapshot = s;
                        List<PeerInfo> infos = new List<PeerInfo>();
                        for (int i = 0; i < s.Members.Length; i++)
                        {
                            if (s.Members[i].Slot == mySlot) continue;
                            PeerInfo p = new PeerInfo();
                            p.Slot = s.Members[i].Slot;
                            p.Epoch = s.Members[i].Epoch;
                            p.EndPoints = s.Members[i].Slot == Proto.HostSlot ? new IPEndPoint[0] : s.Members[i].EndPoints;
                            infos.Add(p);
                        }
                        bool matchChanged = s.Match != currentMatch;
                        currentMatch = s.Match;
                        int matchNow = s.Match;
                        Later(delegate
                        {
                            Action<RoomSnapshot> h = SnapshotChanged;
                            if (h != null) h(s);
                            overlay.SetPeers(infos.ToArray());
                            if (matchChanged)
                            {
                                overlay.SetMatch(matchNow);
                                overlay.SendControl(Proto.HostSlot, Json.Write(new JsonObject().Set("t", Msg.Armed).Set("match", matchNow)));
                            }
                        });
                    }
                }
                else if (t == Msg.Go)
                {
                    int m = o.GetInt("match", -1);
                    if (m == currentMatch)
                    {
                        Later(delegate
                        {
                            Action<int> h = Go;
                            if (h != null) h(m);
                        });
                    }
                }
                else if (t == Msg.Notice)
                {
                    RoomNotice n = new RoomNotice();
                    n.Kind = o.GetString("kind", "");
                    n.Slot = o.GetInt("slot", -1);
                    n.Name = Texts.CleanName(o.GetString("name", ""));
                    n.Text = o.GetString("text", "");
                    n.Match = o.GetInt("match", 0);
                    Later(delegate
                    {
                        Action<RoomNotice> h = Notice;
                        if (h != null) h(n);
                    });
                }
                else if (t == Msg.Closed)
                {
                    CloseLocked(o.GetString("reason", "") == "host_left" ? RoomCloseReason.HostClosed : RoomCloseReason.Dropped);
                }
            }
            Flush();
        }

        private void OnPeerLost(int slot, string why)
        {
            lock (Gate)
            {
                if (!inRoom || slot != Proto.HostSlot) return;
                CloseLocked(why == "bye" ? RoomCloseReason.HostClosed : RoomCloseReason.HostLost);
            }
            Flush();
        }

        private void CloseLocked(RoomCloseReason reason)
        {
            if (!inRoom) return;
            inRoom = false;
            snapshot = null;
            mySlot = -1;
            log.Online("rooms", "The room is over: " + Texts.ForClose(reason));
            Later(delegate
            {
                overlay.LeaveSession();
                RoomClosedInfo info = new RoomClosedInfo();
                info.Reason = reason;
                info.Text = Texts.ForClose(reason);
                Action<RoomClosedInfo> h = Closed;
                if (h != null) h(info);
            });
        }

        private JsonObject StageJsonLocked(string type)
        {
            return new JsonObject()
                .Set("t", type)
                .Set("seen", lastRev < 0 ? 0 : lastRev)
                .Set("stage", GameStageText.ToWire(localStage))
                .Set("wait_ms", localWaitingMs);
        }

        public void ReportLocalStage(GameStage stage, long waitingMs)
        {
            lock (Gate)
            {
                bool changed = stage != localStage;
                localStage = stage;
                localWaitingMs = waitingMs;
                if (!inRoom || !changed) return;
                string json = Json.Write(StageJsonLocked(Msg.Stage));
                Later(delegate { overlay.SendControl(Proto.HostSlot, json); });
            }
            Flush();
        }

        public void ReportLocalGameSpeed(int percent)
        {
            lock (Gate) { localSpeed = percent; }
        }

        public void Leave()
        {
            lock (Gate)
            {
                if (joining)
                {
                    Later(delegate { overlay.CancelJoin(); });
                }
                if (inRoom)
                {
                    inRoom = false;
                    snapshot = null;
                    mySlot = -1;
                    string json = Json.Write(new JsonObject().Set("t", Msg.Leave));
                    Later(delegate
                    {
                        overlay.SendControl(Proto.HostSlot, json);
                        overlay.LeaveSession();
                        RoomClosedInfo info = new RoomClosedInfo();
                        info.Reason = RoomCloseReason.YouLeft;
                        info.Text = Texts.YouLeft;
                        Action<RoomClosedInfo> h = Closed;
                        if (h != null) h(info);
                    });
                }
            }
            Flush();
        }

        public void Tick()
        {
            lock (Gate)
            {
                long now = clock.NowMs;
                if (joining && searching && now >= searchUntilMs) BeginLocked();
                if (inRoom && (lastStatsMs < 0 || now - lastStatsMs >= Proto.StatsIntervalMs))
                {
                    lastStatsMs = now;
                    JsonObject o = StageJsonLocked(Msg.Stats);
                    o.Set("speed", localSpeed);
                    o.Set("links", LinksToJson(LinksFrom(overlay.GetAllLinkStats())));
                    string json = Json.Write(o);
                    Later(delegate { overlay.SendControl(Proto.HostSlot, json); });
                }
            }
            Flush();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Leave();
            overlay.JoinCompleted -= OnJoinResult;
            overlay.ControlReceived -= OnControl;
            overlay.PeerLost -= OnPeerLost;
            overlay.LanRoomFound -= OnLanRoom;
        }
    }

    /// <summary>The rig's reference fakes behind the composition seam.</summary>
    public sealed class ReferencePackages : IPackageFactory
    {
        public string Name { get { return "reference fakes (rig self-test only, not the product)"; } }
        public bool IsReference { get { return true; } }

        public IDolphinPort CreateDolphinPort(DolphinPortOptions options, IClock clock, ILog log)
        {
            DolphinPortOptions o = options ?? new DolphinPortOptions();
            IPEndPoint bind = new IPEndPoint(IPAddress.Parse(o.BindAddress), o.Port);
            return new RefDolphinPort(delegate { return new UdpLoopbackTransport(bind); }, clock, log);
        }

        public IFrameFilter CreateFilter() { return new RefFrameFilter(); }
        public IDhcpAnswerer CreateDhcpAnswerer() { return new RefDhcpAnswerer(); }
        public IFrameSwitch CreateSwitch(IClock clock, ILog log) { return new RefFrameSwitch(clock, log); }
        public IOverlay CreateOverlay(INetworkEnvironment environment, IClock clock, ILog log) { return new RefOverlay(environment, clock, log); }
        public IImpairedNetwork CreateImpairedNetwork(IClock clock, int seed) { return null; }
        public IRoomHost CreateHost(IOverlay overlay, IClock clock, ILog log) { return new RefRoomHost(overlay, clock, log); }
        public IRoomClient CreateClient(IOverlay overlay, IClock clock, ILog log) { return new RefRoomClient(overlay, clock, log); }
    }
}
