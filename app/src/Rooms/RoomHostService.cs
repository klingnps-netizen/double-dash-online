using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Ddo.Rooms
{
    /// <summary>
    /// The room service, run inside the host's app (CONTRACTS.md section 7). The host is slot 0.
    ///
    /// Threads: overlay events arrive on the network thread, Tick() on the app's tick thread, the
    /// public methods from anywhere. All state lives behind one lock; events and overlay calls that
    /// must follow an event are queued and run outside the lock, in order (EffectQueue).
    /// Both the host object and the guest object of an app share one overlay, so this object does
    /// nothing with overlay events unless it is hosting.
    /// </summary>
    public sealed class RoomHostService : IRoomHost
    {
        private sealed class Member
        {
            public int Slot;
            public int Epoch;
            public string Name = "";
            /// <summary>As last reported (by the member's stats, or by ReportLocalStage for the host).</summary>
            public GameStage Stage;
            public long WaitingMs;
            public int Speed = -1;
            public bool DolphinDiffers;
            public IPEndPoint[] Lan = RoomWire.NoEndPoints;
            /// <summary>Guest: where its HELLO came from. Known from the first moment, before the overlay has a session for it.</summary>
            public IPEndPoint Observed;
            /// <summary>Guest: the overlay has been given this member (AcceptHello has run), so its view of the slot is about this member.</summary>
            public bool Accepted;
            /// <summary>Guest: its own latest link reports, already filtered to what it can know.</summary>
            public List<LinkReport> Links = new List<LinkReport>();
            /// <summary>Guest: the newest snapshot revision it has confirmed seeing.</summary>
            public long SeenRev;
            /// <summary>Revision of the first snapshot that listed this member.</summary>
            public long JoinRev;
            public long LastControlMs;
            public int ArmedMatch = -1;
        }

        private readonly IOverlay overlay;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly object gate = new object();
        private readonly EffectQueue effects;
        private readonly JoinLimiter limiter = new JoinLimiter();
        private bool disposed;

        // ---- room state, all under gate --------------------------------------------------------
        private bool inRoom;
        private BuildFingerprint build;
        private int roomBits;
        private string code = "";
        private IPEndPoint publicEndPoint;
        private IPEndPoint[] lanEndPoints = RoomWire.NoEndPoints;
        private readonly Member[] members = new Member[Proto.MaxPlayers];
        private int joinCounter;
        /// <summary>App run (the hello's "run") -> the newest join attempt (its "try") seen from it in this room.</summary>
        private readonly Dictionary<string, int> newestTry = new Dictionary<string, int>();
        private RoomPhase phase;
        private int match;
        private long rev;
        private RoomSettings settings = new RoomSettings();
        private RoomSnapshot snapshot;

        private string lastStructure;
        private string lastNumbers;
        private long lastPublishMs;
        private int lastPublishedMatch;
        private long lastCheckMs;
        private bool dirty;
        private string lastAnnouncement;

        /// <summary>Guests' stage reports count as at most "booted" until they have seen this revision (7.5 step 6).</summary>
        private long stageFloorRev;
        /// <summary>The same for the host's own game: held from the return to the lobby until the lobby snapshot has been handed to the app.</summary>
        private long hostHeldRev = -1;
        private bool hostReportedWhileHeld;

        private long linkingSinceMs;
        private long linkingRev;
        private bool goSent;
        private bool linkingWarned;
        /// <summary>In this match everybody has been linked at the same time at least once (for the log).</summary>
        private bool linkedLogged;
        /// <summary>Phase linking: since when somebody has not been linked.</summary>
        private long notLinkedSinceMs;
        /// <summary>Phase racing: since when no member's game has been in the online session. -1 = one is.</summary>
        private long nobodyInSinceMs = -1;
        private long readySinceMs = -1;
        /// <summary>Who is ready and who is here, in one number, and since when that has not changed (starting without somebody).</summary>
        private long readySet = -1;
        private long readySetSinceMs;

        // While people race a snapshot goes to one guest at a time, from Tick().
        private string racingJson;
        private int racingPending;
        private int racingGapMs;
        private int racingLastSlot;
        private long racingLastMs;
        private long lastLimiterSweepMs;
        private readonly long[] lastZombieReplyMs = new long[Proto.MaxPlayers];

        public event Action<RoomSnapshot> SnapshotChanged;
        public event Action<RoomNotice> Notice;
        public event Action<int> Go;
        public event Action<RoomClosedInfo> Closed;

        public RoomHostService(IOverlay overlay, IClock clock, ILog log)
        {
            if (overlay == null) throw new ArgumentNullException("overlay");
            if (clock == null) throw new ArgumentNullException("clock");
            this.overlay = overlay;
            this.clock = clock;
            this.log = log ?? NullLog.Instance;
            effects = new EffectQueue(gate, this.log);
            overlay.HelloReceived += OnHello;
            overlay.ControlReceived += OnControl;
            overlay.PeerLost += OnPeerLost;
            overlay.PathChanged += OnPathChanged;
        }

        // ---- IRoomSession ------------------------------------------------------------------------

        public bool InRoom { get { lock (gate) { return inRoom; } } }
        public bool IsHost { get { return true; } }
        public int MySlot { get { lock (gate) { return inRoom ? Proto.HostSlot : -1; } } }
        public RoomSnapshot Snapshot { get { lock (gate) { return inRoom ? snapshot : null; } } }

        public RoomCreated Create(CreateRoomRequest request)
        {
            if (request == null) throw new ArgumentNullException("request");
            RoomCreated created = new RoomCreated();
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("RoomHostService");
                if (inRoom) throw new InvalidOperationException("Already in a room.");
                if (!overlay.IsOpen) throw new InvalidOperationException("The network is not open yet.");
                if (overlay.MySlot >= 0) throw new InvalidOperationException("Already in a room.");

                build = request.Build ?? new BuildFingerprint();
                settings = Sanitize(request.Settings ?? new RoomSettings());
                roomBits = RoomCode.NewRoomBits();
                byte[] secret = new byte[32];
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(secret);
                }
                publicEndPoint = request.PublicEndPoint != null && request.PublicEndPoint.Port > 0
                    && JoinCodes.IsInternetAddress(request.PublicEndPoint.Address) ? request.PublicEndPoint : null;
                lanEndPoints = RoomWire.CleanLan(request.LanEndPoints);
                string made = JoinCodes.MakeCode(publicEndPoint, roomBits);
                code = made ?? "";
                created.Code = made;
                created.Invite = JoinCodes.MakeInvite(publicEndPoint, lanEndPoints, roomBits);
                created.RoomBits = roomBits;

                for (int i = 0; i < members.Length; i++) members[i] = null;
                Member me = new Member();
                me.Slot = Proto.HostSlot;
                me.Epoch = 1;
                me.Name = NameRules.Clean(request.PlayerName);
                me.JoinRev = 1;
                members[Proto.HostSlot] = me;
                joinCounter = 1;
                phase = RoomPhase.Lobby;
                match = 0;
                rev = 0;
                snapshot = null;
                lastStructure = null;
                lastNumbers = null;
                lastPublishedMatch = 0;
                lastAnnouncement = null;
                stageFloorRev = 0;
                hostHeldRev = -1;
                hostReportedWhileHeld = false;
                goSent = false;
                linkingWarned = false;
                readySinceMs = -1;
                readySet = -1;
                racingPending = 0;
                limiter.Clear();
                newestTry.Clear();
                inRoom = true;

                HostingInfo info = new HostingInfo();
                info.RoomBits = roomBits;
                info.RoomSecret = secret;
                info.HostEpoch = 1;
                try
                {
                    overlay.StartHosting(info);
                    overlay.SetMatch(0);
                }
                catch
                {
                    inRoom = false;
                    members[Proto.HostSlot] = null;
                    throw;
                }
                log.Online(RoomWords.Source, "Room opened. You are " + LogFormat.Player(Proto.HostSlot) + " (the host)."
                    + (made == null ? " No room code is available, only the invite." : ""));
                Publish(true);
            }
            effects.Run();
            return created;
        }

        public string WhyNotStart()
        {
            lock (gate)
            {
                if (!inRoom) return Texts.WaitingForFriend;
                RoomSnapshot s = BuildSnapshot();
                string why = ComputeWhy(s);
                return why == null || StartableWithout(s, clock.NowMs) != null ? null : why;
            }
        }

        public void Start()
        {
            lock (gate)
            {
                if (!inRoom) return;
                RoomSnapshot s = BuildSnapshot();
                List<string> without = null;
                if (ComputeWhy(s) != null)
                {
                    without = StartableWithout(s, clock.NowMs);
                    if (without == null) return;
                }
                StartLocked(without);
            }
            effects.Run();
        }

        public void ReturnToLobby()
        {
            lock (gate)
            {
                if (!inRoom || phase == RoomPhase.Lobby) return;
                int ended = match;
                EnterLobby();
                Publish(true);
                AddNotice(RoomWords.KindLobby, -1, "", RoomWords.HostEndedMatch, null, -1);
                log.Online(RoomWords.Source, RoomWords.LogBackToLobby(ended));
            }
            effects.Run();
        }

        public void SetSettings(RoomSettings newSettings)
        {
            if (newSettings == null) throw new ArgumentNullException("newSettings");
            lock (gate)
            {
                if (!inRoom) return;
                RoomSettings wanted = Sanitize(newSettings);
                if (wanted.InputDelayFrames != settings.InputDelayFrames)
                {
                    // Every game must be started again with the new delay. Not in the middle of a match; and
                    // in the lobby no stage counts until it comes from somebody who knows about the change.
                    if (phase != RoomPhase.Lobby) wanted.InputDelayFrames = settings.InputDelayFrames;
                    else ForgetStages();
                }
                settings = wanted;
                readySinceMs = -1;
                Publish(false);
            }
            effects.Run();
        }

        public void ReportLocalStage(GameStage stage, long waitingMs)
        {
            lock (gate)
            {
                if (!inRoom) return;
                Member me = members[Proto.HostSlot];
                if (me == null) return;
                if (hostHeldRev >= 0) hostReportedWhileHeld = true;
                long wait = RoomWire.Clamp(waitingMs, 0, 3600000);
                if (me.Stage == stage && me.WaitingMs == wait) return;
                bool stageChanged = me.Stage != stage;
                me.Stage = stage;
                me.WaitingMs = wait;
                if (stageChanged) Publish(false);
                else dirty = true;
            }
            effects.Run();
        }

        public void ReportLocalGameSpeed(int percent)
        {
            lock (gate)
            {
                if (!inRoom) return;
                Member me = members[Proto.HostSlot];
                if (me == null) return;
                int clean = RoomWire.Clamp(percent, -1, 1000);
                if (me.Speed == clean) return;
                me.Speed = clean;
                dirty = true;
            }
        }

        public void Leave()
        {
            lock (gate)
            {
                if (!inRoom) return;
                CloseRoomLocked();
            }
            effects.Run();
        }

        public void Tick()
        {
            lock (gate)
            {
                if (!inRoom || disposed) return;
                long now = clock.NowMs;

                CheckGo(now);

                if (phase == RoomPhase.Linking && EveryoneLinked())
                {
                    // "N systems connected": it is up to the players when somebody presses START.
                    notLinkedSinceMs = now;
                }
                else if (phase == RoomPhase.Linking && !linkingWarned && now - notLinkedSinceMs >= Proto.LinkingWarnMs)
                {
                    linkingWarned = true;
                    AddNotice(RoomWords.KindWarning, -1, "", Texts.LinkingSlow, null, -1);
                    log.Online(RoomWords.Source, RoomWords.LogLinkingSlow(match));
                }
                else if (phase == RoomPhase.Racing && NobodyIsInTheSession(now))
                {
                    int ended = match;
                    EnterLobby();
                    Publish(true);
                    AddNotice(RoomWords.KindLobby, -1, "", RoomWords.NobodyRacing, null, -1);
                    log.Online(RoomWords.Source, RoomWords.LogBackToLobby(ended));
                }

                // A member whose room client has gone quiet although its overlay still answers.
                int quietLimit = phase == RoomPhase.Racing ? RoomTimings.MemberQuietRacingMs
                    : (phase == RoomPhase.Linking ? RoomTimings.MemberQuietLinkingMs : RoomTimings.MemberQuietLobbyMs);
                for (int slot = 1; slot < Proto.MaxPlayers; slot++)
                {
                    Member m = members[slot];
                    if (m != null && now - m.LastControlMs >= quietLimit)
                    {
                        RemoveMember(m, RoomWords.KindLost, RoomWords.WhyQuiet, true);
                    }
                }

                if (settings.AutoStart && phase == RoomPhase.Lobby)
                {
                    if (ComputeWhy(BuildSnapshot()) == null)
                    {
                        if (readySinceMs < 0) readySinceMs = now;
                        else if (now - readySinceMs >= Proto.AutoStartDelayMs) StartLocked(null);
                    }
                    else
                    {
                        readySinceMs = -1;
                    }
                }
                else
                {
                    readySinceMs = -1;
                }

                if (dirty || now - lastCheckMs >= RoomTimings.PublishCheckMs)
                {
                    lastCheckMs = now;
                    Publish(false);
                }
                SendNextRacingSnapshot(now);

                if (now - lastLimiterSweepMs >= Proto.HelloBanMs)
                {
                    lastLimiterSweepMs = now;
                    limiter.Forget(now);
                }
            }
            effects.Run();
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                if (inRoom) CloseRoomLocked();
                disposed = true;
            }
            effects.Run();
            overlay.HelloReceived -= OnHello;
            overlay.ControlReceived -= OnControl;
            overlay.PeerLost -= OnPeerLost;
            overlay.PathChanged -= OnPathChanged;
        }

        // ---- overlay events ------------------------------------------------------------------------

        private void OnHello(HelloRequest request)
        {
            if (request == null) return;
            lock (gate)
            {
                if (!inRoom || disposed) return;
                DecideHello(request, clock.NowMs);
            }
            effects.Run();
        }

        private void OnControl(int fromSlot, string json)
        {
            lock (gate)
            {
                if (!inRoom || disposed) return;
                if (fromSlot <= Proto.HostSlot || fromSlot >= Proto.MaxPlayers) return;
                long now = clock.NowMs;
                Member m = members[fromSlot];
                if (m == null)
                {
                    // Someone we no longer count as a member is still talking: tell it, at most once a second.
                    if (now - lastZombieReplyMs[fromSlot] >= 1000 || lastZombieReplyMs[fromSlot] == 0)
                    {
                        lastZombieReplyMs[fromSlot] = now == 0 ? 1 : now;
                        SendClosed(fromSlot, RoomWords.CloseDropped, Texts.Dropped);
                    }
                }
                else
                {
                    HandleControl(m, json, now);
                }
            }
            effects.Run();
        }

        private void OnPeerLost(int slot, string reason)
        {
            lock (gate)
            {
                if (!inRoom || disposed) return;
                if (slot <= Proto.HostSlot || slot >= Proto.MaxPlayers) return;
                Member m = members[slot];
                if (m == null) return;
                if (reason == RoomWords.WhyBye) RemoveMember(m, RoomWords.KindLeft, RoomWords.WhyBye, false);
                else RemoveMember(m, RoomWords.KindLost, reason == RoomWords.WhyControl ? RoomWords.WhyControl : RoomWords.WhySilent, false);
            }
            effects.Run();
        }

        private void OnPathChanged(int slot, LinkPath path)
        {
            lock (gate)
            {
                if (!inRoom || disposed) return;
                Publish(false);
            }
            effects.Run();
        }

        // ---- joining -----------------------------------------------------------------------------------

        private void DecideHello(HelloRequest request, long now)
        {
            IPAddress address = request.From == null ? null : request.From.Address;
            string place = NetText.Describe(address);

            if (!limiter.Allow(address, now))
            {
                Refuse(request, RefuseCode.Rate, Texts.RefusedRate, "too many tries from one place", place);
                return;
            }

            JsonObject hello = null;
            string json = request.Json;
            bool readable = json != null && json.Length <= Proto.MaxHelloJsonBytes
                && Encoding.UTF8.GetByteCount(json) <= Proto.MaxHelloJsonBytes
                && Json.TryParseObject(json, out hello);
            GateVerdict verdict = VersionGate.Judge(build, readable ? hello : null);
            if (verdict.Code != null)
            {
                Refuse(request, verdict.Code, verdict.Text, verdict.LogWords, place);
                return;
            }

            // An attempt that is not newer than one already seen from the same run of the same app: the
            // guest cancelled it and tried again, and the two datagrams swapped places on the way. Its
            // overlay is waiting for the newer attempt's answer; taking this one would throw out the
            // membership it actually holds.
            string run = RoomWire.CleanToken(hello.GetString("run", ""), 32);
            if (run.Length > 0)
            {
                int attempt = hello.GetInt("try", 0);
                int newest;
                if (newestTry.TryGetValue(run, out newest) && attempt <= newest)
                {
                    Refuse(request, RoomWords.CodeStale, RoomWords.StaleAttempt, "an older attempt arrived after a newer one", place);
                    return;
                }
                if (newestTry.Count >= RoomTimings.MaxRememberedRuns) newestTry.Clear();
                newestTry[run] = attempt;
            }

            // The same socket asking again with a new attempt: its old membership is dead (the app was
            // restarted, or it gave up and retried). Free that slot first; this is the rejoin path.
            bool rejoins = false;
            if (request.From != null)
            {
                for (int slot = 1; slot < Proto.MaxPlayers; slot++)
                {
                    Member old = members[slot];
                    if (old == null) continue;
                    IPEndPoint seen = ObservedOf(old);
                    if (seen == null || !seen.Equals(request.From)) continue;
                    RemoveMember(old, RoomWords.KindLost, RoomWords.WhyRejoin, false);
                    rejoins = true;
                }
            }

            // Before START is pressed in the game, somebody who was in this match can still come back into it.
            if (phase == RoomPhase.Racing || (phase == RoomPhase.Linking && !rejoins))
            {
                Refuse(request, RefuseCode.Closed, Texts.RefusedClosed, "the match has started", place);
                return;
            }
            int free = -1;
            for (int slot = 1; slot < Proto.MaxPlayers; slot++)
            {
                if (members[slot] == null) { free = slot; break; }
            }
            if (free < 0 || joinCounter >= RoomTimings.MaxEpoch)
            {
                Refuse(request, RefuseCode.Full, Texts.RefusedFull, "the room is full", place);
                return;
            }

            List<string> taken = new List<string>();
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                if (members[slot] != null) taken.Add(members[slot].Name);
            }
            Member m = new Member();
            m.Slot = free;
            m.Epoch = ++joinCounter;
            m.Name = NameRules.Unique(hello.GetString("name", null), taken);
            m.DolphinDiffers = verdict.DolphinDiffers;
            m.Lan = RoomWire.LanFromJson(hello.GetArray("lan"));
            m.Observed = request.From;
            m.JoinRev = rev + 1;
            m.LastControlMs = now;
            members[free] = m;
            lastZombieReplyMs[free] = 0;

            string joinedJson = Json.Write(new JsonObject()
                .Set("code", code)
                .Set("host_name", members[Proto.HostSlot].Name)
                .Set("match", match)
                .Set("dolphin_differs", m.DolphinDiffers));
            int slotGiven = m.Slot;
            int epochGiven = m.Epoch;
            effects.Add(delegate
            {
                overlay.AcceptHello(request, slotGiven, epochGiven, joinedJson);
                lock (gate) { m.Accepted = true; }
            });

            log.Online(RoomWords.Source, RoomWords.LogJoined(m.Slot));
            log.App(RoomWords.Source, LogFormat.Player(m.Slot) + " joined from " + place + ".");
            Publish(true);
            if (goSent)
            {
                // Back in the middle of a match: its start has been released already, for everybody else.
                string go = GoJson(match);
                effects.Add(delegate { overlay.SendControl(slotGiven, go); });
            }
            AddNotice(RoomWords.KindJoined, m.Slot, m.Name, Texts.Joined(m.Name), null, m.Slot);
            if (m.DolphinDiffers)
            {
                AddNotice(RoomWords.KindWarning, m.Slot, m.Name, Texts.DifferentDolphin(m.Name), null, m.Slot);
                log.Online(RoomWords.Source, LogFormat.Player(m.Slot) + " has a different Dolphin version from the host.");
            }
        }

        private void Refuse(HelloRequest request, string refuseCode, string text, string logWords, string place)
        {
            string clean = RoomWire.CleanText(text, RoomTimings.MaxRefuseTextChars);
            effects.Add(delegate { overlay.RefuseHello(request, refuseCode, clean); });
            log.App(RoomWords.Source, "Refused a join from " + place + ": " + logWords + ".");
        }

        // ---- control messages from guests ------------------------------------------------------------

        private void HandleControl(Member m, string json, long now)
        {
            if (json == null || json.Length > Proto.ControlMaxMessageBytes) return;
            JsonObject o;
            if (!Json.TryParseObject(json, out o)) return;
            m.LastControlMs = now;
            string type = o.GetString("t", "");
            switch (type)
            {
                case Msg.Stats:
                    ReadSeenAndStage(m, o);
                    m.Speed = RoomWire.Clamp(o.GetInt("speed", -1), -1, 1000);
                    ReadLinks(m, o.GetArray("links"));
                    dirty = true;
                    Publish(false);
                    break;
                case Msg.Stage:
                    ReadSeenAndStage(m, o);
                    Publish(false);
                    break;
                case Msg.Armed:
                    if (o.GetInt("match", -1) == match)
                    {
                        m.ArmedMatch = match;
                        CheckGo(now);
                    }
                    break;
                case Msg.Leave:
                    RemoveMember(m, RoomWords.KindLeft, RoomWords.WhyLeave, false);
                    break;
                default:
                    break;
            }
        }

        private void ReadSeenAndStage(Member m, JsonObject o)
        {
            // A guest cannot have seen a snapshot that does not exist yet.
            long seen = RoomWire.Clamp(o.GetLong("seen", 0), 0, rev);
            if (seen > m.SeenRev) m.SeenRev = seen;
            m.Stage = GameStageText.FromWire(o.GetString("stage", "idle"));
            m.WaitingMs = RoomWire.Clamp(o.GetLong("wait_ms", 0), 0, 3600000);
        }

        private void ReadLinks(Member m, JsonArray arr)
        {
            List<LinkReport> reports = RoomWire.LinksFromJson(arr, m.Slot);
            List<LinkReport> keep = new List<LinkReport>();
            for (int i = 0; i < reports.Count; i++)
            {
                Member target = members[reports[i].ToSlot];
                // Only about a current member, and only once the sender knows who holds that slot now:
                // a report made about the slot's previous holder must never verify the new one.
                if (target == null || m.SeenRev < target.JoinRev) continue;
                keep.Add(reports[i]);
            }
            m.Links = keep;
        }

        // ---- phases --------------------------------------------------------------------------------------

        /// <summary>The caller has checked that a start is possible. without = who is not ready, or null.</summary>
        private void StartLocked(List<string> without)
        {
            long now = clock.NowMs;
            match++;
            phase = RoomPhase.Linking;
            linkingSinceMs = now;
            notLinkedSinceMs = now;
            linkingRev = rev + 1;
            goSent = false;
            linkingWarned = false;
            linkedLogged = false;
            readySinceMs = -1;
            Publish(true);
            AddNotice(RoomWords.KindStart, -1, "", without == null ? RoomWords.MatchStarting : RoomWords.StartingWithout(without), null, -1);
            log.Online(RoomWords.Source, RoomWords.LogStarted(match));
            if (without != null)
            {
                log.Online(RoomWords.Source, RoomWords.LogMatch(match, without.Count.ToString(CultureInfo.InvariantCulture)
                    + (without.Count == 1 ? " player was" : " players were") + " not ready."));
            }
            CheckGo(now);
        }

        /// <summary>
        /// The match becomes a race when the first game reports that it is in the online session: somebody has
        /// pressed START in the game. Not when everybody is linked (they may sit on that screen for minutes),
        /// and not only when everybody is in (one whose game closed on the way would keep the race of all the
        /// others from ever counting as one). One is enough: with three players, and one of them vanishing just
        /// as START is pressed, it can take seconds until a second game gets going.
        /// </summary>
        private void FollowTheGames()
        {
            if (phase != RoomPhase.Linking || rev < linkingRev) return;
            if (!linkedLogged && EveryoneLinked())
            {
                linkedLogged = true;
                log.Online(RoomWords.Source, RoomWords.LogLinked(match));
            }
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                Member m = members[slot];
                if (m == null || m.Stage != GameStage.Racing) continue;
                if (slot != Proto.HostSlot && m.SeenRev < linkingRev) continue;
                phase = RoomPhase.Racing;
                nobodyInSinceMs = -1;
                log.Online(RoomWords.Source, RoomWords.LogRacing(match));
                return;
            }
        }

        /// <summary>
        /// No member's game has been in the online session for a while: the players quit online play in the
        /// game, or every game that was left has closed, hung or shown its communication error.
        /// </summary>
        private bool NobodyIsInTheSession(long now)
        {
            bool searching = false;
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                Member m = members[slot];
                if (m == null) continue;
                if (m.Stage >= GameStage.Linked)
                {
                    nobodyInSinceMs = -1;
                    return false;
                }
                if (m.Stage >= GameStage.AskedForAddress) searching = true;
            }
            if (nobodyInSinceMs < 0) nobodyInSinceMs = now;
            return now - nobodyInSinceMs >= (searching ? RoomTimings.MatchOverSearchingMs : RoomTimings.MatchOverMs);
        }

        private void CheckGo(long now)
        {
            if (phase == RoomPhase.Lobby || goSent) return;
            bool all = true;
            for (int slot = 1; slot < Proto.MaxPlayers; slot++)
            {
                if (members[slot] != null && members[slot].ArmedMatch != match) all = false;
            }
            if (!all && now - linkingSinceMs < Proto.ArmTimeoutMs) return;
            goSent = true;
            int m = match;
            string json = GoJson(m);
            int[] guests = GuestSlots(-1);
            effects.Add(delegate
            {
                for (int i = 0; i < guests.Length; i++) overlay.SendControl(guests[i], json);
                Action<int> handler = Go;
                if (handler != null) handler(m);
            });
            log.Online(RoomWords.Source, RoomWords.LogReleased(m));
        }

        private void EnterLobby()
        {
            phase = RoomPhase.Lobby;
            ForgetStages();
            goSent = false;
            linkingWarned = false;
            readySinceMs = -1;
        }

        /// <summary>What the games were doing no longer counts: the next snapshot changes it, and reports older than that are stale.</summary>
        private void ForgetStages()
        {
            stageFloorRev = rev + 1;
            hostHeldRev = rev + 1;
            hostReportedWhileHeld = false;
        }

        private void RemoveMember(Member m, string kind, string why, bool tellIt)
        {
            if (members[m.Slot] != m) return;
            members[m.Slot] = null;
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                Member other = members[slot];
                if (other == null) continue;
                for (int i = other.Links.Count - 1; i >= 0; i--)
                {
                    if (other.Links[i].ToSlot == m.Slot) other.Links.RemoveAt(i);
                }
            }
            // A match goes on without a player who leaves or is lost: a race always (the switches take the
            // missing console's place), linking while two are left who can still race each other.
            bool ends = phase == RoomPhase.Linking && GuestSlots(-1).Length == 0;
            bool wasInRace = phase == RoomPhase.Racing && m.Stage >= GameStage.Linked;
            int ended = match;
            if (ends) EnterLobby();

            string text;
            if (kind == RoomWords.KindLeft) text = wasInRace ? Texts.RaceGoesOnLeft(m.Name) : (ends ? RoomWords.LeftDuringMatch(m.Name) : Texts.Left(m.Name));
            else text = wasInRace ? Texts.RaceGoesOnLost(m.Name) : (ends ? Texts.BackToLobbyBecause(m.Name) : Texts.Lost(m.Name));

            if (tellIt) SendClosed(m.Slot, RoomWords.CloseDropped, Texts.Dropped);
            log.Online(RoomWords.Source, kind == RoomWords.KindLeft ? RoomWords.LogLeft(m.Slot) : RoomWords.LogLost(m.Slot, why));
            if (ends) log.Online(RoomWords.Source, RoomWords.LogBackToLobby(ended));
            Publish(true);
            AddNotice(kind, m.Slot, m.Name, text, why, -1);
        }

        private void CloseRoomLocked()
        {
            string json = Json.Write(new JsonObject()
                .Set("t", Msg.Closed)
                .Set("reason", RoomWords.CloseHostLeft)
                .Set("text", Texts.HostClosed));
            int[] guests = GuestSlots(-1);
            inRoom = false;
            for (int i = 0; i < members.Length; i++) members[i] = null;
            snapshot = null;
            racingPending = 0;
            phase = RoomPhase.Lobby;
            code = "";
            publicEndPoint = null;
            lanEndPoints = RoomWire.NoEndPoints;
            lastAnnouncement = null;
            log.Online(RoomWords.Source, "You closed the room.");
            effects.Add(delegate
            {
                for (int i = 0; i < guests.Length; i++) overlay.SendControl(guests[i], json);
                overlay.SetLanAnnouncement(null);
                overlay.LeaveSession();
                RoomClosedInfo info = new RoomClosedInfo();
                info.Reason = RoomCloseReason.YouLeft;
                info.Text = Texts.YouLeft;
                Action<RoomClosedInfo> handler = Closed;
                if (handler != null) handler(info);
            });
        }

        // ---- snapshot ----------------------------------------------------------------------------------------

        private GameStage EffectiveStage(Member m)
        {
            if (m.Slot == Proto.HostSlot)
            {
                return hostHeldRev >= 0 ? RoomWire.AtMostBooted(m.Stage) : m.Stage;
            }
            return m.SeenRev < stageFloorRev ? RoomWire.AtMostBooted(m.Stage) : m.Stage;
        }

        private RoomSnapshot BuildSnapshot()
        {
            RoomSnapshot s = new RoomSnapshot();
            s.Revision = rev;
            s.Code = code ?? "";
            s.Phase = phase;
            s.Match = match;
            s.HostSlot = Proto.HostSlot;
            s.MySlot = Proto.HostSlot;
            s.Settings = settings.Clone();
            List<RoomMember> list = new List<RoomMember>();
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                Member m = members[slot];
                if (m == null) continue;
                RoomMember rm = new RoomMember();
                rm.Slot = m.Slot;
                rm.Epoch = m.Epoch;
                rm.Name = m.Name;
                rm.Stage = EffectiveStage(m);
                rm.WaitingMs = rm.Stage == GameStage.AskedForAddress ? m.WaitingMs : 0;
                rm.GameSpeedPercent = m.Speed;
                rm.DolphinDiffers = m.DolphinDiffers;
                rm.EndPoints = EndPointsOf(m);
                rm.Links = LinksOf(m);
                list.Add(rm);
            }
            s.Members = list.ToArray();
            s.WhyNotStart = phase == RoomPhase.Lobby ? ComputeWhy(s) : null;
            return s;
        }

        private IPEndPoint[] EndPointsOf(Member m)
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            if (m.Slot == Proto.HostSlot)
            {
                if (publicEndPoint != null) list.Add(publicEndPoint);
                for (int i = 0; i < lanEndPoints.Length; i++)
                {
                    if (!RoomWire.Contains(list, lanEndPoints[i])) list.Add(lanEndPoints[i]);
                }
            }
            else
            {
                IPEndPoint seen = ObservedOf(m);
                if (seen != null && seen.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) list.Add(seen);
                for (int i = 0; i < m.Lan.Length; i++)
                {
                    if (!RoomWire.Contains(list, m.Lan[i])) list.Add(m.Lan[i]);
                }
            }
            return list.ToArray();
        }

        /// <summary>
        /// Where a guest's datagrams come from: the overlay's current view when it has one (it follows a
        /// router that changes the port), else the address of the HELLO. The very first snapshot that lists
        /// a newcomer is built before the overlay has its session, so without the second part the other
        /// guests would get that member with no internet endpoint at all.
        /// </summary>
        private IPEndPoint ObservedOf(Member m)
        {
            if (!m.Accepted) return m.Observed;
            IPEndPoint seen = overlay.GetObservedEndPoint(m.Slot);
            if (seen != null)
            {
                m.Observed = seen;
                return seen;
            }
            return m.Observed;
        }

        private LinkReport[] LinksOf(Member m)
        {
            List<LinkReport> list = new List<LinkReport>();
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                Member other = members[slot];
                if (other == null || other == m) continue;
                if (m.Slot == Proto.HostSlot)
                {
                    list.Add(RoomWire.ToReport(slot, overlay.GetLinkStats(slot)));
                    continue;
                }
                LinkReport found = null;
                for (int i = 0; i < m.Links.Count; i++)
                {
                    if (m.Links[i].ToSlot == slot) { found = m.Links[i]; break; }
                }
                if (found == null)
                {
                    found = new LinkReport();
                    found.ToSlot = slot;
                    found.Path = LinkPath.None;
                }
                list.Add(found);
            }
            return list.ToArray();
        }

        /// <summary>Notes when somebody gets ready or stops being ready, joins or leaves.</summary>
        private void WatchReadySet(RoomSnapshot s, long now)
        {
            long set = joinCounter;
            for (int i = 0; i < s.Members.Length; i++)
            {
                set += 1L << (20 + s.Members[i].Slot);
                if (s.Members[i].Stage >= GameStage.AskedForAddress) set += 1L << (30 + s.Members[i].Slot);
            }
            if (set == readySet) return;
            readySet = set;
            readySetSinceMs = now;
        }

        /// <summary>
        /// The host may start although somebody is not ready - away, or stuck at the title screen - once the
        /// host and at least one more are, are all connected with each other, and nothing has moved for a while.
        /// Returns who is missing, or null when a start is not possible this way. The snapshot goes on naming
        /// the missing player, and auto start never does this: leaving somebody behind is the host's decision.
        /// </summary>
        private List<string> StartableWithout(RoomSnapshot s, long now)
        {
            if (phase != RoomPhase.Lobby || s.Settings.Barrier == BarrierMode.Off) return null;
            WatchReadySet(s, now);
            if (now - readySetSinceMs < RoomTimings.StartWithoutAfterMs) return null;
            List<RoomMember> ready = new List<RoomMember>();
            List<string> missing = new List<string>();
            for (int i = 0; i < s.Members.Length; i++)
            {
                RoomMember m = s.Members[i];
                if (m.Stage < GameStage.AskedForAddress) missing.Add(m.Name);
                else if (s.Settings.RequireSameDolphin && m.DolphinDiffers) return null;
                else ready.Add(m);
            }
            if (missing.Count == 0 || ready.Count < 2 || ready[0].Slot != Proto.HostSlot) return null;
            for (int i = 0; i < ready.Count; i++)
            {
                for (int k = i + 1; k < ready.Count; k++)
                {
                    if (!s.PairVerified(ready[i].Slot, ready[k].Slot)) return null;
                }
            }
            return missing;
        }

        /// <summary>CONTRACTS.md 7.6: the first rule that applies. The one source of the Start gate and its text.</summary>
        private string ComputeWhy(RoomSnapshot s)
        {
            if (phase != RoomPhase.Lobby) return Texts.MatchRunning;
            if (s.Members.Length < 2) return Texts.WaitingForFriend;
            for (int i = 0; i < s.Members.Length; i++)
            {
                for (int j = i + 1; j < s.Members.Length; j++)
                {
                    if (!s.PairVerified(s.Members[i].Slot, s.Members[j].Slot))
                    {
                        return Texts.StillConnecting(s.Members[i].Name, s.Members[j].Name);
                    }
                }
            }
            if (s.Settings.Barrier != BarrierMode.Off)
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
            if (s.Settings.RequireSameDolphin)
            {
                for (int i = 0; i < s.Members.Length; i++)
                {
                    if (s.Members[i].DolphinDiffers) return Texts.DifferentDolphin(s.Members[i].Name);
                }
            }
            return null;
        }

        /// <summary>
        /// Sends a new snapshot if something changed: at once for anything but numbers, at most once a
        /// second for numbers alone, and every few seconds regardless (heartbeat). force = always.
        /// While people race, numbers alone go only with the heartbeat, and no snapshot leaves for all
        /// guests at the same moment (SendNextRacingSnapshot).
        /// </summary>
        private void Publish(bool force)
        {
            if (!inRoom) return;
            long now = clock.NowMs;
            dirty = false;
            FollowTheGames();

            RoomSnapshot s = BuildSnapshot();
            WatchReadySet(s, now);
            string structure;
            string numbers;
            Signatures(s, out structure, out numbers);
            bool racing = phase == RoomPhase.Racing;
            bool matters = force || snapshot == null || !string.Equals(structure, lastStructure, StringComparison.Ordinal);
            bool send = matters
                || (!string.Equals(numbers, lastNumbers, StringComparison.Ordinal)
                    && now - lastPublishMs >= (racing ? RoomTimings.SnapshotRacingMs : Proto.SnapshotMinIntervalMs))
                || now - lastPublishMs >= (racing ? RoomTimings.SnapshotRacingMs : RoomTimings.SnapshotKeepaliveMs);
            if (!send) return;

            rev++;
            s.Revision = rev;
            snapshot = s;
            lastStructure = structure;
            lastNumbers = numbers;
            lastPublishMs = now;
            bool matchChanged = lastPublishedMatch != match;
            lastPublishedMatch = match;

            string json = Json.Write(s.ToJson());
            if (Encoding.UTF8.GetByteCount(json) > Proto.ControlMaxMessageBytes)
            {
                log.App(RoomWords.Source, "The room snapshot is too large to send.");
            }
            List<PeerInfo> peers = new List<PeerInfo>();
            for (int i = 0; i < s.Members.Length; i++)
            {
                if (s.Members[i].Slot == Proto.HostSlot) continue;
                PeerInfo p = new PeerInfo();
                p.Slot = s.Members[i].Slot;
                p.Epoch = s.Members[i].Epoch;
                p.EndPoints = s.Members[i].EndPoints;
                peers.Add(p);
            }
            PeerInfo[] peerArray = peers.ToArray();
            racingPending = 0;
            if (racing)
            {
                racingJson = json;
                racingGapMs = matters ? RoomTimings.SnapshotSpreadUrgentMs : RoomTimings.SnapshotSpreadMs;
                for (int i = 0; i < peerArray.Length; i++) racingPending |= 1 << peerArray[i].Slot;
            }
            int m = match;
            long thisRev = rev;
            string announcement = AnnouncementJson(s);
            bool announce = !string.Equals(announcement, lastAnnouncement, StringComparison.Ordinal);
            lastAnnouncement = announcement;

            effects.Add(delegate
            {
                Action<RoomSnapshot> handler = SnapshotChanged;
                if (handler != null) handler(s);
                HostLobbyDelivered(thisRev);
                overlay.SetPeers(peerArray);
                if (matchChanged) overlay.SetMatch(m);
                if (!racing) for (int i = 0; i < peerArray.Length; i++) overlay.SendControl(peerArray[i].Slot, json);
                if (announce) overlay.SetLanAnnouncement(announcement);
            });
        }

        /// <summary>
        /// While people race: the newest snapshot to the next guest that does not have it yet, then a pause.
        /// The guests take turns across snapshots, so nobody is left out when a newer one replaces this one.
        /// </summary>
        private void SendNextRacingSnapshot(long now)
        {
            if (racingPending == 0 || now - racingLastMs < racingGapMs) return;
            for (int i = 1; i <= Proto.MaxPlayers; i++)
            {
                int slot = (racingLastSlot + i) % Proto.MaxPlayers;
                if ((racingPending & (1 << slot)) == 0) continue;
                racingPending &= ~(1 << slot);
                racingLastSlot = slot;
                racingLastMs = now;
                string json = racingJson;
                effects.Add(delegate { overlay.SendControl(slot, json); });
                return;
            }
        }

        /// <summary>The app has been handed the lobby snapshot (and has re-armed its barrier): the host's stage reports count again.</summary>
        private void HostLobbyDelivered(long deliveredRev)
        {
            lock (gate)
            {
                if (hostHeldRev < 0 || deliveredRev < hostHeldRev) return;
                hostHeldRev = -1;
                Member me = members[Proto.HostSlot];
                // Nothing reported since the return to the lobby: what we have is from the old match.
                if (me != null && !hostReportedWhileHeld) me.Stage = RoomWire.AtMostBooted(me.Stage);
                hostReportedWhileHeld = false;
                dirty = true;
            }
        }

        private bool EveryoneLinked()
        {
            for (int slot = 0; slot < Proto.MaxPlayers; slot++)
            {
                Member m = members[slot];
                if (m == null) continue;
                if (m.Stage < GameStage.Linked) return false;
                if (slot != Proto.HostSlot && m.SeenRev < linkingRev) return false;
            }
            return true;
        }

        private static void Signatures(RoomSnapshot s, out string structure, out string numbers)
        {
            StringBuilder a = new StringBuilder(256);
            StringBuilder b = new StringBuilder(128);
            a.Append((int)s.Phase).Append('|').Append(s.Match).Append('|').Append(s.Code).Append('|');
            a.Append(Json.Write(s.Settings.ToJson())).Append('|').Append(s.WhyNotStart ?? "\u0001").Append('|');
            for (int i = 0; i < s.Members.Length; i++)
            {
                RoomMember m = s.Members[i];
                a.Append(m.Slot).Append(',').Append(m.Epoch).Append(',').Append(m.Name).Append('\u0002');
                a.Append((int)m.Stage).Append(',').Append(m.DolphinDiffers ? '1' : '0').Append(',');
                for (int k = 0; k < m.EndPoints.Length; k++) a.Append(EndPointText.ToWire(m.EndPoints[k])).Append(' ');
                b.Append(m.WaitingMs).Append(',').Append(m.GameSpeedPercent).Append(';');
                for (int k = 0; k < m.Links.Length; k++)
                {
                    LinkReport r = m.Links[k];
                    a.Append(r.ToSlot).Append(':').Append((int)r.Path).Append(' ');
                    b.Append(r.RttMs).Append(',').Append(r.JitterMs).Append(',').Append(r.LossPercent).Append(' ');
                }
                a.Append('|');
                b.Append('|');
            }
            structure = a.ToString();
            numbers = b.ToString();
        }

        private string AnnouncementJson(RoomSnapshot s)
        {
            IPEndPoint local = overlay.LocalEndPoint;
            return Json.Write(new JsonObject()
                .Set("name", members[Proto.HostSlot] == null ? "" : members[Proto.HostSlot].Name)
                .Set("players", s.Members.Length)
                .Set("max", Proto.MaxPlayers)
                .Set("phase", RoomPhaseText.ToWire(s.Phase))
                .Set("bits", roomBits)
                .Set("port", local == null ? Proto.OverlayPortFirst : local.Port)
                .Set("proto", build == null ? Proto.ProtocolVersion : build.Protocol)
                .Set("patch", build == null ? "" : build.PatchVersion)
                .Set("dol", build == null ? "" : build.DolSha1));
        }

        // ---- small helpers -----------------------------------------------------------------------------------

        private static string GoJson(int match)
        {
            return Json.Write(new JsonObject().Set("t", Msg.Go).Set("match", match));
        }

        /// <summary>Queues a notice for everyone in the room (except one slot, if given) and for this app.</summary>
        private void AddNotice(string kind, int slot, string name, string text, string why, int exceptSlot)
        {
            RoomNotice n = new RoomNotice();
            n.Kind = kind;
            n.Slot = slot;
            n.Name = name ?? "";
            n.Text = RoomWire.CleanText(text, RoomTimings.MaxNoticeTextChars);
            n.Match = match;
            string json = RoomWire.NoticeJson(n, why);
            int[] guests = GuestSlots(exceptSlot);
            effects.Add(delegate
            {
                for (int i = 0; i < guests.Length; i++) overlay.SendControl(guests[i], json);
                Action<RoomNotice> handler = Notice;
                if (handler != null) handler(n);
            });
        }

        private void SendClosed(int slot, string reason, string text)
        {
            string json = Json.Write(new JsonObject().Set("t", Msg.Closed).Set("reason", reason).Set("text", text));
            effects.Add(delegate { overlay.SendControl(slot, json); });
        }

        private int[] GuestSlots(int exceptSlot)
        {
            List<int> list = new List<int>();
            for (int slot = 1; slot < Proto.MaxPlayers; slot++)
            {
                if (members[slot] != null && slot != exceptSlot) list.Add(slot);
            }
            return list.ToArray();
        }

        private static RoomSettings Sanitize(RoomSettings s)
        {
            RoomSettings copy = s.Clone();
            copy.InputDelayFrames = RoomWire.Clamp(copy.InputDelayFrames, Proto.MinInputDelay, Proto.MaxInputDelay);
            if (copy.Barrier != BarrierMode.HoldFrames && copy.Barrier != BarrierMode.Off) copy.Barrier = BarrierMode.HoldDhcp;
            return copy;
        }
    }
}
