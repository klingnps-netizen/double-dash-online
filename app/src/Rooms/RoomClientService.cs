using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.Rooms
{
    /// <summary>
    /// The room client, run inside a guest's app (CONTRACTS.md section 7). Talks only to the host
    /// (slot 0) over the overlay's control channel. Same threading rules as RoomHostService.
    /// The host object and this object share one overlay, so this object ignores overlay events
    /// unless it is joining or in a room.
    /// </summary>
    public sealed class RoomClientService : IRoomClient
    {
        private enum State { Idle = 0, Searching = 1, Joining = 2, InRoom = 3 }

        private readonly IOverlay overlay;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly object gate = new object();
        private readonly EffectQueue effects;
        private bool disposed;

        // ---- all under gate -----------------------------------------------------------------------
        private State state;
        /// <summary>Goes up on every join and every close, so a late effect of an old room cannot touch a new one.</summary>
        private int session;
        private JoinTarget target;
        private string helloJson;
        private int myProtocol = Proto.ProtocolVersion;
        private string myName = Proto.DefaultPlayerName;
        private long searchStartMs;
        private readonly List<IPEndPoint> found = new List<IPEndPoint>();
        private long joinStartMs;
        private bool strayJoinPossible;
        /// <summary>
        /// CancelJoin calls of ours whose "cancelled" answer from the overlay may still be on its way. Such
        /// an answer must not end a NEW join that was started right after the cancel.
        /// </summary>
        private int cancelEchoes;
        private long cancelEchoUntilMs;

        private int mySlot = -1;
        private int myEpoch;
        private RoomSnapshot snapshot;
        /// <summary>The newest snapshot the overlay has been told about (SetPeers done). Stats speak about this one.</summary>
        private RoomSnapshot applied;
        private long latestRev;
        private bool gotSnapshot;
        private int currentMatch;
        private int goMatch = -1;
        /// <summary>The match in which everybody has been linked at the same time (logged once).</summary>
        private int linkedMatch = -1;

        private GameStage localStage;
        private long localWaitMs;
        private int localSpeed = -1;
        /// <summary>Back in the lobby: my stage counts as at most "booted" until the app has been handed that snapshot.</summary>
        private long heldRev = -1;
        private bool reportedWhileHeld;

        private long joinedAtMs;
        private long lastHostMs;
        private long lastStatsMs;
        private bool statsDue;

        /// <summary>
        /// Random name of this run of the app plus a counter of its join attempts. Both go in the hello, so
        /// the host can tell an old attempt that arrives late from a new one. Not a player identity: a new
        /// one is made every time the app starts.
        /// </summary>
        private readonly string runId;
        private int attempt;

        public event Action<RoomSnapshot> SnapshotChanged;
        public event Action<RoomNotice> Notice;
        public event Action<int> Go;
        public event Action<RoomClosedInfo> Closed;
        public event Action<JoinFinished> JoinCompleted;

        public RoomClientService(IOverlay overlay, IClock clock, ILog log)
        {
            if (overlay == null) throw new ArgumentNullException("overlay");
            if (clock == null) throw new ArgumentNullException("clock");
            this.overlay = overlay;
            this.clock = clock;
            this.log = log ?? NullLog.Instance;
            effects = new EffectQueue(gate, this.log);
            byte[] random = new byte[8];
            using (System.Security.Cryptography.RandomNumberGenerator rng = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                rng.GetBytes(random);
            }
            StringBuilder hex = new StringBuilder();
            for (int i = 0; i < random.Length; i++) hex.Append(random[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            runId = hex.ToString();
            overlay.JoinCompleted += OnJoinCompleted;
            overlay.ControlReceived += OnControl;
            overlay.PeerLost += OnPeerLost;
            overlay.PathChanged += OnPathChanged;
            overlay.LanRoomFound += OnLanRoom;
        }

        // ---- IRoomSession ----------------------------------------------------------------------------

        public bool InRoom { get { lock (gate) { return state == State.InRoom; } } }
        public bool IsHost { get { return false; } }
        public int MySlot { get { lock (gate) { return state == State.InRoom ? mySlot : -1; } } }
        public RoomSnapshot Snapshot { get { lock (gate) { return state == State.InRoom ? snapshot : null; } } }
        public bool IsJoining { get { lock (gate) { return state == State.Searching || state == State.Joining; } } }

        public void Join(JoinRequest request)
        {
            if (request == null) throw new ArgumentNullException("request");
            if (request.Target == null) throw new ArgumentException("The join request has no target.");
            if (request.Target.RoomBits < 0 || request.Target.RoomBits > 0xFFF) throw new ArgumentException("The join request's room bits are out of range.");
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("RoomClientService");
                if (state != State.Idle) throw new InvalidOperationException("Already in a room or joining.");
                if (!overlay.IsOpen) throw new InvalidOperationException("The network is not open yet.");
                if (overlay.MySlot >= 0) throw new InvalidOperationException("Already in a room.");

                BuildFingerprint b = request.Build ?? new BuildFingerprint();
                myProtocol = b.Protocol;
                myName = NameRules.Clean(request.PlayerName);
                helloJson = BuildHello(b, myName, request.LanEndPoints, runId, attempt + 1);
                attempt++;

                JoinTarget t = new JoinTarget();
                t.RoomBits = request.Target.RoomBits;
                t.EndPoints = CleanEndPoints(request.Target.EndPoints, 8);
                target = t;
                found.Clear();
                strayJoinPossible = false;
                session++;
                long now = clock.NowMs;
                log.Online(RoomWords.Source, "Joining a room.");
                if (JoinCodes.HasHomeNetworkEndPoint(t))
                {
                    // An invite (or a room picked from the home-network list): no need to search.
                    BeginJoinLocked(t, now);
                }
                else
                {
                    // A room code: the host may be behind the same router, where its internet address
                    // does not work. Ask the home network first (CONTRACTS.md 2.5).
                    state = State.Searching;
                    searchStartMs = now;
                    effects.Add(delegate { overlay.BeginLanSearch(); });
                }
            }
            effects.Run();
        }

        public void CancelJoin()
        {
            lock (gate)
            {
                CancelLocked();
            }
            effects.Run();
        }

        public void ReportLocalStage(GameStage stage, long waitingMs)
        {
            lock (gate)
            {
                long wait = RoomWire.Clamp(waitingMs, 0, 3600000);
                bool changed = localStage != stage;
                localStage = stage;
                localWaitMs = wait;
                if (heldRev >= 0) reportedWhileHeld = true;
                if (state == State.InRoom && changed)
                {
                    string json = Json.Write(new JsonObject()
                        .Set("t", Msg.Stage)
                        .Set("seen", applied == null ? 0 : applied.Revision)
                        .Set("stage", GameStageText.ToWire(EffectiveStage()))
                        .Set("wait_ms", EffectiveStage() == GameStage.AskedForAddress ? localWaitMs : 0));
                    effects.Add(delegate { overlay.SendControl(Proto.HostSlot, json); });
                }
            }
            effects.Run();
        }

        public void ReportLocalGameSpeed(int percent)
        {
            lock (gate)
            {
                localSpeed = RoomWire.Clamp(percent, -1, 1000);
            }
        }

        public void Leave()
        {
            lock (gate)
            {
                if (state == State.InRoom) CloseLocked(RoomCloseReason.YouLeft, true);
                else CancelLocked();
            }
            effects.Run();
        }

        public void Tick()
        {
            lock (gate)
            {
                if (disposed) return;
                long now = clock.NowMs;
                switch (state)
                {
                    case State.Searching:
                        if (now - searchStartMs >= RoomTimings.CodeLanSearchMs) FinishSearch(now);
                        break;
                    case State.Joining:
                        if (now - joinStartMs >= RoomTimings.JoinBackstopMs)
                        {
                            // The overlay should have told us after JoinTimeoutMs. It did not.
                            state = State.Idle;
                            strayJoinPossible = true;
                            cancelEchoes++;
                            cancelEchoUntilMs = now + RoomTimings.CancelEchoMs;
                            effects.Add(delegate { overlay.CancelJoin(); });
                            FailJoin(RoomWords.CodeNoAnswer, Texts.NoAnswer);
                        }
                        break;
                    case State.InRoom:
                        if (!gotSnapshot && now - joinedAtMs >= RoomTimings.FirstSnapshotTimeoutMs)
                        {
                            CloseLocked(RoomCloseReason.HostLost, false);
                        }
                        else if (now - lastHostMs >= RoomTimings.HostQuietMs)
                        {
                            CloseLocked(RoomCloseReason.HostLost, false);
                        }
                        else if (now - lastStatsMs >= Proto.StatsIntervalMs
                            || (statsDue && now - lastStatsMs >= RoomTimings.StatsMinGapMs))
                        {
                            SendStats(now);
                        }
                        break;
                    default:
                        break;
                }
            }
            effects.Run();
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                if (state == State.InRoom) CloseLocked(RoomCloseReason.YouLeft, true);
                else CancelLocked();
                disposed = true;
            }
            effects.Run();
            overlay.JoinCompleted -= OnJoinCompleted;
            overlay.ControlReceived -= OnControl;
            overlay.PeerLost -= OnPeerLost;
            overlay.PathChanged -= OnPathChanged;
            overlay.LanRoomFound -= OnLanRoom;
        }

        // ---- joining -------------------------------------------------------------------------------------

        private static string BuildHello(BuildFingerprint b, string name, IPEndPoint[] lan, string run, int attemptNumber)
        {
            BuildFingerprint capped = new BuildFingerprint();
            capped.Protocol = b.Protocol;
            capped.AppVersion = Cap(b.AppVersion, 32);
            capped.Game = Cap(b.Game, 16);
            capped.Rev = b.Rev;
            capped.PatchVersion = Cap(b.PatchVersion, 48);
            capped.DolSha1 = Cap(b.DolSha1, 64);
            capped.DolphinSha1 = Cap(b.DolphinSha1, 64);
            capped.DolphinVersion = Cap(b.DolphinVersion, 48);
            JsonArray lanArray = new JsonArray();
            IPEndPoint[] cleanLan = RoomWire.CleanLan(lan);
            for (int i = 0; i < cleanLan.Length; i++) lanArray.Add(EndPointText.ToWire(cleanLan[i]));
            string json = Json.Write(new JsonObject()
                .Set("proto", capped.Protocol)
                .Set("app", capped.AppVersion)
                .Set("name", name)
                .Set("build", capped.BuildToJson())
                .Set("dolphin", capped.DolphinToJson())
                .Set("lan", lanArray)
                .Set("run", run)
                .Set("try", attemptNumber));
            if (Encoding.UTF8.GetByteCount(json) > Proto.MaxHelloJsonBytes)
            {
                throw new ArgumentException("The join request does not fit in a hello message.");
            }
            return json;
        }

        private static string Cap(string text, int max)
        {
            if (text == null) return "";
            return text.Length <= max ? text : text.Substring(0, max);
        }

        /// <summary>IPv4, a real port, internet or home-network addresses only, no repeats.</summary>
        private static IPEndPoint[] CleanEndPoints(IPEndPoint[] endPoints, int max)
        {
            List<IPEndPoint> list = new List<IPEndPoint>();
            if (endPoints == null) return RoomWire.NoEndPoints;
            for (int i = 0; i < endPoints.Length && list.Count < max; i++)
            {
                IPEndPoint ep = endPoints[i];
                if (ep == null || ep.Port < 1 || ep.Port > 65535) continue;
                if (!JoinCodes.IsInternetAddress(ep.Address) && !JoinCodes.IsHomeNetworkAddress(ep.Address)) continue;
                if (!RoomWire.Contains(list, ep)) list.Add(ep);
            }
            return list.ToArray();
        }

        private void BeginJoinLocked(JoinTarget t, long now)
        {
            state = State.Joining;
            joinStartMs = now;
            string hello = helloJson;
            effects.Add(delegate { overlay.BeginJoin(t, hello); });
        }

        private void FinishSearch(long now)
        {
            List<IPEndPoint> all = new List<IPEndPoint>(found);
            for (int i = 0; i < target.EndPoints.Length; i++)
            {
                if (!RoomWire.Contains(all, target.EndPoints[i])) all.Add(target.EndPoints[i]);
            }
            if (all.Count == 0)
            {
                state = State.Idle;
                FailJoin(RoomWords.CodeNoAnswer, Texts.HomeNetworkOnlyCode);
                return;
            }
            JoinTarget t = new JoinTarget();
            t.RoomBits = target.RoomBits;
            t.EndPoints = all.ToArray();
            BeginJoinLocked(t, now);
        }

        private void CancelLocked()
        {
            if (state == State.Searching)
            {
                state = State.Idle;
                FailJoin(RoomWords.CodeCancelled, RoomWords.Cancelled);
            }
            else if (state == State.Joining)
            {
                state = State.Idle;
                strayJoinPossible = true;
                cancelEchoes++;
                cancelEchoUntilMs = clock.NowMs + RoomTimings.CancelEchoMs;
                effects.Add(delegate { overlay.CancelJoin(); });
                FailJoin(RoomWords.CodeCancelled, RoomWords.Cancelled);
            }
        }

        private void FailJoin(string failCode, string text)
        {
            JoinFinished f = new JoinFinished();
            f.Joined = false;
            f.Code = failCode;
            f.Text = text;
            f.Slot = -1;
            session++;
            log.Online(RoomWords.Source, "Could not join the room (" + failCode + ").");
            effects.Add(delegate
            {
                Action<JoinFinished> handler = JoinCompleted;
                if (handler != null) handler(f);
            });
        }

        private void OnLanRoom(LanRoom room)
        {
            if (room == null) return;
            lock (gate)
            {
                if (state != State.Searching || disposed) return;
                if (room.From == null || !JoinCodes.IsHomeNetworkAddress(room.From.Address)) return;
                if (room.Json == null || room.Json.Length > 2048) return;
                JsonObject o;
                if (!Json.TryParseObject(room.Json, out o)) return;
                if (o.GetInt("bits", -1) != target.RoomBits) return;
                int port = o.GetInt("port", Proto.OverlayPortFirst);
                if (port < 1 || port > 65535) return;
                IPEndPoint ep = new IPEndPoint(room.From.Address, port);
                if (!RoomWire.Contains(found, ep)) found.Add(ep);
                // Found it at home: no reason to wait out the rest of the search.
                FinishSearch(clock.NowMs);
            }
            effects.Run();
        }

        private void OnJoinCompleted(JoinResult result)
        {
            if (result == null) return;
            lock (gate)
            {
                if (disposed) return;
                if (result.Outcome == JoinOutcome.Cancelled && cancelEchoes > 0)
                {
                    // The overlay confirming a cancel we already told the app about.
                    bool fresh = clock.NowMs <= cancelEchoUntilMs;
                    if (fresh) cancelEchoes--;
                    else cancelEchoes = 0;
                    if (fresh) return;
                }
                if (state != State.Joining)
                {
                    // Not ours to act on - unless it is the join we cancelled, completing anyway.
                    if (strayJoinPossible)
                    {
                        strayJoinPossible = false;
                        if (result.Outcome == JoinOutcome.Joined && state == State.Idle)
                        {
                            effects.Add(delegate { if (overlay.MySlot > Proto.HostSlot) overlay.LeaveSession(); });
                        }
                    }
                }
                else
                {
                    HandleJoinResult(result, clock.NowMs);
                }
            }
            effects.Run();
        }

        private void HandleJoinResult(JoinResult result, long now)
        {
            switch (result.Outcome)
            {
                case JoinOutcome.Joined:
                    if (result.Slot <= Proto.HostSlot || result.Slot >= Proto.MaxPlayers)
                    {
                        state = State.Idle;
                        effects.Add(delegate { overlay.LeaveSession(); });
                        FailJoin(RoomWords.CodeNoAnswer, Texts.NoAnswer);
                        return;
                    }
                    EnterRoom(result, now);
                    return;
                case JoinOutcome.Refused:
                    state = State.Idle;
                    string refuse = RoomWire.CleanToken(result.RefuseCode, 16).ToLowerInvariant();
                    if (refuse.Length == 0) refuse = "refused";
                    FailJoin(refuse, VersionGate.GuestText(refuse, result.RefuseText, result.HostProtocol, myProtocol));
                    return;
                case JoinOutcome.Cancelled:
                    state = State.Idle;
                    FailJoin(RoomWords.CodeCancelled, RoomWords.Cancelled);
                    return;
                default:
                    state = State.Idle;
                    FailJoin(RoomWords.CodeNoAnswer, Texts.NoAnswer);
                    return;
            }
        }

        private void EnterRoom(JoinResult result, long now)
        {
            state = State.InRoom;
            session++;
            int mySession = session;
            mySlot = result.Slot;
            myEpoch = result.Epoch;

            JsonObject joined = null;
            if (result.JoinedJson != null && result.JoinedJson.Length <= 4096) Json.TryParseObject(result.JoinedJson, out joined);
            if (joined == null) joined = new JsonObject();
            string roomCode = RoomCode.Format(joined.GetString("code", ""));
            if (RoomCode.Normalize(roomCode).Length != RoomCode.Length) roomCode = "";
            string hostName = NameRules.Clean(joined.GetString("host_name", null));
            int matchNow = RoomWire.Clamp(joined.GetInt("match", 0), 0, int.MaxValue);
            bool differs = joined.GetBool("dolphin_differs", false);

            // Until the first real snapshot arrives: the host and me, revision 0.
            RoomSnapshot s = new RoomSnapshot();
            s.Revision = 0;
            s.Code = roomCode;
            s.Phase = RoomPhase.Lobby;
            s.Match = matchNow;
            s.MySlot = mySlot;
            RoomMember host = new RoomMember();
            host.Slot = Proto.HostSlot;
            host.Epoch = result.HostEpoch;
            host.Name = hostName;
            RoomMember me = new RoomMember();
            me.Slot = mySlot;
            me.Epoch = myEpoch;
            me.Name = myName;
            me.DolphinDiffers = differs;
            me.Stage = localStage;
            s.Members = new RoomMember[] { host, me };
            s.WhyNotStart = Texts.StillConnecting(hostName, myName);

            snapshot = s;
            applied = null;
            latestRev = 0;
            gotSnapshot = false;
            currentMatch = matchNow;
            goMatch = -1;
            linkedMatch = -1;
            heldRev = -1;
            reportedWhileHeld = false;
            joinedAtMs = now;
            lastHostMs = now;
            lastStatsMs = now - Proto.StatsIntervalMs;
            statsDue = true;

            JoinFinished f = new JoinFinished();
            f.Joined = true;
            f.Slot = mySlot;
            PeerInfo hostPeer = new PeerInfo();
            hostPeer.Slot = Proto.HostSlot;
            hostPeer.Epoch = result.HostEpoch;
            PeerInfo[] peers = new PeerInfo[] { hostPeer };
            RoomNotice warning = null;
            if (differs)
            {
                warning = new RoomNotice();
                warning.Kind = RoomWords.KindWarning;
                warning.Slot = mySlot;
                warning.Name = myName;
                warning.Text = RoomWords.YourDolphinDiffers;
                warning.Match = matchNow;
            }
            log.Online(RoomWords.Source, "Joined the room as " + LogFormat.Player(mySlot) + ".");
            if (differs) log.Online(RoomWords.Source, LogFormat.Player(mySlot) + " has a different Dolphin version from the host.");

            effects.Add(delegate
            {
                Action<JoinFinished> joinHandler = JoinCompleted;
                if (joinHandler != null) joinHandler(f);
                Action<RoomSnapshot> snapHandler = SnapshotChanged;
                if (snapHandler != null) snapHandler(s);
                overlay.SetPeers(peers);
                overlay.SetMatch(matchNow);
                MarkApplied(s, mySession);
                if (warning != null)
                {
                    Action<RoomNotice> noticeHandler = Notice;
                    if (noticeHandler != null) noticeHandler(warning);
                }
            });
        }

        // ---- messages from the host ------------------------------------------------------------------------

        private void OnControl(int fromSlot, string json)
        {
            lock (gate)
            {
                if (state != State.InRoom || disposed || fromSlot != Proto.HostSlot) return;
                if (json == null || json.Length > Proto.ControlMaxMessageBytes) return;
                JsonObject o;
                if (!Json.TryParseObject(json, out o)) return;
                lastHostMs = clock.NowMs;
                switch (o.GetString("t", ""))
                {
                    case Msg.Room: HandleRoom(o); break;
                    case Msg.Go: HandleGo(o); break;
                    case Msg.Notice: HandleNotice(o); break;
                    case Msg.Closed:
                        CloseLocked(o.GetString("reason", "") == RoomWords.CloseDropped ? RoomCloseReason.Dropped : RoomCloseReason.HostClosed, false);
                        break;
                    default: break;
                }
            }
            effects.Run();
        }

        private void HandleRoom(JsonObject o)
        {
            RoomSnapshot s = RoomSnapshot.FromJson(o, mySlot);
            if (s == null || s.Revision <= latestRev) return;
            if (s.Find(Proto.HostSlot) == null) return;
            RoomMember me = s.Find(mySlot);
            if (me == null || me.Epoch != myEpoch)
            {
                // The room goes on without me: the host has dropped this player.
                CloseLocked(RoomCloseReason.Dropped, false);
                return;
            }
            RoomSnapshot previous = snapshot;
            bool first = !gotSnapshot;
            gotSnapshot = true;
            latestRev = s.Revision;
            snapshot = s;
            bool matchChanged = s.Match != currentMatch;
            currentMatch = s.Match;
            RoomPhase before = first || previous == null ? RoomPhase.Lobby : previous.Phase;
            bool newDelay = previous != null && previous.Settings.InputDelayFrames != s.Settings.InputDelayFrames;
            if (s.Phase == RoomPhase.Lobby && (before != RoomPhase.Lobby || newDelay))
            {
                heldRev = s.Revision;
                reportedWhileHeld = false;
            }
            LogChanges(previous, s, first, before);

            List<PeerInfo> peers = new List<PeerInfo>();
            for (int i = 0; i < s.Members.Length; i++)
            {
                RoomMember m = s.Members[i];
                if (m.Slot == mySlot) continue;
                PeerInfo p = new PeerInfo();
                p.Slot = m.Slot;
                p.Epoch = m.Epoch;
                // The host is already connected (the join proved that path); for the others, where to try.
                p.EndPoints = m.Slot == Proto.HostSlot ? RoomWire.NoEndPoints : CleanEndPoints(m.EndPoints, 6);
                peers.Add(p);
            }
            PeerInfo[] peerArray = peers.ToArray();
            int matchNow = s.Match;
            int mySession = session;
            string armed = matchChanged ? Json.Write(new JsonObject().Set("t", Msg.Armed).Set("match", matchNow)) : null;

            effects.Add(delegate
            {
                Action<RoomSnapshot> handler = SnapshotChanged;
                if (handler != null) handler(s);
                overlay.SetPeers(peerArray);
                if (armed != null)
                {
                    overlay.SetMatch(matchNow);
                    overlay.SendControl(Proto.HostSlot, armed);
                }
                MarkApplied(s, mySession);
            });
        }

        /// <summary>The overlay now knows this snapshot's members; my stats may speak about it.</summary>
        private void MarkApplied(RoomSnapshot s, int forSession)
        {
            lock (gate)
            {
                if (state != State.InRoom || session != forSession) return;
                if (applied == null || s.Revision >= applied.Revision) applied = s;
                if (heldRev >= 0 && s.Revision >= heldRev)
                {
                    heldRev = -1;
                    // Nothing reported since the lobby snapshot: what we have is from the old match.
                    if (!reportedWhileHeld) localStage = RoomWire.AtMostBooted(localStage);
                    reportedWhileHeld = false;
                }
                statsDue = true;
            }
        }

        private void HandleGo(JsonObject o)
        {
            int m = o.GetInt("match", -1);
            if (!gotSnapshot || snapshot == null) return;
            if (m != snapshot.Match || snapshot.Phase == RoomPhase.Lobby || goMatch == m) return;
            goMatch = m;
            log.Online(RoomWords.Source, RoomWords.LogReleased(m));
            effects.Add(delegate
            {
                Action<int> handler = Go;
                if (handler != null) handler(m);
            });
        }

        private void HandleNotice(JsonObject o)
        {
            RoomNotice n = new RoomNotice();
            n.Kind = RoomWire.CleanToken(o.GetString("kind", ""), 16).ToLowerInvariant();
            int slot = o.GetInt("slot", -1);
            n.Slot = SlotAddress.IsValidSlot(slot) ? slot : -1;
            string rawName = o.GetString("name", "");
            n.Name = rawName.Length == 0 ? "" : NameRules.Clean(rawName);
            n.Text = RoomWire.CleanText(o.GetString("text", ""), RoomTimings.MaxNoticeTextChars);
            n.Match = o.GetInt("match", 0);
            if (n.Kind.Length == 0) return;
            if (n.Text.Length == 0) n.Text = DefaultNoticeText(n);
            if (n.Text.Length == 0) return;
            string why = o.GetString("why", null);
            if (n.Slot >= 0 && n.Kind == RoomWords.KindLeft) log.Online(RoomWords.Source, RoomWords.LogLeft(n.Slot));
            else if (n.Slot >= 0 && n.Kind == RoomWords.KindLost) log.Online(RoomWords.Source, RoomWords.LogLost(n.Slot, why));
            else if (n.Kind == RoomWords.KindWarning && n.Text == Texts.LinkingSlow) log.Online(RoomWords.Source, RoomWords.LogLinkingSlow(n.Match));
            effects.Add(delegate
            {
                Action<RoomNotice> handler = Notice;
                if (handler != null) handler(n);
            });
        }

        private static string DefaultNoticeText(RoomNotice n)
        {
            string name = n.Name.Length == 0 ? "A player" : n.Name;
            switch (n.Kind)
            {
                case RoomWords.KindJoined: return Texts.Joined(name);
                case RoomWords.KindLeft: return Texts.Left(name);
                case RoomWords.KindLost: return Texts.Lost(name);
                case RoomWords.KindStart: return RoomWords.MatchStarting;
                case RoomWords.KindLobby: return RoomWords.BackInLobby;
                default: return "";
            }
        }

        private void LogChanges(RoomSnapshot previous, RoomSnapshot s, bool first, RoomPhase before)
        {
            if (!first && previous != null)
            {
                for (int i = 0; i < s.Members.Length; i++)
                {
                    RoomMember m = s.Members[i];
                    if (m.Slot == mySlot) continue;
                    RoomMember old = previous.Find(m.Slot);
                    if (old == null || old.Epoch != m.Epoch) log.Online(RoomWords.Source, RoomWords.LogJoined(m.Slot));
                }
            }
            if (s.Phase == RoomPhase.Lobby)
            {
                if (before != RoomPhase.Lobby) log.Online(RoomWords.Source, RoomWords.LogBackToLobby(previous == null ? s.Match : previous.Match));
                return;
            }
            if (before == RoomPhase.Lobby) log.Online(RoomWords.Source, RoomWords.LogStarted(s.Match));
            if (s.Phase == RoomPhase.Linking && linkedMatch != s.Match && EveryoneLinked(s))
            {
                linkedMatch = s.Match;
                log.Online(RoomWords.Source, RoomWords.LogLinked(s.Match));
            }
            if (s.Phase == RoomPhase.Racing && before != RoomPhase.Racing) log.Online(RoomWords.Source, RoomWords.LogRacing(s.Match));
        }

        private static bool EveryoneLinked(RoomSnapshot s)
        {
            for (int i = 0; i < s.Members.Length; i++) if (s.Members[i].Stage < GameStage.Linked) return false;
            return s.Members.Length > 1;
        }

        // ---- overlay events ---------------------------------------------------------------------------------

        private void OnPeerLost(int slot, string reason)
        {
            lock (gate)
            {
                if (state != State.InRoom || disposed || slot != Proto.HostSlot) return;
                CloseLocked(reason == RoomWords.WhyBye ? RoomCloseReason.HostClosed : RoomCloseReason.HostLost, false);
            }
            effects.Run();
        }

        private void OnPathChanged(int slot, LinkPath path)
        {
            lock (gate)
            {
                if (state == State.InRoom) statsDue = true;
            }
        }

        // ---- reporting -----------------------------------------------------------------------------------------

        private GameStage EffectiveStage()
        {
            return heldRev >= 0 ? RoomWire.AtMostBooted(localStage) : localStage;
        }

        private void SendStats(long now)
        {
            lastStatsMs = now;
            statsDue = false;
            List<LinkReport> links = new List<LinkReport>();
            RoomSnapshot about = applied;
            if (about != null)
            {
                for (int i = 0; i < about.Members.Length; i++)
                {
                    int slot = about.Members[i].Slot;
                    if (slot == mySlot) continue;
                    links.Add(RoomWire.ToReport(slot, overlay.GetLinkStats(slot)));
                }
            }
            GameStage stage = EffectiveStage();
            string json = Json.Write(new JsonObject()
                .Set("t", Msg.Stats)
                .Set("seen", about == null ? 0 : about.Revision)
                .Set("stage", GameStageText.ToWire(stage))
                .Set("wait_ms", stage == GameStage.AskedForAddress ? localWaitMs : 0)
                .Set("speed", localSpeed)
                .Set("links", RoomWire.LinksToJson(links)));
            effects.Add(delegate { overlay.SendControl(Proto.HostSlot, json); });
        }

        private void CloseLocked(RoomCloseReason reason, bool sayLeave)
        {
            state = State.Idle;
            session++;
            int slot = mySlot;
            mySlot = -1;
            snapshot = null;
            applied = null;
            gotSnapshot = false;
            latestRev = 0;
            heldRev = -1;
            RoomClosedInfo info = new RoomClosedInfo();
            info.Reason = reason;
            info.Text = Texts.ForClose(reason);
            log.Online(RoomWords.Source, "The room is over for " + LogFormat.Player(slot < 0 ? 0 : slot) + ": " + LogCloseWords(reason) + ".");
            string leave = sayLeave ? Json.Write(new JsonObject().Set("t", Msg.Leave)) : null;
            effects.Add(delegate
            {
                if (leave != null) overlay.SendControl(Proto.HostSlot, leave);
                overlay.LeaveSession();
                Action<RoomClosedInfo> handler = Closed;
                if (handler != null) handler(info);
            });
        }

        private static string LogCloseWords(RoomCloseReason reason)
        {
            switch (reason)
            {
                case RoomCloseReason.HostClosed: return "the host closed the room";
                case RoomCloseReason.HostLost: return "the connection to the host was lost";
                case RoomCloseReason.Dropped: return "the host's app dropped this player";
                default: return "you left";
            }
        }
    }

    /// <summary>The package's one entry point (CONTRACTS.md section 13).</summary>
    public static class RoomFactory
    {
        public static IRoomHost CreateHost(IOverlay overlay, IClock clock, ILog log)
        {
            return new RoomHostService(overlay, clock, log);
        }

        public static IRoomClient CreateClient(IOverlay overlay, IClock clock, ILog log)
        {
            return new RoomClientService(overlay, clock, log);
        }
    }
}
