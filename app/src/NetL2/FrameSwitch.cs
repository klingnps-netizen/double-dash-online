using System;
using System.Collections.Generic;
using System.Globalization;

namespace Ddo.NetL2
{
    /// <summary>Counters the public SwitchStats has no room for. Used by the self-tests for exact frame accounting.</summary>
    internal sealed class SwitchCounters
    {
        /// <summary>Every frame the Dolphin port handed over.</summary>
        public long FromGameTotal;
        /// <summary>Every frame the overlay handed over.</summary>
        public long FromPeerTotal;
        /// <summary>Address requests from the game that were accepted (answered at once, or remembered by the barrier).</summary>
        public long DhcpRequests;
        /// <summary>Handlers of StageChanged / Warning that threw.</summary>
        public long HandlerFaults;
        /// <summary>Announcements of the game's that were sent to the others once more after the start. They are not in FromGameForwarded.</summary>
        public long SaidAgain;
    }

    /// <summary>
    /// The virtual Ethernet switch (CONTRACTS.md sections 8.5 and 10). Frames are handled on the
    /// thread that brought them, end to end; Tick() only does the time-based parts (barrier expiry,
    /// rate, racing guess, capture flush, counter summaries).
    ///
    /// Accounting, checked by the self-tests:
    ///   frames from the game = FromGameForwarded + FromGameDropped + address requests accepted + GatewayArpAnswers
    ///   frames from peers    = FromPeerDelivered + FromPeerDropped
    ///   sum(DroppedByReason) = FromGameDropped + FromPeerDropped
    /// </summary>
    internal sealed class FrameSwitch : IFrameSwitch
    {
        private const int MaxPortLines = 64;
        private const int SummaryEveryMs = 60000;
        private const int WarningKinds = 5;

        private struct PendingEvent
        {
            public bool IsStage;
            public GameStage Stage;
            public SwitchWarning Warning;
        }

        private readonly object gate = new object();
        private readonly IClock clock;
        private readonly ILog log;
        private readonly IFrameFilter filter;
        private readonly IDhcpAnswerer dhcp;
        private readonly StartBarrier barrier;

        private IDolphinPort port;
        private IFrameCarrier carrier;
        private SlotTable table;
        private FilterOptions filterOptions = new FilterOptions();
        private volatile PcapWriter capture;
        private bool disposed;

        // The local game.
        private bool attached;
        private GameStage stage = GameStage.NotRunning;
        private bool sentData;
        private bool receivedData;
        private bool racing;

        // The ring bypass. siteGate is held while a call's actions are carried out, so that the game and
        // the other players get them in order. Lock order: siteGate, then gate.
        private readonly object siteGate = new object();
        private RaceSite site;
        private int siteDelay;
        private volatile int absent;
        /// <summary>Since when my game owes an answer to a race packet it was given (-1 = it does not).</summary>
        private long owedSinceMs = -1;
        /// <summary>My game stopped answering in a race: frozen or paused. The others must not wait for it.</summary>
        private bool hung;
        /// <summary>
        /// How long the others wait for a game that says nothing: in a race, and while it loads, which takes about a
        /// second. The other games give up by themselves after 15 s (Engine/RacePatch.cs), so both stay well below.
        /// </summary>
        private const long HungMs = 6000, HungLoadingMs = 10000;
        /// <summary>The menus in which this player was last told that they choose for somebody who has gone.</summary>
        private int choosingEpoch = -1;
        private int speedEpoch;
        private int speedFrames;
        private long speedAtMs = -1;
        private int speedPercent = -1;

        // Finding each other. The game announces itself in the first seconds of its search and never again. What it
        // said before the start stayed on this PC, so it is said once more when the barrier opens.
        private readonly List<byte[]> announcements = new List<byte[]>();
        private byte[][] sayAgain;
        private int saidAgain;
        private long openedAtMs;
        private static readonly int[] SayAgainAtMs = { 0, 1000, 2500, 5000, 10000, 20000 };
        private const int MaxAnnouncements = 8;

        // The game's search ends in an error about 190 s after it was given its address: ten seconds until it begins,
        // then 180. Linking takes 20 s from the start signal and somebody has to press START after that, so a game that
        // was let through early counts as ready only while it has a good minute left.
        private const long EarlyReadyMs = 130000;
        private const long SearchOverMs = 200000;
        /// <summary>A game that has not taken an offered address after this time is not there. The real one takes at most 31 ms.</summary>
        private const long OfferMs = 3000;
        /// <summary>The visit (by the time of its address) whose player was told that the search is about to end.</summary>
        private long tooLateToldFor = -1;

        // Game-data rate.
        private long rateSecondStartMs = -1;
        private int rateCount;
        private int afterStartCount;
        private int gameDataPerSecond;
        private int fastSeconds;
        private int slowSeconds;

        // Counters.
        private long fromGameTotal;
        private long fromPeerTotal;
        private long fromGameForwarded;
        private long fromGameDropped;
        private long fromPeerDelivered;
        private long fromPeerDropped;
        private long dhcpRequests;
        private long dhcpAnswers;
        private long gatewayArpAnswers;
        private long tooBig;
        private long handlerFaults;
        private long announcementsSaidAgain;
        private int largestFromGame;
        private readonly long[] droppedByReason = new long[16];
        private readonly long[] droppedAtLastSummary = new long[16];
        private readonly bool[] reasonLogged = new bool[16];
        private readonly long[] lastFrameFromSlotMs = new long[Proto.MaxPlayers];

        private readonly bool[] warned = new bool[WarningKinds];
        private readonly HashSet<long> portsSeen = new HashSet<long>();
        private readonly HashSet<long> otherPortsSeen = new HashSet<long>();
        private bool carrierFaultLogged;
        private bool handlerFaultLogged;

        private long lastSummaryMs = -1;
        private long lastCaptureFlushMs = -1;

        private readonly Queue<PendingEvent> events = new Queue<PendingEvent>();
        private bool dispatching;

        public event Action<GameStage> StageChanged;
        public event Action<SwitchWarning> Warning;

        public FrameSwitch(IClock clock, ILog log)
        {
            this.clock = clock ?? new SystemClock();
            this.log = log ?? NullLog.Instance;
            filter = new FrameFilter();
            dhcp = new DhcpAnswerer();
            barrier = new StartBarrier();
            barrier.Changed = OnBarrierChanged;
            for (int i = 0; i < lastFrameFromSlotMs.Length; i++) lastFrameFromSlotMs[i] = -1;
        }

        // ------------------------------------------------------------------------------------
        //  Wiring and settings
        // ------------------------------------------------------------------------------------

        public void Attach(IDolphinPort dolphinPort, IFrameCarrier frameCarrier)
        {
            Detach();
            lock (gate)
            {
                port = dolphinPort;
                carrier = frameCarrier;
            }
            if (dolphinPort != null)
            {
                dolphinPort.FrameFromGame += OnFrameFromGame;
                dolphinPort.ClientAttached += OnClientAttached;
                dolphinPort.ClientLost += OnClientLost;
            }
            if (frameCarrier != null) frameCarrier.FrameReceived += OnFrameFromPeer;
            lock (gate)
            {
                attached = dolphinPort != null && dolphinPort.IsClientAttached;
                UpdateStageLocked();
            }
            DispatchEvents();
        }

        private void Detach()
        {
            IDolphinPort p;
            IFrameCarrier c;
            lock (gate)
            {
                p = port;
                c = carrier;
                port = null;
                carrier = null;
            }
            if (p != null)
            {
                p.FrameFromGame -= OnFrameFromGame;
                p.ClientAttached -= OnClientAttached;
                p.ClientLost -= OnClientLost;
            }
            if (c != null) c.FrameReceived -= OnFrameFromPeer;
        }

        public SlotTable SlotTable { get { lock (gate) { return table; } } }

        public void SetSlotTable(SlotTable newTable)
        {
            bool forget;
            lock (gate)
            {
                SlotTable old = table;
                table = newTable;
                forget = newTable == null || (old != null && old.MySlot != newTable.MySlot);
                if (old == null && newTable != null)
                {
                    // A new room: warnings and "first drop of each kind" lines may be given again.
                    for (int i = 0; i < warned.Length; i++) warned[i] = false;
                    for (int i = 0; i < reasonLogged.Length; i++) reasonLogged[i] = false;
                    portsSeen.Clear();
                    otherPortsSeen.Clear();
                }
                if (old != null && newTable == null) LogSummaryLocked(true);
                if (forget)
                {
                    ForgetAnnouncementsLocked();
                    ResetLinkLocked();
                }
            }
            if (forget)
            {
                NewSite();
                barrier.ForgetGame();
            }
            lock (gate) { UpdateStageLocked(); }
            DispatchEvents();
        }

        public void SetOptions(SwitchOptions options)
        {
            if (options == null) options = new SwitchOptions();
            FilterOptions copy = new FilterOptions();
            if (options.Filter != null)
            {
                copy.StrictPorts = options.Filter.StrictPorts;
                copy.DuplicateUnicast = options.Filter.DuplicateUnicast;
            }
            lock (gate) { filterOptions = copy; }
            int delay = Proto.IsInputDelay(options.InputDelayFrames) ? options.InputDelayFrames : 0;
            absent = options.AbsentMask;
            bool changed;
            lock (siteGate)
            {
                changed = delay != siteDelay;
                siteDelay = delay;
            }
            if (changed) NewSite();
            // A change of mode comes back through OnBarrierChanged, which answers a request that
            // the new mode no longer holds.
            barrier.Mode = options.Barrier;
        }

        public IStartBarrier Barrier { get { return barrier; } }

        public void Hold()
        {
            barrier.Hold();
        }

        public void Release()
        {
            barrier.Release();
        }

        public GameStage Stage { get { lock (gate) { return stage; } } }

        public long WaitingMs
        {
            get
            {
                lock (gate)
                {
                    if (stage != GameStage.AskedForAddress) return 0;
                    long askedAt = barrier.AskedAtMs;
                    if (askedAt < 0) return 0;
                    long waited = clock.NowMs - askedAt;
                    return waited < 0 ? 0 : waited;
                }
            }
        }

        public SwitchStats GetStats()
        {
            SwitchStats s = new SwitchStats();
            lock (gate)
            {
                s.FromGameForwarded = fromGameForwarded;
                s.FromGameDropped = fromGameDropped;
                s.FromPeerDelivered = fromPeerDelivered;
                s.FromPeerDropped = fromPeerDropped;
                s.DhcpAnswers = dhcpAnswers;
                s.GatewayArpAnswers = gatewayArpAnswers;
                s.FromGameTotal = fromGameTotal;
                s.FromPeerTotal = fromPeerTotal;
                s.DhcpRequests = dhcpRequests;
                s.TooBig = tooBig;
                Array.Copy(droppedByReason, s.DroppedByReason, Math.Min(droppedByReason.Length, s.DroppedByReason.Length));
                s.GameDataPerSecond = gameDataPerSecond;
                s.RaceSpeedPercent = speedPercent;
                s.LargestFrameFromGame = largestFromGame;
                Array.Copy(lastFrameFromSlotMs, s.LastFrameFromSlotMs, Math.Min(lastFrameFromSlotMs.Length, s.LastFrameFromSlotMs.Length));
            }
            return s;
        }

        internal SwitchCounters GetCounters()
        {
            SwitchCounters c = new SwitchCounters();
            lock (gate)
            {
                c.FromGameTotal = fromGameTotal;
                c.FromPeerTotal = fromPeerTotal;
                c.DhcpRequests = dhcpRequests;
                c.HandlerFaults = handlerFaults;
                c.SaidAgain = announcementsSaidAgain;
            }
            return c;
        }

        public void SetCaptureFile(string pathOrNull)
        {
            PcapWriter old = capture;
            capture = null;
            if (old != null)
            {
                old.Dispose();
                log.App("l2", "Frame capture stopped after " + old.FramesWritten.ToString(CultureInfo.InvariantCulture) + " frames.");
            }
            if (string.IsNullOrEmpty(pathOrNull)) return;
            PcapWriter writer = new PcapWriter(pathOrNull);
            if (writer.Failed)
            {
                log.App("l2", "Could not start the frame capture (the file could not be created).");
                return;
            }
            capture = writer;
            log.App("l2", "Frame capture started.");
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                // Leaving the room (SetSlotTable(null)) already wrote the totals once.
                LogSummaryLocked(table != null);
            }
            Detach();
            barrier.Changed = null;
            PcapWriter old = capture;
            capture = null;
            if (old != null) old.Dispose();
        }

        // ------------------------------------------------------------------------------------
        //  Dolphin attaching and leaving
        // ------------------------------------------------------------------------------------

        private void OnClientAttached()
        {
            // A Dolphin that has just attached knows nothing: no address, no link.
            NewSite();
            barrier.ForgetGame();
            lock (gate)
            {
                attached = true;
                ForgetAnnouncementsLocked();
                ResetLinkLocked();
                warned[(int)SwitchWarningKind.WrongGameAddress] = false;
                warned[(int)SwitchWarningKind.GameSelfAssigned] = false;
                UpdateStageLocked();
            }
            DispatchEvents();
        }

        private void OnClientLost(string why)
        {
            NewSite();
            barrier.ForgetGame();
            lock (gate)
            {
                attached = false;
                ForgetAnnouncementsLocked();
                ResetLinkLocked();
                UpdateStageLocked();
            }
            DispatchEvents();
        }

        /// <summary>
        /// The game is still there but has left Online Race: its player went back, an error ended it, or another visit
        /// begins. It is not ready any more, the others must not wait for it in a race, and its next request for an
        /// address is treated like the first. The caller updates the stage.
        /// </summary>
        private void GameLeft()
        {
            NewSite();
            barrier.ForgetGame();
            lock (gate)
            {
                ForgetAnnouncementsLocked();
                ResetLinkLocked();
            }
        }

        // ------------------------------------------------------------------------------------
        //  Frames from my game
        // ------------------------------------------------------------------------------------

        private void OnFrameFromGame(byte[] frame)
        {
            long now = clock.NowMs;
            PcapWriter cap = capture;
            if (cap != null) cap.Write(clock.UtcNow, frame);

            SlotTable t;
            FilterOptions options;
            lock (gate)
            {
                fromGameTotal++;
                if (frame != null && frame.Length > largestFromGame) largestFromGame = frame.Length;
                t = table;
                options = filterOptions;
                if (t != null) lastFrameFromSlotMs[t.MySlot] = now;
                if (!attached)
                {
                    // A frame from the game means a game is there, whatever events were missed.
                    attached = true;
                    UpdateStageLocked();
                }
            }

            if (t == null)
            {
                CountDrop(true, DropReason.Held);
                DispatchEvents();
                return;
            }

            FrameDecision decision = filter.Classify(FrameDirection.FromGame, -1, frame, t, options);
            switch (decision.Action)
            {
                case FrameAction.Dhcp:
                    HandleAddressRequest(frame, t, now);
                    break;

                case FrameAction.GatewayArp:
                    HandleGatewayArp(frame);
                    break;

                case FrameAction.Forward:
                    NoteAnnouncement(decision.Frame);
                    if (AskForSomebodyGone(frame, t)) break;
                    if (!RaceFromGame(decision, now)) ForwardFromGame(decision, options);
                    break;

                default:
                    if (ForSomebodyGone(frame, t, options, now)) break;
                    CountDrop(true, decision.Reason);
                    WarnAboutDrop(decision.Reason, frame);
                    break;
            }
            DispatchEvents();
        }

        private void NoteAnnouncement(byte[] frame)
        {
            Announcement a = L2Wire.ReadAnnouncement(frame);
            if (a == Announcement.Leaving)
            {
                GameLeft();
                lock (gate) { UpdateStageLocked(); }
            }
            if (a != Announcement.Here) return;
            byte[] said = UdpPayload(frame);
            lock (gate)
            {
                for (int i = 0; i < announcements.Count; i++)
                {
                    byte[] before = UdpPayload(announcements[i]);
                    if (before.Length == said.Length && Bytes.Same(before, 0, said, 0, said.Length)) return;
                }
                if (announcements.Count < MaxAnnouncements) announcements.Add(frame);
            }
        }

        private void ForgetAnnouncementsLocked()
        {
            announcements.Clear();
            sayAgain = null;
        }

        /// <summary>After the start: what my game announced while it was held, to everybody, a few times in case it is lost.</summary>
        private void SayAgain(long now)
        {
            byte[][] frames;
            SlotTable t;
            IFrameCarrier c;
            lock (gate)
            {
                if (sayAgain == null || now - openedAtMs < SayAgainAtMs[saidAgain]) return;
                frames = sayAgain;
                t = table;
                c = carrier;
                saidAgain++;
                if (saidAgain == SayAgainAtMs.Length) sayAgain = null;
            }
            if (t == null || c == null || t.OthersMask == 0) return;
            try
            {
                for (int i = 0; i < frames.Length; i++)
                {
                    c.SendFrame(t.OthersMask, frames[i], true);
                    lock (gate) { announcementsSaidAgain++; }
                }
            }
            catch (Exception e)
            {
                CarrierFault(e);
            }
        }

        private void ForwardFromGame(FrameDecision decision, FilterOptions options)
        {
            IFrameCarrier c;
            lock (gate) { c = carrier; }
            if (c == null || barrier.HoldsGameFrames)
            {
                CountDrop(true, DropReason.Held);
                return;
            }

            try
            {
                c.SendFrame(decision.TargetMask, decision.Frame, decision.Duplicate);
            }
            catch (Exception e)
            {
                CarrierFault(e);
                CountDrop(true, DropReason.Held);
                return;
            }

            int protocol;
            int sourcePort;
            int destinationPort;
            bool hasPorts = ReadPorts(decision.Frame, out protocol, out sourcePort, out destinationPort);
            bool gameData = hasPorts && protocol == L2Wire.IpProtoUdp
                && (sourcePort == Proto.GameDataPort || destinationPort == Proto.GameDataPort);
            bool afterStart = gameData && RaceSite.IsAfterStart(UdpPayload(decision.Frame));
            string portLine = null;

            lock (gate)
            {
                fromGameForwarded++;
                if (gameData)
                {
                    rateCount++;
                    if (afterStart) afterStartCount++;
                    if (decision.TargetMask != 0) sentData = true;
                }
                if (hasPorts && !options.StrictPorts) portLine = NotePortLocked(protocol, sourcePort, destinationPort);
                UpdateStageLocked();
            }
            if (portLine != null) log.App("l2", portLine);
        }

        // ------------------------------------------------------------------------------------
        //  Race traffic: the ring bypass (RaceSite)
        // ------------------------------------------------------------------------------------

        /// <summary>For the self-tests.</summary>
        internal RaceSite Site { get { lock (siteGate) { return site; } } }

        /// <summary>A fresh start: another game, seat or input delay.</summary>
        private void NewSite()
        {
            SlotTable t;
            lock (gate)
            {
                t = table;
                speedAtMs = -1;
                speedPercent = -1;
                owedSinceMs = -1;
                hung = false;
                choosingEpoch = -1;
            }
            lock (siteGate) { site = siteDelay != 0 && t != null ? new RaceSite(t.MySlot, siteDelay, true) : null; }
        }

        /// <summary>
        /// The consoles still in a race keep the seat of a player who left: the one before it goes on
        /// addressing its race packets to it. They belong to the site like all the others.
        /// </summary>
        private bool ForSomebodyGone(byte[] frame, SlotTable t, FilterOptions options, long now)
        {
            if (AskForSomebodyGone(frame, t)) return true;
            if (!L2Wire.IsGameData(frame)) return false;
            FrameDecision d = filter.Classify(FrameDirection.FromGame, -1, frame, new SlotTable(t.MySlot, (1 << Proto.MaxPlayers) - 1), options);
            if (d.Action != FrameAction.Forward) return false;
            int to = SlotAddress.SlotOfIp(d.Frame, L2Wire.IpDst);
            lock (siteGate) { if (site == null || to < 0 || !site.InRing(to + 1)) return false; }
            d.TargetMask = 0;
            return RaceFromGame(d, now);
        }

        /// <summary>"Who has the address of the player who left?" Nobody is there to answer, and the game cannot send on without one.</summary>
        private bool AskForSomebodyGone(byte[] frame, SlotTable t)
        {
            if (frame == null || frame.Length < L2Wire.ArpFrameBytes || L2Wire.U16(frame, L2Wire.EthType) != L2Wire.EtherTypeArp) return false;
            if (!L2Wire.IsWellFormedArp(frame) || L2Wire.U16(frame, L2Wire.ArpOperation) != 1) return false;
            if (SlotAddress.SlotOfMac(frame, L2Wire.ArpSenderMac) != t.MySlot) return false;
            int who = SlotAddress.SlotOfIp(frame, L2Wire.ArpTargetIp);
            if (who < 0 || t.Has(who) && (absent >> who & 1) == 0) return false;
            lock (siteGate) { if (site == null || !site.InRing(who + 1)) return false; }
            byte[] reply = new byte[60];
            Buffer.BlockCopy(frame, 0, reply, 0, L2Wire.ArpFrameBytes);
            Buffer.BlockCopy(SlotAddress.Mac(t.MySlot), 0, reply, L2Wire.EthDst, 6);
            Buffer.BlockCopy(SlotAddress.Mac(who), 0, reply, L2Wire.EthSrc, 6);
            reply[L2Wire.ArpOperation + 1] = 2;
            Buffer.BlockCopy(SlotAddress.Mac(who), 0, reply, L2Wire.ArpSenderMac, 6);
            Buffer.BlockCopy(SlotAddress.Ip(who), 0, reply, L2Wire.ArpSenderIp, 4);
            Buffer.BlockCopy(SlotAddress.Mac(t.MySlot), 0, reply, L2Wire.ArpTargetMac, 6);
            Buffer.BlockCopy(SlotAddress.Ip(t.MySlot), 0, reply, L2Wire.ArpTargetIp, 4);
            IDolphinPort p;
            lock (gate) { p = port; }
            if (p == null || !p.Deliver(reply)) return false;
            lock (gate) { gatewayArpAnswers++; }
            return true;
        }

        private static byte[] UdpPayload(byte[] f)
        {
            Ipv4Info ip;
            L2Wire.TryReadIpv4(f, out ip);
            int length = Math.Min(ip.End - ip.L4, L2Wire.U16(f, ip.L4 + 4)) - 8;
            return Bytes.Slice(f, ip.L4 + 8, Math.Max(0, length));
        }

        /// <summary>True when the frame was race traffic and the site took care of it.</summary>
        private bool RaceFromGame(FrameDecision decision, long now)
        {
            byte[] f = decision.Frame;
            if (!L2Wire.IsGameData(f) || !L2Wire.IsUdp(f, -1, Proto.GameDataPort) || barrier.HoldsGameFrames) return false;
            bool wasHung;
            lock (gate)
            {
                owedSinceMs = -1;
                wasHung = hung;
                hung = false;
            }
            if (wasHung) Osd("Your game stood still for too long, so the others race on without you.");
            byte[] payload = UdpPayload(f);
            lock (siteGate)
            {
                if (site == null) return false;
                CarryOut(site.OnLocal(payload, f[L2Wire.IpDst + 3], now / 1000.0), f, decision.TargetMask);
            }
            lock (gate)
            {
                fromGameForwarded++;
                rateCount++;
                if (RaceSite.IsAfterStart(payload)) afterStartCount++;
                if (decision.TargetMask != 0) sentData = true;
                UpdateStageLocked();
            }
            return true;
        }

        /// <summary>A race message from another player's app. False when it is not one.</summary>
        private bool RaceFromPeer(int fromSlot, byte[] frame, long now)
        {
            if (frame == null || frame.Length < L2Wire.EthHeaderBytes + 6 || L2Wire.U16(frame, L2Wire.EthType) != L2Wire.EtherTypeRace) return false;
            SlotTable t;
            lock (gate) { t = table; }
            bool taken = false;
            if (SlotAddress.IsValidSlot(fromSlot) && t != null && fromSlot != t.MySlot && (t.MemberMask >> fromSlot & 1) != 0 && !barrier.HoldsPeerFrames)
            {
                lock (siteGate)
                {
                    if (site != null)
                    {
                        taken = true;
                        byte[] m = Bytes.Slice(frame, L2Wire.EthHeaderBytes, frame.Length - L2Wire.EthHeaderBytes);
                        CarryOut(site.OnPad(m, (byte)(fromSlot + 1), now / 1000.0), null, 0);
                    }
                }
            }
            if (!taken)
            {
                CountDrop(false, DropReason.RaceTraffic);
                return true;
            }
            lock (gate)
            {
                fromPeerDelivered++;
                receivedData = true;
                lastFrameFromSlotMs[fromSlot] = now;
                UpdateStageLocked();
            }
            return true;
        }

        /// <summary>Under siteGate.</summary>
        private void CarryOut(List<SiteAction> actions, byte[] original, int originalMask)
        {
            if (actions == null) return;
            IDolphinPort p;
            IFrameCarrier c;
            SlotTable t;
            lock (gate)
            {
                p = port;
                c = carrier;
                t = table;
            }
            if (t == null) return;
            for (int i = 0; i < actions.Count; i++)
            {
                SiteAction a = actions[i];
                if (a.Kind == SiteActionKind.Game)
                {
                    if (p != null) p.Deliver(L2Wire.GameDataFrame(site.RingSource, (byte)(t.MySlot + 1), a.Data));
                    lock (gate) { if (owedSinceMs < 0) owedSinceMs = clock.NowMs; }
                    continue;
                }
                if (c == null) continue;
                try
                {
                    if (a.Kind == SiteActionKind.Net)
                    {
                        if (original != null && originalMask != 0) c.SendFrame(originalMask, original, false);
                        continue;
                    }
                    byte[] f = new byte[L2Wire.EthHeaderBytes + a.Data.Length];
                    Buffer.BlockCopy(SlotAddress.Mac(a.To - 1), 0, f, L2Wire.EthDst, 6);
                    Buffer.BlockCopy(SlotAddress.Mac(t.MySlot), 0, f, L2Wire.EthSrc, 6);
                    f[12] = L2Wire.EtherTypeRace >> 8;
                    f[13] = L2Wire.EtherTypeRace & 0xFF;
                    Buffer.BlockCopy(a.Data, 0, f, L2Wire.EthHeaderBytes, a.Data.Length);
                    c.SendFrame(1 << (a.To - 1), f, false);
                }
                catch (Exception e)
                {
                    CarrierFault(e);
                }
            }
        }

        private void TickRace(long now)
        {
            SlotTable t;
            lock (gate) { t = table; }
            if (t == null) return;
            bool desync;
            bool racingNow;
            bool awaited;
            bool choosing;
            int epoch;
            int frames;
            lock (siteGate)
            {
                if (site == null) return;
                CarryOut(site.DropMissing(t.MemberMask & ~absent, now / 1000.0), null, 0);
                CarryOut(site.OnTick(now / 1000.0), null, 0);
                desync = site.Desync;
                racingNow = site.Phase == SitePhase.Run;
                awaited = site.IsGameAwaited(now / 1000.0);
                choosing = site.ChoosesForTheGone;
                epoch = site.Epoch;
                frames = site.FramesDone;
            }
            lock (gate)
            {
                if (!choosing || choosingEpoch == epoch) choosing = false;
                else choosingEpoch = epoch;
                if (!racingNow)
                {
                    if (!awaited) owedSinceMs = -1;
                    else if (owedSinceMs < 0) owedSinceMs = now;
                }
                long patience = racingNow ? HungMs : HungLoadingMs;
                if (!hung && owedSinceMs >= 0 && now - owedSinceMs >= patience)
                {
                    hung = true;
                    log.App("l2", "The game has not answered for " + (patience / 1000).ToString(CultureInfo.InvariantCulture)
                        + (racingNow ? " seconds in a race." : " seconds while loading."));
                    UpdateStageLocked();
                }
                if (!racingNow || epoch != speedEpoch || speedAtMs < 0)
                {
                    speedEpoch = epoch;
                    speedFrames = frames;
                    speedAtMs = racingNow ? now : -1;
                    speedPercent = -1;
                }
                else if (now - speedAtMs >= 1000)
                {
                    speedPercent = (int)Math.Min(100.0, Math.Round((frames - speedFrames) * 100000.0 / (59.94 * (now - speedAtMs))));
                    speedFrames = frames;
                    speedAtMs = now;
                }
            }
            if (choosing)
            {
                log.Online("l2", "The player who pressed START in the game is gone. This game chooses in the menus now.");
                Osd("The player who pressed START is gone. You choose in the menus now.");
            }
            if (desync)
            {
                Warn(SwitchWarningKind.OutOfStep,
                    "The games no longer agree about this race, so everyone may see different places. Finish or leave it, go back to the lobby and start again.",
                    true);
            }
        }

        private void HandleGatewayArp(byte[] frame)
        {
            byte[] reply = dhcp.BuildGatewayArpReply(frame);
            IDolphinPort p;
            lock (gate) { p = port; }
            if (reply == null || p == null || !p.Deliver(reply))
            {
                CountDrop(true, DropReason.LocalOnly);
                return;
            }
            lock (gate) { gatewayArpAnswers++; }
        }

        private void HandleAddressRequest(byte[] frame, SlotTable t, long now)
        {
            // Built up front: it also checks that this is a DISCOVER or REQUEST from this seat's console.
            byte[] reply = dhcp.BuildReply(frame, t.MySlot);
            if (reply == null)
            {
                CountDrop(true, DropReason.LocalOnly);
                if (DhcpAnswerer.IsRelease(frame, t.MySlot))
                {
                    GameLeft();
                    lock (gate) { UpdateStageLocked(); }
                }
                return;
            }
            if (barrier.IsNewVisit(frame, now)) GameLeft();

            bool earlyNow;
            bool answerNow = barrier.OnRequest(frame, now, out earlyNow);
            lock (gate) { dhcpRequests++; }
            if (earlyNow) SearchesEarly();
            if (answerNow) GiveAddress(reply);
            lock (gate) { UpdateStageLocked(); }
        }

        /// <summary>Hands a DHCP answer to the game. When the barrier is open, this is a fresh start of the search.</summary>
        private void GiveAddress(byte[] reply)
        {
            IDolphinPort p;
            lock (gate) { p = port; }
            // False when the game went away between asking and the answer: then nothing was answered.
            bool given = p != null && p.Deliver(reply);
            bool open = !barrier.HoldsGameFrames;
            lock (gate)
            {
                if (given) dhcpAnswers++;
                if (open) ResetLinkLocked();
            }
        }

        /// <summary>Answers the remembered request if the barrier says it is due (release, expiry, mode change).</summary>
        private void AnswerDueRequest(long now)
        {
            bool earlyNow;
            byte[] due = barrier.TakeDue(now, out earlyNow);
            if (earlyNow) SearchesEarly();
            if (due == null) return;
            SlotTable t;
            lock (gate) { t = table; }
            if (t == null) return;
            byte[] reply = dhcp.BuildReply(due, t.MySlot);
            if (reply != null) GiveAddress(reply);
        }

        /// <summary>The start has not come in time, so the game was offered its address early, and it has taken it.</summary>
        private void SearchesEarly()
        {
            log.App("l2", "The start barrier ran out after " + (Proto.BarrierMaxHoldMs / 1000).ToString(CultureInfo.InvariantCulture)
                + " seconds. The game was given its address early; its frames stay here until the start.");
            Warn(SwitchWarningKind.BarrierExpired,
                "Your game could not wait any longer, so it has begun to look for the others. Leave it on that screen: it keeps looking for about two minutes. "
                + "If the race has not started by then, press B in the game and choose Online Race again.",
                false);
            Osd("Your game can wait here for two more minutes. No start by then? Press B and choose Online Race again.");
        }

        /// <summary>In the lobby: a game that was let through early is about to end its search. It must begin another.</summary>
        private void TellWhenTooLate(long now)
        {
            StartBarrier.State b = barrier.Read();
            if (!b.BeforeStart || !b.Answered || !b.Taken || now - b.AnsweredAtMs < EarlyReadyMs) return;
            lock (gate)
            {
                if (!attached || table == null || tooLateToldFor == b.AnsweredAtMs) return;
                tooLateToldFor = b.AnsweredAtMs;
            }
            log.App("l2", "The game's search is about to end and the race has not started: the player has to choose Online Race again.");
            Osd("Your game is about to stop looking. Press B to go back, then choose Online Race again.");
        }

        /// <summary>A line on the game's own screen.</summary>
        private void Osd(string text)
        {
            IDolphinPort p;
            lock (gate) { p = port; }
            if (p != null) p.Osd(text);
        }

        private void OnBarrierChanged(BarrierChange change)
        {
            long now = clock.NowMs;
            bool open = !barrier.HoldsGameFrames;
            lock (gate)
            {
                if (disposed) return;
                if (change != BarrierChange.ModeChanged) ResetLinkLocked();
                sayAgain = open && announcements.Count > 0 ? announcements.ToArray() : null;
                saidAgain = 0;
                openedAtMs = now;
            }
            if (change == BarrierChange.Held) log.App("l2", "Start barrier armed.");
            else if (change == BarrierChange.Released) log.App("l2", "Start barrier released.");
            AnswerDueRequest(now);
            SayAgain(now);
            lock (gate) { UpdateStageLocked(); }
            DispatchEvents();
        }

        // ------------------------------------------------------------------------------------
        //  Frames from other members
        // ------------------------------------------------------------------------------------

        private void OnFrameFromPeer(int fromSlot, byte[] frame)
        {
            long now = clock.NowMs;
            PcapWriter cap = capture;
            if (cap != null) cap.Write(clock.UtcNow, frame);

            SlotTable t;
            FilterOptions options;
            lock (gate)
            {
                fromPeerTotal++;
                t = table;
                options = filterOptions;
            }
            if (t == null)
            {
                CountDrop(false, DropReason.Held);
                return;
            }

            if (RaceFromPeer(fromSlot, frame, now))
            {
                DispatchEvents();
                return;
            }

            FrameDecision decision = filter.Classify(FrameDirection.FromPeer, fromSlot, frame, t, options);
            if (decision.Action != FrameAction.Forward)
            {
                // Dhcp and GatewayArp are never produced for this direction; treat them as local-only if they ever were.
                CountDrop(false, decision.Action == FrameAction.Drop ? decision.Reason : DropReason.LocalOnly);
                return;
            }

            lock (gate)
            {
                if (SlotAddress.IsValidSlot(fromSlot)) lastFrameFromSlotMs[fromSlot] = now;
            }

            if (L2Wire.IsUdp(decision.Frame, -1, Proto.GameDataPort))
            {
                // Only the packets for finding each other and for ending a session cross the network as themselves.
                bool stray;
                lock (siteGate) { stray = site != null && site.OnNet(UdpPayload(decision.Frame), now / 1000.0) == null; }
                if (stray)
                {
                    CountDrop(false, DropReason.RaceTraffic);
                    return;
                }
            }

            IDolphinPort p;
            lock (gate) { p = port; }
            if (barrier.HoldsPeerFrames || p == null || !p.Deliver(decision.Frame))
            {
                // Held by the barrier, or no game is attached to take it.
                CountDrop(false, DropReason.Held);
                return;
            }

            bool gameData = L2Wire.IsGameData(decision.Frame);
            lock (gate)
            {
                fromPeerDelivered++;
                if (gameData) receivedData = true;
                UpdateStageLocked();
            }
            DispatchEvents();
        }

        // ------------------------------------------------------------------------------------
        //  Time
        // ------------------------------------------------------------------------------------

        public void Tick()
        {
            long now = clock.NowMs;

            // Events can be missed (Attach after the game attached, a port that was stopped), so the
            // port's own answer is checked as well.
            IDolphinPort p;
            lock (gate) { p = port; }
            if (p != null)
            {
                bool portHasClient = p.IsClientAttached;
                bool changed = false;
                lock (gate)
                {
                    if (portHasClient != attached)
                    {
                        attached = portHasClient;
                        if (!attached) ResetLinkLocked();
                        changed = true;
                    }
                }
                if (changed && !portHasClient) GameLeft();
            }

            AnswerDueRequest(now);
            SayAgain(now);
            TellWhenTooLate(now);
            TickRace(now);

            PcapWriter cap = capture;
            bool flushCapture = false;
            lock (gate)
            {
                RollRateLocked(now);
                if (cap != null && (lastCaptureFlushMs < 0 || now - lastCaptureFlushMs >= 1000))
                {
                    lastCaptureFlushMs = now;
                    flushCapture = true;
                }
                if (lastSummaryMs < 0) lastSummaryMs = now;
                if (now - lastSummaryMs >= SummaryEveryMs)
                {
                    lastSummaryMs = now;
                    LogSummaryLocked(false);
                }
                UpdateStageLocked();
            }
            if (flushCapture)
            {
                cap.Flush();
                if (cap.Failed || cap.Full)
                {
                    capture = null;
                    cap.Dispose();
                    log.App("l2", cap.Full ? "Frame capture stopped: the file reached its size limit." : "Frame capture stopped: the file could not be written.");
                }
            }
            DispatchEvents();
        }

        private void RollRateLocked(long now)
        {
            if (rateSecondStartMs < 0)
            {
                rateSecondStartMs = now;
                return;
            }
            int closed = 0;
            while (now - rateSecondStartMs >= 1000)
            {
                CloseSecondLocked(rateCount, afterStartCount);
                rateCount = 0;
                afterStartCount = 0;
                rateSecondStartMs += 1000;
                closed++;
                if (closed >= 4)
                {
                    // A long gap between ticks: everything further back was silence as well.
                    rateSecondStartMs = now - ((now - rateSecondStartMs) % 1000);
                    break;
                }
            }
        }

        /// <summary>One second is over: how many UDP 26512 packets my game sent in it, and how many of them belong to menus and races.</summary>
        private void CloseSecondLocked(int all, int count)
        {
            gameDataPerSecond = all;
            if (count >= Proto.RacingRatePerSecond)
            {
                fastSeconds++;
                slowSeconds = 0;
            }
            else if (count < 5)
            {
                slowSeconds++;
                fastSeconds = 0;
            }
            else
            {
                fastSeconds = 0;
                slowSeconds = 0;
            }
            if (!racing && fastSeconds >= 3) racing = true;
            else if (racing && slowSeconds >= 3) racing = false;
        }

        // ------------------------------------------------------------------------------------
        //  Stage
        // ------------------------------------------------------------------------------------

        private void ResetLinkLocked()
        {
            sentData = false;
            receivedData = false;
            racing = false;
            fastSeconds = 0;
            slowSeconds = 0;
        }

        private GameStage ComputeStageLocked()
        {
            if (!attached) return GameStage.NotRunning;
            if (table == null) return GameStage.Booted;

            StartBarrier.State b = barrier.Read();
            // A game that was given its address counts only if it took it, and as long as its search can still lead to something.
            bool searching = b.Answered && clock.NowMs - b.AnsweredAtMs < (!b.Taken ? OfferMs : b.BeforeStart ? EarlyReadyMs : SearchOverMs);

            if (b.Holding && b.Mode == BarrierMode.HoldDhcp) return b.HasPending ? GameStage.AskedForAddress : GameStage.Booted;
            if (b.Holding && b.Mode == BarrierMode.HoldFrames) return searching ? GameStage.AskedForAddress : GameStage.Booted;

            // The address is given out: the barrier is open, it ran out, or its mode is "off".
            if (b.HasPending) return GameStage.AskedForAddress;   // about to be answered by AnswerDueRequest
            if (hung) return GameStage.Booted;
            if (sentData && receivedData) return racing ? GameStage.Racing : GameStage.Linked;
            return searching ? GameStage.Searching : GameStage.Booted;
        }

        private void UpdateStageLocked()
        {
            GameStage now = ComputeStageLocked();
            if (now == stage) return;
            stage = now;
            PendingEvent e = new PendingEvent();
            e.IsStage = true;
            e.Stage = now;
            events.Enqueue(e);
            string who = table != null ? LogFormat.Player(table.MySlot) + "'s game: " : "This PC's game: ";
            // The lobby's words for "no game yet" are "Starting the game"; in the log the same stage is
            // also reached when the game closes, so say what is known.
            log.Online("l2", who + (now == GameStage.NotRunning ? "Not connected" : GameStageText.ToPlayerWords(now)) + ".");
        }

        // ------------------------------------------------------------------------------------
        //  Drops, warnings, logs
        // ------------------------------------------------------------------------------------

        private void CountDrop(bool fromGame, DropReason reason)
        {
            int index = (int)reason;
            if (index < 0 || index >= droppedByReason.Length) index = 0;
            bool first;
            lock (gate)
            {
                if (fromGame) fromGameDropped++;
                else fromPeerDropped++;
                droppedByReason[index]++;
                if (reason == DropReason.TooBig) tooBig++;
                first = !reasonLogged[index];
                reasonLogged[index] = true;
            }
            if (first)
            {
                log.App("l2", "Dropped a frame from " + (fromGame ? "the game" : "another player") + ": " + ReasonWords(reason)
                    + ". (Later ones are only counted.)");
            }
        }

        private void WarnAboutDrop(DropReason reason, byte[] frame)
        {
            if (reason == DropReason.TooBig)
            {
                Warn(SwitchWarningKind.FrameTooBig, Texts.FrameTooBig, true);
            }
            else if (reason == DropReason.WrongSourceMac)
            {
                Warn(SwitchWarningKind.WrongGameAddress,
                    "The game is using the wrong network address for this seat. Close the game and start it again from Double Dash Online.",
                    true);
            }
            else if ((reason == DropReason.WrongSourceIp || reason == DropReason.BadArp) && LooksSelfAssigned(frame))
            {
                Warn(SwitchWarningKind.GameSelfAssigned,
                    "The game gave up waiting and picked its own network address. Go back to the game's title screen and choose Online Race again.",
                    true);
            }
        }

        /// <summary>True when the frame shows the game using or claiming a 169.254.x.x address.</summary>
        private static bool LooksSelfAssigned(byte[] frame)
        {
            if (frame == null || frame.Length < L2Wire.MinIpv4FrameBytes) return false;
            int etherType = L2Wire.U16(frame, L2Wire.EthType);
            if (etherType == L2Wire.EtherTypeIpv4) return L2Wire.IsLinkLocalIp(frame, L2Wire.IpSrc);
            if (etherType == L2Wire.EtherTypeArp && frame.Length >= L2Wire.ArpFrameBytes)
            {
                return L2Wire.IsLinkLocalIp(frame, L2Wire.ArpSenderIp) || L2Wire.IsLinkLocalIp(frame, L2Wire.ArpTargetIp);
            }
            return false;
        }

        private void Warn(SwitchWarningKind kind, string text, bool oncePerSession)
        {
            int index = (int)kind;
            lock (gate)
            {
                if (oncePerSession && index >= 0 && index < warned.Length)
                {
                    if (warned[index]) return;
                    warned[index] = true;
                }
                SwitchWarning w = new SwitchWarning();
                w.Kind = kind;
                w.Text = text;
                PendingEvent e = new PendingEvent();
                e.Warning = w;
                events.Enqueue(e);
            }
            log.App("l2", "Warning: " + text);
        }

        /// <summary>
        /// Returns the line to log for a (protocol, ports) combination seen for the first time, or null.
        /// Listed and unlisted combinations are capped separately, so a flood of one kind (TCP
        /// connections from ever-changing ports) cannot hide the other.
        /// </summary>
        private string NotePortLocked(int protocol, int sourcePort, int destinationPort)
        {
            long key = ((long)(protocol & 0xFF) << 32) | ((long)(sourcePort & 0xFFFF) << 16) | (long)(uint)(destinationPort & 0xFFFF);
            bool udp = protocol == L2Wire.IpProtoUdp;
            bool onList = FrameFilter.PortAllowed(udp, sourcePort, destinationPort);
            HashSet<long> seen = onList ? portsSeen : otherPortsSeen;
            if (seen.Count >= MaxPortLines) return null;
            if (!seen.Add(key)) return null;
            return "New game port seen: " + (udp ? "UDP " : "TCP ")
                + sourcePort.ToString(CultureInfo.InvariantCulture) + " to " + destinationPort.ToString(CultureInfo.InvariantCulture)
                + (onList ? "." : " (not on the game's known list; strict ports would drop it).");
        }

        private static bool ReadPorts(byte[] frame, out int protocol, out int sourcePort, out int destinationPort)
        {
            protocol = 0;
            sourcePort = -1;
            destinationPort = -1;
            if (frame == null || frame.Length < L2Wire.MinIpv4FrameBytes) return false;
            if (L2Wire.U16(frame, L2Wire.EthType) != L2Wire.EtherTypeIpv4) return false;
            Ipv4Info ip;
            if (!L2Wire.TryReadIpv4(frame, out ip) || !ip.TransportOk) return false;
            protocol = ip.Protocol;
            sourcePort = ip.SourcePort;
            destinationPort = ip.DestinationPort;
            return true;
        }

        private void LogSummaryLocked(bool final)
        {
            for (int i = 0; i < droppedByReason.Length; i++)
            {
                long sinceLast = droppedByReason[i] - droppedAtLastSummary[i];
                if (sinceLast <= 0) continue;
                droppedAtLastSummary[i] = droppedByReason[i];
                log.App("l2", "Dropped " + sinceLast.ToString(CultureInfo.InvariantCulture) + " frames: " + ReasonWords((DropReason)i) + ".");
            }
            if (final)
            {
                log.App("l2", "Frames from the game: " + fromGameForwarded.ToString(CultureInfo.InvariantCulture) + " sent on, "
                    + fromGameDropped.ToString(CultureInfo.InvariantCulture) + " dropped. Frames from other players: "
                    + fromPeerDelivered.ToString(CultureInfo.InvariantCulture) + " given to the game, "
                    + fromPeerDropped.ToString(CultureInfo.InvariantCulture) + " dropped. Largest frame from the game: "
                    + largestFromGame.ToString(CultureInfo.InvariantCulture) + " bytes.");
            }
        }

        internal static string ReasonWords(DropReason reason)
        {
            switch (reason)
            {
                case DropReason.TooShort: return "too short";
                case DropReason.TooBig: return "too big to carry";
                case DropReason.WrongSourceMac: return "sender address is not that seat's";
                case DropReason.WrongSourceIp: return "sender IP address is not that seat's";
                case DropReason.WrongDestination: return "not for a member";
                case DropReason.EtherType: return "not ARP or IPv4";
                case DropReason.BadArp: return "malformed or foreign ARP";
                case DropReason.BadIpHeader: return "malformed IP packet";
                case DropReason.IpFragment: return "IP fragment";
                case DropReason.Protocol: return "not UDP or TCP";
                case DropReason.Port: return "port not on the game's list";
                case DropReason.LocalOnly: return "address-setup traffic that must stay on one PC";
                case DropReason.Held: return "held (no room, start barrier, or no game to give it to)";
                case DropReason.RaceTraffic: return "race traffic that does not belong to this game";
                case DropReason.Igmp: return "multicast membership report (harmless)";
                default: return "unknown reason";
            }
        }

        private void CarrierFault(Exception e)
        {
            bool first;
            lock (gate)
            {
                first = !carrierFaultLogged;
                carrierFaultLogged = true;
            }
            if (first) log.App("l2", "Sending a frame to the other players failed (" + e.GetType().Name + "). Carrying on.");
        }

        // ------------------------------------------------------------------------------------
        //  Events: raised outside every lock, in order, by one thread at a time
        // ------------------------------------------------------------------------------------

        private void DispatchEvents()
        {
            lock (gate)
            {
                if (dispatching || events.Count == 0) return;
                dispatching = true;
            }
            while (true)
            {
                PendingEvent e;
                lock (gate)
                {
                    if (events.Count == 0)
                    {
                        dispatching = false;
                        return;
                    }
                    e = events.Dequeue();
                }
                try
                {
                    if (e.IsStage)
                    {
                        Action<GameStage> h = StageChanged;
                        if (h != null) h(e.Stage);
                    }
                    else
                    {
                        Action<SwitchWarning> h = Warning;
                        if (h != null) h(e.Warning);
                    }
                }
                catch (Exception ex)
                {
                    bool first;
                    lock (gate)
                    {
                        handlerFaults++;
                        first = !handlerFaultLogged;
                        handlerFaultLogged = true;
                    }
                    if (first) log.App("l2", "A problem while reporting the game's state (" + ex.GetType().Name + "). Carrying on.");
                }
            }
        }
    }
}
