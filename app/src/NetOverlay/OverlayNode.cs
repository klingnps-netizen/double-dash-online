using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;

namespace Ddo.NetOverlay
{
    /// <summary>One endpoint a peer might be reachable at.</summary>
    internal sealed class Candidate
    {
        public IPEndPoint Ep;
        public bool Verified;
        /// <summary>Seen as the source of an authenticated datagram, not given by the room.</summary>
        public bool Learned;
        public long LastPongMs = -1;
    }

    internal sealed class PingRecord
    {
        public long SentMs;
        public IPEndPoint[] Dests;
        public bool Via;
    }

    /// <summary>Everything the overlay knows about one other member.</summary>
    internal sealed class PeerLink
    {
        public const int Alive = 0;
        /// <summary>Reported lost for silence; still probed, comes back if heard again.</summary>
        public const int LostSilent = 1;
        /// <summary>Said BYE, or its control channel gave up. Nothing more is sent or accepted.</summary>
        public const int Dead = 2;

        public int Slot;
        public int Epoch;
        /// <summary>True for the host-guest link: always direct, carries the control channel, has no "via host".</summary>
        public bool Star;
        public int State;

        public PairCipher Tx;
        public PairCipher Rx;
        public ulong SendSeq;
        public readonly ReplayWindow Replay = new ReplayWindow();
        public readonly LossMeter Loss = new LossMeter();

        public readonly List<Candidate> Cands = new List<Candidate>();
        public IPEndPoint ActiveEp;
        public LinkPath Path;

        public long BornMs;
        public long LastHeardMs = -1;
        public long LastPathPongMs;
        public long ViaHostPongMs = -1;
        public long PunchUntilMs;
        public long NextProbeMs;
        public long NextPunchRetryMs;
        /// <summary>-1 while the first punch is still running (the via-host path may not be tried yet).</summary>
        public long NoPathSinceMs = -1;
        public long LastHintMs = long.MinValue / 2;

        public readonly Dictionary<uint, PingRecord> Pings = new Dictionary<uint, PingRecord>();
        public uint NextPingId;
        public double Rtt = -1;
        /// <summary>Answers counted into Rtt since it was last unknown (capped; see UpdateRtt).</summary>
        public int RttSamples;
        public double Jitter;

        public long FramesSent;
        public long FramesReceived;
        public long RepeatsDropped;

        public ControlChannel Control;
        /// <summary>Host side: an authenticated datagram has arrived since AcceptHello.</summary>
        public bool Confirmed;
        public long AcceptedMs = -1;

        public void DisposeKeys()
        {
            if (Tx != null) Tx.Dispose();
            if (Rx != null) Rx.Dispose();
            Tx = null;
            Rx = null;
        }
    }

    /// <summary>
    /// The overlay (IOverlay): one UDP socket that carries the join handshake, the reliable control
    /// channel, game frames, pings, hole punching, the host's relay, home-network room search and the
    /// connection test. Wire format: app/CONTRACTS.md sections 4, 5 and 6.
    ///
    /// Locking: one lock (gate) guards all state. Events are queued under the lock and raised after
    /// it is released; game frames are raised directly on the thread that received them.
    /// </summary>
    public sealed partial class OverlayNode : IOverlay
    {
        /// <summary>A verified path with no PONG for this long falls back (CONTRACTS.md 6.4 rule 4).</summary>
        public const int PathDeadMs = 4000;
        /// <summary>A direct path with no PONG for this long also starts probing through the host, so a fall-back has no gap.</summary>
        public const int StandbyAfterMs = 2000;
        /// <summary>A via-host PONG this recent lets a dead direct path switch straight to "via host".</summary>
        public const int StandbyFreshMs = 2500;
        /// <summary>No game frame sent or received for this long counts as "in the lobby" for the 30 s direct retry.</summary>
        public const int IdleForRetryMs = 10000;
        private int lobbyState = -1;
        private const int MaxCandidates = 8;

        private readonly object gate = new object();
        private readonly object dispatchGate = new object();
        private readonly Queue<Action> outbox = new Queue<Action>();
        private readonly INetworkEnvironment env;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();
        private readonly OverlayCounters counters = new OverlayCounters();
        private readonly List<IPEndPoint> scratchDests = new List<IPEndPoint>();
        private readonly List<byte[]> scratchUnits = new List<byte[]>();

        private ITransport transport;
        private IPEndPoint localEndPoint;

        // ---- session ----
        private int mySlot = -1;
        private int myEpoch;
        private bool isHost;
        private byte[] roomSecret;
        private int match;
        private readonly PeerLink[] peers = new PeerLink[Proto.MaxPlayers];
        private long lastFrameMs = long.MinValue / 2;

        // ---- diagnostics beyond OverlayCounters ----
        private long framesTooBig;
        private long framesNoPath;
        private long malformedPayloads;
        private long strayHandshakes;
        private bool tooBigLogged;
        private bool handlerFaultLogged;
        private long nextHousekeepingMs;
        private long lastCounterLogMs;
        private long lastLoggedDrops;

        public event PeerFrameHandler FrameReceived;
        public event Action<ConnectionReport> ConnectionTestCompleted;
        public event Action<LanRoom> LanRoomFound;
        public event Action<HelloRequest> HelloReceived;
        public event Action<JoinResult> JoinCompleted;
        public event ControlHandler ControlReceived;
        public event Action<int, string> PeerLost;
        public event Action<int, LinkPath> PathChanged;

        public OverlayNode(INetworkEnvironment environment, IClock clock, ILog log)
        {
            if (environment == null) throw new ArgumentNullException("environment");
            if (clock == null) throw new ArgumentNullException("clock");
            env = environment;
            this.clock = clock;
            this.log = log ?? NullLog.Instance;
        }

        // =====================================================================================
        //  socket
        // =====================================================================================

        public void Open(OverlayOptions options)
        {
            if (options == null) options = new OverlayOptions();
            lock (gate)
            {
                if (transport != null) return;
                ITransport t = env.OpenTransport(options.BindAddress, options.PreferredPort, options.PortCount);
                t.Received += OnDatagram;
                transport = t;
                localEndPoint = t.LocalEndPoint;
                nextHousekeepingMs = clock.NowMs + 1000;
                lastCounterLogMs = clock.NowMs;
                log.App("overlay", "The network port is open.");
                t.Start();
            }
            WarmUpCipher();
        }

        private static int cipherWarm;

        /// <summary>
        /// Runs the cipher code once, off to the side, so its first real use (the first ping to a
        /// friend who has just joined) is not tens of milliseconds slow and does not put a scary
        /// round-trip figure in the lobby. Uses throwaway keys; sends nothing.
        /// </summary>
        private static void WarmUpCipher()
        {
            if (Interlocked.Exchange(ref cipherWarm, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    byte[] seed = new byte[32];
                    KeyPair keys = new KeyPair();
                    keys.EncKey = OverlayCrypto.Hkdf(seed, new byte[16], new byte[] { 1 }, 32);
                    keys.MacKey = OverlayCrypto.Hkdf(seed, new byte[16], new byte[] { 2 }, 32);
                    using (PairCipher cipher = new PairCipher(keys))
                    {
                        byte[] sealedBytes = cipher.Seal(Wire.TypePing, 0, 1, 1, 0, 1, new byte[12], 0, 12);
                        cipher.Open(sealedBytes);
                    }
                }
                catch (Exception)
                {
                    // Only a head start; the real thing reports its own problems.
                }
            });
        }

        public void Close()
        {
            ITransport t;
            Thread unmap = null;
            lock (gate)
            {
                if (transport == null) return;
                LeaveSessionLocked(true);
                FlushByeTail();
                AbandonConnectionTest();
                keepOpenServer = null;
                unmap = StartUnmapLocked();
                t = transport;
                transport = null;
                localEndPoint = null;
                lanSearching = false;
                lanAnnouncementBytes = null;
                log.App("overlay", "The network port is closed.");
            }
            try { t.Received -= OnDatagram; }
            catch (Exception) { }
            t.Dispose();
            if (unmap != null) unmap.Join(3000);
            Flush();
        }

        public void Dispose()
        {
            Close();
        }

        public bool IsOpen { get { lock (gate) { return transport != null; } } }
        public IPEndPoint LocalEndPoint { get { lock (gate) { return localEndPoint; } } }
        public int MySlot { get { lock (gate) { return mySlot; } } }
        public int Match { get { lock (gate) { return match; } } }

        /// <summary>Game frames refused by SendFrame because they were longer than 1300 bytes (or shorter than 14).</summary>
        public long FramesTooBig { get { lock (gate) { return framesTooBig; } } }
        /// <summary>SendFrame targets skipped because no path to them was verified.</summary>
        public long FramesSkippedNoPath { get { lock (gate) { return framesNoPath; } } }
        /// <summary>Authenticated datagrams whose payload did not have the right shape.</summary>
        public long MalformedPayloads { get { lock (gate) { return malformedPayloads; } } }
        /// <summary>Handshake datagrams that arrived when nothing was waiting for them.</summary>
        public long StrayHandshakes { get { lock (gate) { return strayHandshakes; } } }

        public OverlayCounters GetCounters()
        {
            lock (gate)
            {
                OverlayCounters c = new OverlayCounters();
                c.DatagramsSent = counters.DatagramsSent;
                c.DatagramsReceived = counters.DatagramsReceived;
                c.BadMagicOrSize = counters.BadMagicOrSize;
                c.FailedAuthentication = counters.FailedAuthentication;
                c.Replayed = counters.Replayed;
                c.WrongMatch = counters.WrongMatch;
                c.UnknownSenderOrEpoch = counters.UnknownSenderOrEpoch;
                c.RelayedForOthers = counters.RelayedForOthers;
                c.RelayRefused = counters.RelayRefused;
                c.HellosReceived = counters.HellosReceived;
                c.HellosIgnored = counters.HellosIgnored;
                c.FramesTooBig = framesTooBig;
                c.FramesSkippedNoPath = framesNoPath;
                return c;
            }
        }

        // =====================================================================================
        //  receive: sort by first bytes (CONTRACTS.md section 4)
        // =====================================================================================

        /// <summary>What the transport calls for every datagram. Public so tests can inject datagrams directly.</summary>
        public void HandleDatagram(byte[] datagram, IPEndPoint from)
        {
            OnDatagram(datagram, from);
        }

        private void OnDatagram(byte[] d, IPEndPoint from)
        {
            byte[] frame = null;
            int frameSlot = -1;
            lock (gate)
            {
                if (transport == null || d == null || from == null) return;
                counters.DatagramsReceived++;
                if (d.Length == 0 || d.Length > Proto.MaxDatagramBytes)
                {
                    counters.BadMagicOrSize++;
                }
                else if (d[0] == Wire.SessionMagic)
                {
                    OnSession(d, from, ref frame, ref frameSlot);
                }
                else if (Wire.HasMagic(d, Wire.MagicHello)) OnHello(d, from);
                else if (Wire.HasMagic(d, Wire.MagicRefuse)) OnRefuse(d, from);
                else if (Wire.HasMagic(d, Wire.MagicJoined)) OnJoined(d, from);
                else if (Wire.HasMagic(d, Wire.MagicLanQuery)) OnLanQuery(d, from);
                else if (Wire.HasMagic(d, Wire.MagicLanAnswer)) OnLanAnswer(d, from);
                else if (StunMessage.LooksLikeStun(d))
                {
                    IStun s = activeStun;
                    bool consumed = false;
                    if (s != null)
                    {
                        try { consumed = s.HandleDatagram(d, from); }
                        catch (Exception) { consumed = false; }
                    }
                    if (!consumed) counters.BadMagicOrSize++;
                }
                else
                {
                    counters.BadMagicOrSize++;
                }
            }
            if (frame != null)
            {
                PeerFrameHandler handler = FrameReceived;
                if (handler != null)
                {
                    try { handler(frameSlot, frame); }
                    catch (Exception e) { NoteHandlerFault(e); }
                }
            }
            Flush();
        }

        // =====================================================================================
        //  events: queued under the lock, raised outside it, one dispatcher at a time
        // =====================================================================================

        // gate held
        private void Post(Action action)
        {
            outbox.Enqueue(action);
        }

        private void Flush()
        {
            while (true)
            {
                lock (gate)
                {
                    if (outbox.Count == 0) return;
                }
                if (!Monitor.TryEnter(dispatchGate)) return;   // the thread that holds it will see what was queued
                try
                {
                    while (true)
                    {
                        Action action;
                        lock (gate)
                        {
                            if (outbox.Count == 0) break;
                            action = outbox.Dequeue();
                        }
                        try { action(); }
                        catch (Exception e) { NoteHandlerFault(e); }
                    }
                }
                finally
                {
                    Monitor.Exit(dispatchGate);
                }
            }
        }

        private void NoteHandlerFault(Exception e)
        {
            bool first;
            lock (gate)
            {
                first = !handlerFaultLogged;
                handlerFaultLogged = true;
            }
            if (first) log.App("overlay", "An event handler failed (" + e.GetType().Name + "). The overlay carried on.");
        }

        // =====================================================================================
        //  tick
        // =====================================================================================

        public void Tick()
        {
            lock (gate)
            {
                long now = clock.NowMs;
                TickConnectionTest(now);
                if (transport != null)
                {
                    TickJoin(now);
                    TickPeers(now);
                    TickLan(now);
                    TickByeTail(now);
                    if (now >= nextHousekeepingMs)
                    {
                        nextHousekeepingMs = now + 1000;
                        TickHostingHousekeeping(now);
                        TickCounterLog(now);
                    }
                }
            }
            Flush();
        }

        private void TickCounterLog(long now)
        {
            if (now - lastCounterLogMs < 60000) return;
            lastCounterLogMs = now;
            long drops = counters.BadMagicOrSize + counters.FailedAuthentication + counters.UnknownSenderOrEpoch
                + counters.WrongMatch + counters.RelayRefused + malformedPayloads;
            if (drops == lastLoggedDrops) return;
            long delta = drops - lastLoggedDrops;
            lastLoggedDrops = drops;
            log.App("overlay", "Dropped " + delta + " datagrams in the last minute that were not valid for this room.");
        }

        // =====================================================================================
        //  small helpers (gate held)
        // =====================================================================================

        private void SendRaw(byte[] datagram, IPEndPoint to)
        {
            if (transport == null || to == null) return;
            counters.DatagramsSent++;
            transport.Send(datagram, 0, datagram.Length, to);
        }

        private byte[] RandomBytes(int count)
        {
            byte[] b = new byte[count];
            rng.GetBytes(b);
            return b;
        }

        internal static bool SameEp(IPEndPoint a, IPEndPoint b)
        {
            return a != null && b != null && a.Port == b.Port && a.Address.Equals(b.Address);
        }

        private static uint AddressValue(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return 0;
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static ulong EpKey(IPEndPoint ep)
        {
            return ((ulong)AddressValue(ep.Address) << 16) | (uint)(ep.Port & 0xFFFF);
        }

        private static string PairWords(int a, int b)
        {
            int low = Math.Min(a, b);
            int high = Math.Max(a, b);
            return LogFormat.Player(low) + " and " + LogFormat.Player(high);
        }
    }
}
