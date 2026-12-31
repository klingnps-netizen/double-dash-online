using System;
using System.Net;

namespace Ddo
{
    // =============================================================================================
    //  NetL2 package (WP-D): Dolphin port, virtual switch, frame filter, DHCP answerer, start barrier.
    //  Implemented in namespace Ddo.NetL2. Wire details: CONTRACTS.md sections 3, 8, 9, 10.
    // =============================================================================================

    /// <summary>One whole Ethernet frame (no checksum, no padding added). The array belongs to the receiver.</summary>
    public delegate void FrameHandler(byte[] frame);

    /// <summary>A frame that arrived over the overlay from the member in fromSlot. The array belongs to the receiver.</summary>
    public delegate void PeerFrameHandler(int fromSlot, byte[] frame);

    public sealed class DolphinPortOptions
    {
        /// <summary>Loopback address to listen on. Extra test instances use 127.0.0.(10+i).</summary>
        public string BindAddress = Proto.DolphinLoopbackAddress;
        public int Port = Proto.DolphinPort;
    }

    public sealed class DolphinPortStats
    {
        public long FramesFromGame;
        public long FramesToGame;
        public long FramesTooBig;
        public long DatagramsFromNonLoopback;
        public long UnknownDatagrams;
        /// <summary>IClock.NowMs of the last datagram from Dolphin, or -1.</summary>
        public long LastHeardMs = -1;
    }

    /// <summary>Thrown by IDolphinPort.Start when UDP 34523 cannot be bound (the real XLink Kai is probably running).</summary>
    public sealed class PortBusyException : Exception
    {
        public PortBusyException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// Stands in for the XLink Kai engine that Dolphin's "Broadband Adapter (XLink Kai)" talks to
    /// (DESIGN 4.3 + 7.7.8). One Dolphin per port. Rules the implementation must keep:
    ///  - bind loopback only; drop (and count) any datagram whose source is not loopback;
    ///  - answer "connect;ID;..." with "connected;ID;" and remember the sender as the client;
    ///  - ALSO adopt the sender of any "e;e;" frame as the client when none is known or the known one
    ///    has been silent (so a restarted app picks up a running game);
    ///  - never send "disconnected"; ignore "setting;..." and anything unknown;
    ///  - "disconnect;" from the client, or DolphinLostMs of silence, raises ClientLost;
    ///  - send "keepalive;" every DolphinKeepaliveMs from Tick().
    /// Events are raised on the port's receive thread (FrameFromGame) or from Tick(); handlers must be quick.
    /// </summary>
    public interface IDolphinPort : ITickable, IDisposable
    {
        /// <summary>Binds and starts receiving. Must be called before Dolphin is launched. Throws PortBusyException.</summary>
        void Start();
        void Stop();
        bool IsRunning { get; }
        IPEndPoint LocalEndPoint { get; }

        bool IsClientAttached { get; }
        /// <summary>
        /// The game's adapter address (6 bytes): from "connect;dolphinAA:BB:.." or, failing that, the
        /// source address of the first frame. Null until learned.
        /// </summary>
        byte[] LearnedMac { get; }

        /// <summary>A frame the game sent. Raised for every "e;e;" datagram, byte for byte.</summary>
        event FrameHandler FrameFromGame;
        /// <summary>Dolphin attached (or re-attached). Raised once per attachment.</summary>
        event Action ClientAttached;
        /// <summary>Dolphin went away. Argument: "disconnect" or "silent".</summary>
        event Action<string> ClientLost;

        /// <summary>Gives a frame to the game. False if no client is attached or the frame is over DolphinMaxFrameBytes.</summary>
        bool Deliver(byte[] frame);
        /// <summary>Shows text on Dolphin's screen for 15 s ("message;" + text, no trailing ';'). False if no client.</summary>
        bool Osd(string text);

        DolphinPortStats GetStats();
    }

    /// <summary>
    /// The narrow face of the overlay that the frame switch needs. IOverlay extends it;
    /// NetL2 tests use a trivial fake.
    /// </summary>
    public interface IFrameCarrier
    {
        /// <summary>
        /// Sends one game frame to every slot whose bit is set in targetMask (bit N = slot N; my own
        /// bit is ignored). One datagram per target; with duplicate = true each datagram is sent twice
        /// (the receiver drops the repeat). Never blocks; never retransmits; silently skips a target
        /// that has no verified path.
        /// </summary>
        void SendFrame(int targetMask, byte[] frame, bool duplicate);

        /// <summary>A game frame from another member, already authenticated and de-duplicated, current match only.</summary>
        event PeerFrameHandler FrameReceived;
    }

    public enum FrameDirection
    {
        /// <summary>From my own game (Dolphin) towards the room.</summary>
        FromGame = 0,
        /// <summary>From another member (overlay) towards my game.</summary>
        FromPeer = 1
    }

    public enum FrameAction
    {
        /// <summary>Not allowed, or nobody needs it. Counted under Reason.</summary>
        Drop = 0,
        /// <summary>FromGame: send to TargetMask over the overlay. FromPeer: deliver to my game.</summary>
        Forward = 1,
        /// <summary>FromGame only: a DHCP request - handled by the DHCP answerer / start barrier, never forwarded.</summary>
        Dhcp = 2,
        /// <summary>FromGame only: an ARP request for the gateway 10.77.0.1 - answered locally, never forwarded.</summary>
        GatewayArp = 3
    }

    public enum DropReason
    {
        None = 0,
        TooShort = 1,
        /// <summary>Over MaxGameFrameBytes. Must also be logged and reported as a SwitchWarning.</summary>
        TooBig = 2,
        /// <summary>Source adapter address is not the sender's slot address (or is the gateway's).</summary>
        WrongSourceMac = 3,
        /// <summary>Source IP is not the sender's slot IP.</summary>
        WrongSourceIp = 4,
        /// <summary>Destination is not a member, not broadcast, not the SSDP group.</summary>
        WrongDestination = 5,
        /// <summary>EtherType other than ARP (0x0806) and IPv4 (0x0800).</summary>
        EtherType = 6,
        BadArp = 7,
        BadIpHeader = 8,
        IpFragment = 9,
        /// <summary>IP protocol other than UDP and TCP (IGMP and ICMP land here and are expected).</summary>
        Protocol = 10,
        /// <summary>Port outside the allow-list (strict mode only).</summary>
        Port = 11,
        /// <summary>DHCP or gateway traffic arriving from a peer. Never legitimate.</summary>
        LocalOnly = 12,
        /// <summary>No slot table set, or the start barrier is holding.</summary>
        Held = 13,
        /// <summary>IGMP membership reports: harmless, the virtual switch floods multicast anyway.</summary>
        Igmp = 14,
        /// <summary>The game's own race ring arriving from a peer, or a race message nobody should send: never given to the game.</summary>
        RaceTraffic = 15
    }

    /// <summary>What the filter decided for one frame.</summary>
    public sealed class FrameDecision
    {
        public FrameAction Action;
        public DropReason Reason;
        /// <summary>FromGame + Forward: slots to send to. Never includes my own slot or an absent slot.</summary>
        public int TargetMask;
        /// <summary>FromGame + Forward: send each datagram twice. Always true for broadcast and multicast frames.</summary>
        public bool Duplicate;
        /// <summary>
        /// Forward: the frame to send or deliver. Normally the same array that was passed in; a
        /// different array when the filter rewrote it (TCP MSS clamp).
        /// </summary>
        public byte[] Frame;
    }

    public sealed class FilterOptions
    {
        /// <summary>
        /// false (V1 default): any UDP or TCP port is allowed between slot addresses, and each new
        /// port pair is logged once. true: only the ports in CONTRACTS.md section 8.4. Switched to
        /// true once lab captures confirm the port list.
        /// </summary>
        public bool StrictPorts;
        /// <summary>Send unicast game frames twice as well (room setting dup_send).</summary>
        public bool DuplicateUnicast = true;
    }

    /// <summary>
    /// Default-deny frame filter + switch decision (CONTRACTS.md section 8). Pure: no I/O, no clock,
    /// same answer for the same input. Must never throw on malformed bytes.
    /// </summary>
    public interface IFrameFilter
    {
        /// <param name="direction">Where the frame came from.</param>
        /// <param name="peerSlot">FromPeer: the authenticated sender slot. FromGame: ignored.</param>
        /// <param name="frame">The whole Ethernet frame.</param>
        /// <param name="table">Current room membership. Must not be null.</param>
        /// <param name="options">Must not be null.</param>
        FrameDecision Classify(FrameDirection direction, int peerSlot, byte[] frame, SlotTable table, FilterOptions options);
    }

    /// <summary>
    /// Builds the local answers the game needs (CONTRACTS.md section 9). Pure.
    /// </summary>
    public interface IDhcpAnswerer
    {
        /// <summary>True if the frame is a DHCP DISCOVER or REQUEST from the game (UDP 68 -> 67).</summary>
        bool IsAddressRequest(byte[] frame);
        /// <summary>
        /// The complete Ethernet frame to deliver back to the game: OFFER for DISCOVER, ACK for
        /// REQUEST (NAK if it asks for an address that is not the slot's). Null for anything else.
        /// </summary>
        byte[] BuildReply(byte[] requestFrame, int slot);
        /// <summary>The ARP reply (gateway 10.77.0.1 is at 00:09:bf:77:00:01) for an ARP request frame. Null if not such a request.</summary>
        byte[] BuildGatewayArpReply(byte[] arpRequestFrame);
    }

    public enum BarrierMode
    {
        /// <summary>wire "dhcp" (default): hold the DHCP answer until release, at most BarrierMaxHoldMs.</summary>
        HoldDhcp = 0,
        /// <summary>wire "frames": answer DHCP at once, but forward nothing to or from peers until release.</summary>
        HoldFrames = 1,
        /// <summary>wire "off": answer DHCP at once and forward from the start.</summary>
        Off = 2
    }

    public static class BarrierModeText
    {
        public static string ToWire(BarrierMode mode)
        {
            switch (mode)
            {
                case BarrierMode.HoldFrames: return "frames";
                case BarrierMode.Off: return "off";
                default: return "dhcp";
            }
        }

        public static BarrierMode FromWire(string text)
        {
            switch (text)
            {
                case "frames": return BarrierMode.HoldFrames;
                case "off": return BarrierMode.Off;
                default: return BarrierMode.HoldDhcp;
            }
        }
    }

    /// <summary>
    /// The start barrier (DESIGN 1.3, 7.7.4): keeps every game from starting its search until the
    /// host says go, so all consoles begin in the same instant. Driven by the frame switch.
    /// </summary>
    public interface IStartBarrier
    {
        BarrierMode Mode { get; set; }
        /// <summary>True from Hold() until Release() (or until the hold expired).</summary>
        bool IsHolding { get; }
        /// <summary>IClock.NowMs when the game first asked for its address in this hold, or -1.</summary>
        long AskedAtMs { get; }
        /// <summary>True once the DHCP answer has been given in this hold (by release, by expiry, or at once in the other modes).</summary>
        bool Answered { get; }
        /// <summary>True when the hold ended because BarrierMaxHoldMs ran out, not because of Release().</summary>
        bool Expired { get; }
        void Hold();
        void Release();
    }

    public sealed class SwitchOptions
    {
        public BarrierMode Barrier = BarrierMode.HoldDhcp;
        public FilterOptions Filter = new FilterOptions();
        /// <summary>
        /// Frames of input delay the local game was started with: races go through the ring bypass
        /// (RaceSite). 0 = the game's own ring is carried as it is, for tests with made-up race data.
        /// </summary>
        public int InputDelayFrames;
        /// <summary>Slots (bit = slot) of members whose game has closed or left the session: the race goes on without them.</summary>
        public int AbsentMask;
    }

    public enum SwitchWarningKind
    {
        /// <summary>A frame over MaxGameFrameBytes was dropped. Shown to the player once per session.</summary>
        FrameTooBig = 0,
        /// <summary>The DHCP hold ran out before the host started; the game got its address early.</summary>
        BarrierExpired = 1,
        /// <summary>The game uses an adapter address that is not this slot's (Dolphin was started with the wrong BBA_MAC).</summary>
        WrongGameAddress = 2,
        /// <summary>The game self-assigned a 169.254 address: it gave up on DHCP. The player must leave and re-enter Online Race.</summary>
        GameSelfAssigned = 3,
        /// <summary>The consoles worked out different positions: they no longer play the same race.</summary>
        OutOfStep = 4
    }

    public sealed class SwitchWarning
    {
        public SwitchWarningKind Kind;
        /// <summary>Plain English, safe to show and to log (no addresses).</summary>
        public string Text;
    }

    public sealed class SwitchStats
    {
        public long FromGameForwarded;
        public long FromGameDropped;
        public long FromPeerDelivered;
        public long FromPeerDropped;
        /// <summary>Answers actually given to an attached game.</summary>
        public long DhcpAnswers;
        public long GatewayArpAnswers;
        /// <summary>
        /// Every frame the local game handed over. FromGameTotal = FromGameForwarded + FromGameDropped
        /// + DhcpRequests + GatewayArpAnswers.
        /// </summary>
        public long FromGameTotal;
        /// <summary>Every frame that arrived from a peer. FromPeerTotal = FromPeerDelivered + FromPeerDropped.</summary>
        public long FromPeerTotal;
        /// <summary>DHCP DISCOVER / REQUEST frames from this seat's console (answered, held or expired).</summary>
        public long DhcpRequests;
        public long TooBig;
        /// <summary>Drop counts indexed by (int)DropReason.</summary>
        public long[] DroppedByReason = new long[16];
        /// <summary>Game-data datagrams (UDP 26512) the local game sent in the last full second.</summary>
        public int GameDataPerSecond;
        /// <summary>Speed of the local game in percent over the last full second of a race or linked menu, or -1.</summary>
        public int RaceSpeedPercent = -1;
        /// <summary>Largest frame seen from the local game, in bytes.</summary>
        public int LargestFrameFromGame;
        /// <summary>IClock.NowMs of the last frame from each slot's game, or -1. Index = slot.</summary>
        public long[] LastFrameFromSlotMs = new long[Proto.MaxPlayers];
    }

    /// <summary>
    /// The virtual Ethernet switch: Dolphin port on one side, overlay on the other, filter, DHCP
    /// answerer and start barrier in between. Per frame from the game it answers locally (DHCP,
    /// gateway ARP), drops, or forwards to slot(s); per frame from a peer it drops or delivers.
    /// It also works out the local game's stage from what the game sends.
    /// Thread model: frames arrive on I/O threads; Tick() comes from the app's timer thread. The
    /// implementation must lock internally. The frame path must not wait for Tick(): a frame is
    /// forwarded on the thread that delivered it.
    /// </summary>
    public interface IFrameSwitch : ITickable, IDisposable
    {
        /// <summary>Subscribes to port.FrameFromGame and carrier.FrameReceived. Call once.</summary>
        void Attach(IDolphinPort port, IFrameCarrier carrier);

        /// <summary>
        /// Room membership. Null = not in a room: frames from the game are dropped (Held), nothing is
        /// delivered, DHCP is not answered. Call on every room snapshot.
        /// </summary>
        void SetSlotTable(SlotTable table);
        SlotTable SlotTable { get; }
        void SetOptions(SwitchOptions options);

        /// <summary>Re-arms the start barrier (entering the lobby, returning to it). Stage falls back to Booted or NotRunning.</summary>
        void Hold();
        /// <summary>"go": answer the held DHCP request now and forward from now on.</summary>
        void Release();
        IStartBarrier Barrier { get; }

        /// <summary>Stage of the local game. NotRunning until the Dolphin port has a client.</summary>
        GameStage Stage { get; }
        /// <summary>Milliseconds the local game has been waiting for its address, or 0.</summary>
        long WaitingMs { get; }
        event Action<GameStage> StageChanged;
        event Action<SwitchWarning> Warning;

        SwitchStats GetStats();

        /// <summary>Writes every frame seen (both directions, before filtering) to a pcap file, link type Ethernet. Null stops.</summary>
        void SetCaptureFile(string pathOrNull);
    }
}
