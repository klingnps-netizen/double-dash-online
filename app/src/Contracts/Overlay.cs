using System;
using System.Net;

namespace Ddo
{
    // =============================================================================================
    //  NetOverlay package (WP-E): one UDP socket for everything. Implemented in namespace Ddo.NetOverlay.
    //  Wire details: CONTRACTS.md sections 4, 5, 6.
    // =============================================================================================

    /// <summary>One received datagram. The array is exactly the datagram and belongs to the receiver.</summary>
    public delegate void DatagramHandler(byte[] datagram, IPEndPoint from);

    /// <summary>
    /// A datagram socket: the real UDP socket, or an endpoint of an in-memory impaired network.
    /// Received is raised on the transport's receive thread (real) or inside IImpairedNetwork.Tick()
    /// (in-memory). Nothing is received before Start().
    /// </summary>
    public interface ITransport : IDisposable
    {
        IPEndPoint LocalEndPoint { get; }
        /// <summary>Attach handlers to Received first, then call Start() once.</summary>
        void Start();
        /// <summary>Best effort. Never blocks. Never throws for an unreachable or refused destination.</summary>
        void Send(byte[] datagram, int offset, int count, IPEndPoint to);
        event DatagramHandler Received;
    }

    /// <summary>How one direction of one path misbehaves. All zero = a perfect wire.</summary>
    public sealed class LinkImpairment
    {
        /// <summary>Fixed one-way delay.</summary>
        public int DelayMs;
        /// <summary>Extra random delay, uniform in 0..JitterMs.</summary>
        public int JitterMs;
        /// <summary>0-100.</summary>
        public double LossPercent;
        /// <summary>0-100: chance a datagram arrives twice.</summary>
        public double DuplicatePercent;
        /// <summary>0-100: chance a datagram is held back one extra DelayMs + JitterMs so that it arrives out of order.</summary>
        public double ReorderPercent;
        /// <summary>Nothing gets through (a pair that cannot connect directly).</summary>
        public bool Blocked;

        public LinkImpairment Clone()
        {
            return (LinkImpairment)MemberwiseClone();
        }
    }

    /// <summary>
    /// An in-memory network for tests: many ITransport endpoints in one process, with delay, jitter,
    /// loss, duplication and reordering per direction. Deterministic: built on an IClock and a seeded
    /// random generator; the same seed and the same calls give the same run. Datagrams are delivered
    /// only inside Tick(), in order of due time and then of sending.
    /// </summary>
    public interface IImpairedNetwork : ITickable
    {
        /// <summary>Creates an endpoint with this address. Throws if the address is taken.</summary>
        ITransport CreateEndpoint(IPEndPoint address);
        /// <summary>Applies to every direction that has no SetLink of its own.</summary>
        void SetDefault(LinkImpairment impairment);
        /// <summary>One direction only: datagrams sent from one address to another (ports ignored).</summary>
        void SetLink(IPAddress from, IPAddress to, LinkImpairment impairment);
        /// <summary>Both directions between two addresses blocked or unblocked (a pair that cannot punch through).</summary>
        void SetBlocked(IPAddress a, IPAddress b, bool blocked);
        /// <summary>Datagrams queued and not yet delivered.</summary>
        int PendingCount { get; }
        long DeliveredCount { get; }
        long LostCount { get; }
    }

    public enum LinkPath
    {
        /// <summary>wire "none": no verified path (yet).</summary>
        None = 0,
        /// <summary>wire "lan": direct, both on the same home network.</summary>
        Lan = 1,
        /// <summary>wire "direct": direct across the internet.</summary>
        Direct = 2,
        /// <summary>wire "host": relayed by the host.</summary>
        ViaHost = 3
    }

    public static class LinkPathText
    {
        public static string ToWire(LinkPath path)
        {
            switch (path)
            {
                case LinkPath.Lan: return "lan";
                case LinkPath.Direct: return "direct";
                case LinkPath.ViaHost: return "host";
                default: return "none";
            }
        }

        public static LinkPath FromWire(string text)
        {
            switch (text)
            {
                case "lan": return LinkPath.Lan;
                case "direct": return LinkPath.Direct;
                case "host": return LinkPath.ViaHost;
                default: return LinkPath.None;
            }
        }
    }

    /// <summary>My view of the link to one other member. A copy; safe to keep.</summary>
    public sealed class LinkStats
    {
        public int Slot;
        public LinkPath Path;
        /// <summary>True once a PONG authenticated with this pair's key came back over Path. Path != None implies Verified.</summary>
        public bool Verified;
        /// <summary>Smoothed round trip in ms, or -1 if not measured yet.</summary>
        public int RttMs = -1;
        /// <summary>Smoothed variation of the round trip in ms.</summary>
        public int JitterMs;
        /// <summary>Datagrams from this peer that never arrived, last 5 s, 0-100 (from sequence gaps).</summary>
        public int LossPercent;
        /// <summary>IClock.NowMs when anything authenticated was last heard from this peer, or -1.</summary>
        public long LastHeardMs = -1;
        public long FramesSent;
        public long FramesReceived;
        public long RepeatsDropped;
    }

    public sealed class OverlayCounters
    {
        public long DatagramsSent;
        public long DatagramsReceived;
        public long BadMagicOrSize;
        public long FailedAuthentication;
        public long Replayed;
        public long WrongMatch;
        public long UnknownSenderOrEpoch;
        public long RelayedForOthers;
        public long RelayRefused;
        public long HellosReceived;
        public long HellosIgnored;
        /// <summary>Game frames handed to SendFrame that were over MaxGameFrameBytes or under MinGameFrameBytes (dropped).</summary>
        public long FramesTooBig;
        /// <summary>SendFrame targets skipped because no path to them was verified.</summary>
        public long FramesSkippedNoPath;
    }

    public sealed class OverlayOptions
    {
        /// <summary>"0.0.0.0" in the app. Automated tests must use a 127.0.0.x address (no firewall prompt).</summary>
        public string BindAddress = "0.0.0.0";
        public int PreferredPort = Proto.OverlayPortFirst;
        /// <summary>How many ports to try, counting up from PreferredPort.</summary>
        public int PortCount = Proto.OverlayPortCount;
    }

    // ---- outside world, behind interfaces so tests can fake it -----------------------------------

    public enum StunState { Idle = 0, Running = 1, Done = 2 }

    public sealed class StunResult
    {
        public StunState State;
        /// <summary>How this socket looks from outside according to each server (same order as the servers given); null where a server did not answer.</summary>
        public IPEndPoint[] Mapped = new IPEndPoint[0];
        public int Answers;
    }

    /// <summary>
    /// Minimal STUN Binding client (RFC 5389) that shares the overlay's socket. The overlay owns the
    /// socket: it calls Begin, passes every datagram that is not an overlay datagram to
    /// HandleDatagram, and calls Tick. A fake returns a scripted StunResult without sending anything.
    /// </summary>
    public interface IStun : ITickable
    {
        /// <summary>Starts (or restarts) a query to each server from this transport. Does not block.</summary>
        void Begin(ITransport transport, IPEndPoint[] servers);
        /// <summary>True if the datagram was a STUN message (consumed).</summary>
        bool HandleDatagram(byte[] datagram, IPEndPoint from);
        /// <summary>State becomes Done when every server answered or StunTimeoutMs passed.</summary>
        StunResult Result { get; }
    }

    public sealed class PortMapResult
    {
        public bool Mapped;
        public int ExternalPort;
        /// <summary>The router's outside address if it reported one, else null.</summary>
        public IPAddress ExternalAddress;
        /// <summary>Plain English, no addresses: why it did not work, or null.</summary>
        public string Problem;
    }

    /// <summary>
    /// Router port mapping. The real one uses the Windows COM object HNetCfg.NATUPnP (late-bound);
    /// tests use a fake. Calls may block for up to timeoutMs - call them from a worker thread.
    /// </summary>
    public interface IPortMapper
    {
        /// <summary>Asks the router to send UDP externalPort to this PC's internalPort.</summary>
        PortMapResult TryMapUdp(int internalPort, int externalPort, string description, int timeoutMs);
        /// <summary>Removes a mapping made by TryMapUdp. Safe to call when nothing is mapped.</summary>
        void Unmap(int externalPort);
    }

    /// <summary>
    /// Everything the overlay needs from the PC and the network outside the process. The real
    /// implementation opens UDP sockets, resolves the two STUN servers and reads the network
    /// adapters; a fake builds on IImpairedNetwork and contacts nothing.
    /// </summary>
    public interface INetworkEnvironment
    {
        /// <summary>Opens the first free port in preferredPort .. preferredPort+portCount-1. Throws System.IO.IOException if none is free.</summary>
        ITransport OpenTransport(string bindAddress, int preferredPort, int portCount);
        /// <summary>The STUN servers to ask, already resolved. May block on DNS for up to StunTimeoutMs; may return fewer than two, or none.</summary>
        IPEndPoint[] ResolveStunServers();
        /// <summary>This PC's own IPv4 addresses on home networks (no loopback, no 169.254).</summary>
        IPAddress[] GetLanAddresses();
        /// <summary>Broadcast addresses of those networks, for finding rooms on the home network.</summary>
        IPAddress[] GetBroadcastAddresses();
        IStun CreateStun();
        IPortMapper PortMapper { get; }
    }

    public enum NatKind
    {
        Unknown = 0,
        /// <summary>This PC has a public address itself.</summary>
        Open = 1,
        /// <summary>Both STUN servers saw the same address and port: hole punching should work.</summary>
        Easy = 2,
        /// <summary>The servers saw different ports ("symmetric"): direct links will often fail.</summary>
        Difficult = 3,
        /// <summary>No STUN server answered.</summary>
        NoAnswer = 4
    }

    public enum HostAbility
    {
        /// <summary>The router port is open (UPnP worked or the PC is on the internet directly).</summary>
        Yes = 0,
        /// <summary>No port mapping, but the router is the easy kind: friends can usually connect.</summary>
        Probably = 1,
        /// <summary>Difficult router and no port mapping: forward the port by hand or let someone else host.</summary>
        Unlikely = 2,
        /// <summary>Carrier-grade NAT with no mapping, or no internet answer at all: can host on the home network only.</summary>
        HomeNetworkOnly = 3
    }

    /// <summary>Result of the connection test (STUN from the overlay socket + UPnP). Never logged with addresses.</summary>
    public sealed class ConnectionReport
    {
        public NatKind Nat;
        public HostAbility CanHost;
        public bool UpnpMapped;
        /// <summary>The address friends on the internet should use, or null if unknown. NEVER show or log it; it only goes into the room code and invite.</summary>
        public IPEndPoint PublicEndPoint;
        /// <summary>This PC's home-network endpoints (address + overlay port), for the invite.</summary>
        public IPEndPoint[] LanEndPoints = new IPEndPoint[0];
        public int LocalPort;
        /// <summary>One plain sentence, e.g. "Good. Friends should be able to connect to you."</summary>
        public string Headline;
        /// <summary>A few plain sentences with what was tried and what to do. No addresses.</summary>
        public string[] Details = new string[0];
    }

    // ---- join handshake --------------------------------------------------------------------------

    /// <summary>Where a room is, decoded from a room code or an invite (see RoomCode).</summary>
    public sealed class JoinTarget
    {
        /// <summary>The 12 random room bits (0-4095).</summary>
        public int RoomBits;
        /// <summary>Endpoints to try, all at once: the host's internet endpoint first (if known), then its home-network endpoints.</summary>
        public IPEndPoint[] EndPoints = new IPEndPoint[0];
    }

    /// <summary>A HELLO that passed the room-bits check, waiting for the host's room logic to accept or refuse it.</summary>
    public sealed class HelloRequest
    {
        /// <summary>Opaque handle; pass the same object back to AcceptHello / RefuseHello.</summary>
        public long Id;
        /// <summary>The hello JSON (see CONTRACTS.md 7.1).</summary>
        public string Json;
        /// <summary>Where the guest appears to be. NEVER log or show it.</summary>
        public IPEndPoint From;
    }

    public enum JoinOutcome
    {
        Joined = 0,
        /// <summary>The host answered REFUSE.</summary>
        Refused = 1,
        /// <summary>No answer from any endpoint within JoinTimeoutMs.</summary>
        NoAnswer = 2,
        Cancelled = 3
    }

    public sealed class JoinResult
    {
        public JoinOutcome Outcome;
        public int Slot = -1;
        public int Epoch;
        public int HostEpoch;
        /// <summary>The extra JSON the host's room logic put in JOINED (see CONTRACTS.md 7.2).</summary>
        public string JoinedJson;
        /// <summary>Refused: one of RefuseCode.</summary>
        public string RefuseCode;
        /// <summary>Refused: the host's own words. Prefer Texts.ForRefusal(RefuseCode) and fall back to this.</summary>
        public string RefuseText;
        /// <summary>Refused: the protocol version the refusing host speaks.</summary>
        public int HostProtocol;
    }

    public sealed class HostingInfo
    {
        public int RoomBits;
        /// <summary>32 random bytes made by the host's room logic.</summary>
        public byte[] RoomSecret;
        /// <summary>The host's own join epoch (1 for a new room).</summary>
        public int HostEpoch = 1;
    }

    /// <summary>Another member, as the room tells the overlay.</summary>
    public sealed class PeerInfo
    {
        public int Slot;
        public int Epoch;
        /// <summary>Where to try: observed internet endpoint first, then home-network endpoints. Empty for the host as seen by a guest (already connected).</summary>
        public IPEndPoint[] EndPoints = new IPEndPoint[0];
    }

    public sealed class LanRoom
    {
        /// <summary>Where the answer came from. NEVER log or show it.</summary>
        public IPEndPoint From;
        /// <summary>The announcement JSON the host set (see CONTRACTS.md 6.5).</summary>
        public string Json;
    }

    public delegate void ControlHandler(int fromSlot, string json);

    /// <summary>
    /// The overlay: one UDP socket that carries the join handshake, the reliable room control
    /// channel, game frames, pings, punching and (on the host) relaying for pairs with no direct path.
    ///
    /// Threads: datagrams arrive on the transport's thread; Tick() comes from the app's timer
    /// thread; public methods may be called from any thread. The implementation locks internally
    /// and raises events outside its lock. Handlers must be quick and must not block.
    /// Nothing here ever logs or exposes an address except the members marked NEVER log.
    /// </summary>
    public interface IOverlay : IFrameCarrier, ITickable, IDisposable
    {
        // ---- socket ---------------------------------------------------------------------------
        /// <summary>Opens the socket through INetworkEnvironment.OpenTransport. Throws System.IO.IOException if no port is free.</summary>
        void Open(OverlayOptions options);
        /// <summary>Leaves any session (sending BYE), removes the port mapping, closes the socket.</summary>
        void Close();
        bool IsOpen { get; }
        /// <summary>The bound local endpoint (for its port). Null when closed.</summary>
        IPEndPoint LocalEndPoint { get; }

        // ---- connection test ------------------------------------------------------------------
        /// <summary>STUN to both servers from this socket and one UPnP attempt, on a worker thread. One at a time.</summary>
        void BeginConnectionTest();
        /// <summary>Null until the first test finished.</summary>
        ConnectionReport LastConnectionReport { get; }
        event Action<ConnectionReport> ConnectionTestCompleted;
        /// <summary>Removes the UPnP mapping if this overlay made one (room closed, app closing).</summary>
        void ReleasePortMapping();

        // ---- rooms on the home network ----------------------------------------------------------
        /// <summary>Host: answer "is there a room here?" queries with this JSON. Null stops answering.</summary>
        void SetLanAnnouncement(string jsonOrNull);
        /// <summary>Guest: broadcast one query; every answer within LanSearchMs raises LanRoomFound.</summary>
        void BeginLanSearch();
        event Action<LanRoom> LanRoomFound;

        // ---- join handshake, host side -----------------------------------------------------------
        /// <summary>Become slot 0 of a new room. From now on HELLOs are answered.</summary>
        void StartHosting(HostingInfo info);
        /// <summary>
        /// A guest's HELLO with the right protocol version and the right room bits. Raised once per
        /// join attempt (retransmits are absorbed). The handler must call AcceptHello or RefuseHello,
        /// during the event or later. HELLOs with another protocol version or wrong room bits are
        /// refused by the overlay itself ("version" / "badcode") and never reach this event.
        /// </summary>
        event Action<HelloRequest> HelloReceived;
        /// <summary>Sends JOINED (slot, epoch, room secret, joinedJson), encrypted with the join key, and registers the guest as a peer.</summary>
        void AcceptHello(HelloRequest request, int slot, int epoch, string joinedJson);
        void RefuseHello(HelloRequest request, string refuseCode, string text);

        // ---- join handshake, guest side ------------------------------------------------------------
        /// <summary>Sends HELLO to every endpoint of the target every HelloRetransmitMs until one answers or JoinTimeoutMs passes.</summary>
        void BeginJoin(JoinTarget target, string helloJson);
        void CancelJoin();
        /// <summary>On Joined the session is already live: MySlot is set and the host is a verified peer.</summary>
        event Action<JoinResult> JoinCompleted;

        // ---- session ---------------------------------------------------------------------------------
        /// <summary>My slot, or -1 when not in a room.</summary>
        int MySlot { get; }
        /// <summary>
        /// The full list of the OTHER members. Replaces the previous list: new peers start path
        /// discovery (punch, then via host), missing peers are forgotten, a peer whose epoch changed
        /// is treated as new. Guests include the host (slot 0) with its epoch.
        /// </summary>
        void SetPeers(PeerInfo[] peers);
        /// <summary>The room's match number. Game frames carry it; frames of another match are dropped.</summary>
        void SetMatch(int match);
        int Match { get; }
        /// <summary>Leave the room: BYE to every peer (ByeRepeat times), then forget keys and peers. The socket stays open.</summary>
        void LeaveSession();
        /// <summary>
        /// The integrator says whether the room is in the lobby (true) or a match is being linked or
        /// raced (false). Only in the lobby does a via-host pair retry the direct path every
        /// PunchRetryMs (CONTRACTS.md 6.4 rule 4); a pair with no path at all retries regardless.
        /// Until this has been called in a session, the overlay may use "no game frame sent or
        /// received for 10 s" as a stand-in for "in the lobby"; LeaveSession forgets the last call.
        /// </summary>
        void SetLobby(bool inLobby);

        // ---- reliable control channel -------------------------------------------------------------------
        /// <summary>
        /// Queues a JSON message (up to ControlMaxMessageBytes of UTF-8) for reliable, ordered
        /// delivery to one member. Guests may only send to the host; the host may send to anyone.
        /// False if there is no such peer or the message is too big.
        /// </summary>
        bool SendControl(int toSlot, string json);
        /// <summary>Messages arrive whole, once, in the order sent by that peer.</summary>
        event ControlHandler ControlReceived;

        // ---- peers ---------------------------------------------------------------------------------------
        /// <summary>Null if there is no such peer.</summary>
        LinkStats GetLinkStats(int slot);
        LinkStats[] GetAllLinkStats();
        /// <summary>Host: where the member in this slot appears to be (its HELLO / latest datagram source). NEVER log or show it.</summary>
        IPEndPoint GetObservedEndPoint(int slot);
        /// <summary>A peer said BYE ("bye"), went silent for PeerSilenceMs ("silent") or stopped acknowledging control messages ("control").</summary>
        event Action<int, string> PeerLost;
        /// <summary>A link's path changed (for example None -> Direct, Direct -> ViaHost).</summary>
        event Action<int, LinkPath> PathChanged;
        OverlayCounters GetCounters();
    }
}
