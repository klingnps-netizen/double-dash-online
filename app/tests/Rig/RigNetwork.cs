using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Ddo.Tests
{
    /// <summary>
    /// The rig's own in-memory network (the contract's IImpairedNetwork): many endpoints in one
    /// process with delay, jitter, loss, duplication, reordering and blocked pairs per direction.
    /// Deterministic for a given seed and call order. Rules worth knowing when reading numbers:
    ///  - a datagram is delivered inside Tick(), never inside Send(), and never in the Tick() that
    ///    is running when it was sent: with 1 ms steps the floor is 1 ms even at "0 ms delay";
    ///  - a destination x.y.z.255 is a broadcast to every endpoint in x.y.z.0/24 on that port;
    ///  - loss is decided first; a lost datagram is never duplicated.
    /// Thread-safe, so it also works with a real clock and real threads.
    /// </summary>
    public sealed class RigImpairedNetwork : IImpairedNetwork
    {
        private sealed class Entry
        {
            public byte[] Data;
            public IPEndPoint From;
            public RigEndpoint To;
            public long DueMs;
            public long Order;
        }

        public sealed class RigEndpoint : ITransport
        {
            private readonly RigImpairedNetwork owner;
            private readonly IPEndPoint address;
            internal volatile bool Started;
            internal volatile bool Closed;

            internal RigEndpoint(RigImpairedNetwork owner, IPEndPoint address)
            {
                this.owner = owner;
                this.address = address;
            }

            public IPEndPoint LocalEndPoint { get { return address; } }
            public event DatagramHandler Received;

            public void Start() { Started = true; }

            public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
            {
                if (Closed || datagram == null || to == null || count < 0) return;
                owner.Enqueue(this, Bytes.Slice(datagram, offset, count), to);
            }

            internal void Deliver(byte[] data, IPEndPoint from)
            {
                DatagramHandler h = Received;
                if (h != null && Started && !Closed) h(data, from);
            }

            public void Dispose()
            {
                Closed = true;
                owner.Remove(this);
            }
        }

        private readonly object gate = new object();
        private readonly IClock clock;
        private readonly Random random;
        private readonly Dictionary<ulong, RigEndpoint> endpoints = new Dictionary<ulong, RigEndpoint>();
        private readonly HashSet<uint> everAddresses = new HashSet<uint>();
        private long foreign;

        /// <summary>Sees every datagram handed to the network (from, to, bytes) before loss. For capture-and-replay tests. Called under the network lock: keep it short.</summary>
        public Action<IPEndPoint, IPEndPoint, byte[]> Tap;
        private readonly Dictionary<ulong, LinkImpairment> links = new Dictionary<ulong, LinkImpairment>();
        private readonly Dictionary<ulong, long[]> pairCounters = new Dictionary<ulong, long[]>();
        private readonly List<Entry> heap = new List<Entry>();
        private LinkImpairment fallback = new LinkImpairment();
        private long order;
        private long sent;
        private long delivered;
        private long lost;
        private long blocked;
        private long noRoute;
        private long duplicated;

        public RigImpairedNetwork(IClock clock, int seed)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            this.clock = clock;
            random = new Random(seed);
        }

        public ITransport CreateEndpoint(IPEndPoint address)
        {
            if (address == null) throw new ArgumentNullException("address");
            lock (gate)
            {
                ulong key = Key(address);
                if (endpoints.ContainsKey(key)) throw new InvalidOperationException("That in-memory address is already in use.");
                RigEndpoint ep = new RigEndpoint(this, address);
                endpoints[key] = ep;
                everAddresses.Add(Bytes.ReadU32(address.Address.GetAddressBytes(), 0));
                return ep;
            }
        }

        public bool IsTaken(IPEndPoint address)
        {
            lock (gate) { return endpoints.ContainsKey(Key(address)); }
        }

        public void SetDefault(LinkImpairment impairment)
        {
            lock (gate) { fallback = impairment == null ? new LinkImpairment() : impairment.Clone(); }
        }

        public void SetLink(IPAddress from, IPAddress to, LinkImpairment impairment)
        {
            lock (gate)
            {
                ulong key = PairKey(from, to);
                if (impairment == null) links.Remove(key);
                else links[key] = impairment.Clone();
            }
        }

        public void SetBlocked(IPAddress a, IPAddress b, bool blockedNow)
        {
            lock (gate)
            {
                SetBlockedOneWay(a, b, blockedNow);
                SetBlockedOneWay(b, a, blockedNow);
            }
        }

        private void SetBlockedOneWay(IPAddress from, IPAddress to, bool blockedNow)
        {
            ulong key = PairKey(from, to);
            LinkImpairment current;
            if (!links.TryGetValue(key, out current)) current = fallback.Clone();
            else current = current.Clone();
            current.Blocked = blockedNow;
            links[key] = current;
        }

        public int PendingCount { get { lock (gate) { return heap.Count; } } }
        public long DeliveredCount { get { lock (gate) { return delivered; } } }
        public long LostCount { get { lock (gate) { return lost; } } }
        /// <summary>Datagrams handed to Send(), before loss or duplication.</summary>
        public long SentCount { get { lock (gate) { return sent; } } }
        public long BlockedCount { get { lock (gate) { return blocked; } } }
        /// <summary>Datagrams sent to an address nobody has.</summary>
        public long NoRouteCount { get { lock (gate) { return noRoute; } } }
        /// <summary>Datagrams sent to an address that no player of this network ever had (a home-network range, a real server...). Must stay 0.</summary>
        public long ForeignCount { get { lock (gate) { return foreign; } } }
        /// <summary>Extra copies the network made (DuplicatePercent).</summary>
        public long DuplicatedCount { get { lock (gate) { return duplicated; } } }

        /// <summary>[sent, lost, blocked] for datagrams from one address to another, ports ignored.</summary>
        public long[] GetPairCounters(IPAddress from, IPAddress to)
        {
            lock (gate)
            {
                long[] c;
                if (pairCounters.TryGetValue(PairKey(from, to), out c)) return (long[])c.Clone();
                return new long[3];
            }
        }

        private void Remove(RigEndpoint ep)
        {
            lock (gate)
            {
                ulong key = Key(ep.LocalEndPoint);
                RigEndpoint current;
                if (endpoints.TryGetValue(key, out current) && ReferenceEquals(current, ep)) endpoints.Remove(key);
            }
        }

        private void Enqueue(RigEndpoint from, byte[] data, IPEndPoint to)
        {
            lock (gate)
            {
                sent++;
                byte[] ip = to.Address.GetAddressBytes();
                Action<IPEndPoint, IPEndPoint, byte[]> tap = Tap;
                if (tap != null) tap(from.LocalEndPoint, to, data);
                if (ip.Length == 4 && ip[3] == 255)
                {
                    bool any = false;
                    foreach (RigEndpoint candidate in new List<RigEndpoint>(endpoints.Values))
                    {
                        if (ReferenceEquals(candidate, from)) continue;
                        if (candidate.LocalEndPoint.Port != to.Port) continue;
                        byte[] c = candidate.LocalEndPoint.Address.GetAddressBytes();
                        if (c.Length != 4 || c[0] != ip[0] || c[1] != ip[1] || c[2] != ip[2]) continue;
                        any = true;
                        EnqueueOne(from, data, candidate);
                    }
                    if (!any) noRoute++;
                    return;
                }
                RigEndpoint target;
                if (!endpoints.TryGetValue(Key(to), out target))
                {
                    if (ip.Length != 4 || !everAddresses.Contains(Bytes.ReadU32(ip, 0))) foreign++;
                    noRoute++;
                    return;
                }
                EnqueueOne(from, data, target);
            }
        }

        private void EnqueueOne(RigEndpoint from, byte[] data, RigEndpoint target)
        {
            ulong key = PairKey(from.LocalEndPoint.Address, target.LocalEndPoint.Address);
            LinkImpairment imp;
            if (!links.TryGetValue(key, out imp)) imp = fallback;
            long[] counters;
            if (!pairCounters.TryGetValue(key, out counters))
            {
                counters = new long[3];
                pairCounters[key] = counters;
            }
            counters[0]++;
            if (imp.Blocked)
            {
                blocked++;
                counters[2]++;
                return;
            }
            if (imp.LossPercent > 0 && random.NextDouble() * 100.0 < imp.LossPercent)
            {
                lost++;
                counters[1]++;
                return;
            }
            Push(from, data, target, imp);
            if (imp.DuplicatePercent > 0 && random.NextDouble() * 100.0 < imp.DuplicatePercent)
            {
                duplicated++;
                Push(from, (byte[])data.Clone(), target, imp);
            }
        }

        private void Push(RigEndpoint from, byte[] data, RigEndpoint target, LinkImpairment imp)
        {
            long delay = imp.DelayMs;
            if (imp.JitterMs > 0) delay += random.Next(imp.JitterMs + 1);
            if (imp.ReorderPercent > 0 && random.NextDouble() * 100.0 < imp.ReorderPercent) delay += imp.DelayMs + imp.JitterMs + 1;
            Entry e = new Entry();
            e.Data = data;
            e.From = from.LocalEndPoint;
            e.To = target;
            e.DueMs = clock.NowMs + delay;
            e.Order = ++order;
            heap.Add(e);
            SiftUp(heap.Count - 1);
        }

        public void Tick()
        {
            List<Entry> due = null;
            lock (gate)
            {
                long now = clock.NowMs;
                long limit = order;
                List<Entry> later = null;
                while (heap.Count > 0 && heap[0].DueMs <= now)
                {
                    Entry e = Pop();
                    if (e.Order > limit)
                    {
                        if (later == null) later = new List<Entry>();
                        later.Add(e);
                        continue;
                    }
                    if (due == null) due = new List<Entry>();
                    due.Add(e);
                }
                if (later != null)
                {
                    for (int i = 0; i < later.Count; i++)
                    {
                        heap.Add(later[i]);
                        SiftUp(heap.Count - 1);
                    }
                }
                if (due != null) delivered += due.Count;
            }
            if (due == null) return;
            for (int i = 0; i < due.Count; i++) due[i].To.Deliver(due[i].Data, due[i].From);
        }

        private static bool Less(Entry a, Entry b)
        {
            if (a.DueMs != b.DueMs) return a.DueMs < b.DueMs;
            return a.Order < b.Order;
        }

        private void SiftUp(int i)
        {
            while (i > 0)
            {
                int parent = (i - 1) / 2;
                if (!Less(heap[i], heap[parent])) break;
                Entry t = heap[i]; heap[i] = heap[parent]; heap[parent] = t;
                i = parent;
            }
        }

        private Entry Pop()
        {
            Entry top = heap[0];
            int last = heap.Count - 1;
            heap[0] = heap[last];
            heap.RemoveAt(last);
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1;
                int r = l + 1;
                int smallest = i;
                if (l < heap.Count && Less(heap[l], heap[smallest])) smallest = l;
                if (r < heap.Count && Less(heap[r], heap[smallest])) smallest = r;
                if (smallest == i) break;
                Entry t = heap[i]; heap[i] = heap[smallest]; heap[smallest] = t;
                i = smallest;
            }
            return top;
        }

        private static ulong Key(IPEndPoint ep)
        {
            return ((ulong)Bytes.ReadU32(ep.Address.GetAddressBytes(), 0) << 16) | (uint)ep.Port;
        }

        private static ulong PairKey(IPAddress from, IPAddress to)
        {
            return ((ulong)Bytes.ReadU32(from.GetAddressBytes(), 0) << 32) | Bytes.ReadU32(to.GetAddressBytes(), 0);
        }
    }

    /// <summary>
    /// Counts every attempt to send a datagram to an address that is not this PC. The rig's real
    /// sockets refuse such a send; a scenario fails if the count is not zero. This is the safety net
    /// behind "automated tests must not contact any outside host".
    /// </summary>
    public static class LoopbackGuard
    {
        private static long refused;
        public static long RefusedSends { get { return Interlocked.Read(ref refused); } }
        internal static void CountRefused() { Interlocked.Increment(ref refused); }
    }

    /// <summary>A real UDP socket that can only be bound to, and can only send to, 127.x.x.x.</summary>
    public sealed class UdpLoopbackTransport : ITransport
    {
        private readonly Socket socket;
        private readonly IPEndPoint local;
        private Thread thread;
        private volatile bool closed;

        public UdpLoopbackTransport(IPEndPoint bind)
        {
            if (bind == null || !IPAddress.IsLoopback(bind.Address)) throw new ArgumentException("The rig only binds loopback addresses.");
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.ExclusiveAddressUse = true;
                // Windows reports "port unreachable" from an earlier send as an error on the next receive. Switch that off.
                try { socket.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null); }
                catch (SocketException) { }
                catch (NotSupportedException) { }
                socket.ReceiveBufferSize = 1 << 20;
                socket.SendBufferSize = 1 << 20;
                socket.Bind(bind);
                local = (IPEndPoint)socket.LocalEndPoint;
            }
            catch
            {
                socket.Close();
                throw;
            }
        }

        public IPEndPoint LocalEndPoint { get { return local; } }
        public event DatagramHandler Received;

        public void Start()
        {
            if (thread != null) return;
            thread = new Thread(ReceiveLoop);
            thread.IsBackground = true;
            thread.Name = "rig-udp-" + local.Port;
            thread.Start();
        }

        public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (closed || datagram == null || to == null) return;
            if (!IPAddress.IsLoopback(to.Address))
            {
                LoopbackGuard.CountRefused();
                return;
            }
            try { socket.SendTo(datagram, offset, count, SocketFlags.None, to); }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        private void ReceiveLoop()
        {
            byte[] buffer = new byte[4096];
            while (!closed)
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try
                {
                    n = socket.ReceiveFrom(buffer, ref from);
                }
                catch (SocketException)
                {
                    if (closed) return;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                DatagramHandler h = Received;
                if (h == null) continue;
                try { h(Bytes.Slice(buffer, 0, n), (IPEndPoint)from); }
                catch (Exception e) { RigFaults.Record("overlay socket handler", e); }
            }
        }

        public void Dispose()
        {
            closed = true;
            try { socket.Close(); }
            catch (SocketException) { }
        }
    }

    /// <summary>
    /// Exceptions that escaped from a package on one of the rig's own threads or callbacks. A
    /// package must never throw there (CONTRACTS.md 0.9), so every scenario checks this stays empty.
    /// </summary>
    public static class RigFaults
    {
        private static readonly object gate = new object();
        private static readonly List<string> faults = new List<string>();

        public static void Record(string where, Exception e)
        {
            lock (gate)
            {
                if (faults.Count < 50) faults.Add(where + ": " + e.GetType().Name + ": " + e.Message);
            }
        }

        public static int Count { get { lock (gate) { return faults.Count; } } }

        public static string[] Take()
        {
            lock (gate)
            {
                string[] r = faults.ToArray();
                faults.Clear();
                return r;
            }
        }
    }

    /// <summary>
    /// Sits between a transport and the overlay so the rig can freeze a player (the process is
    /// stopped: datagrams pile up in the socket buffer and come out when it wakes) or kill it (the
    /// process is gone: nothing in, nothing out, no goodbye). Also counts traffic.
    /// </summary>
    public sealed class GateTransport : ITransport
    {
        private const int FrozenBufferDatagrams = 512;
        private readonly ITransport inner;
        private readonly object gate = new object();
        private readonly Queue<KeyValuePair<byte[], IPEndPoint>> held = new Queue<KeyValuePair<byte[], IPEndPoint>>();
        private bool frozen;
        private volatile bool killed;
        private long datagramsOut;
        private long bytesOut;
        private long datagramsIn;
        private long droppedWhileFrozen;

        public GateTransport(ITransport inner)
        {
            this.inner = inner;
            inner.Received += OnInner;
        }

        public IPEndPoint LocalEndPoint { get { return inner.LocalEndPoint; } }
        public event DatagramHandler Received;
        public long DatagramsOut { get { return Interlocked.Read(ref datagramsOut); } }
        public long BytesOut { get { return Interlocked.Read(ref bytesOut); } }
        public long DatagramsIn { get { return Interlocked.Read(ref datagramsIn); } }
        public long DroppedWhileFrozen { get { return Interlocked.Read(ref droppedWhileFrozen); } }
        public bool IsKilled { get { return killed; } }

        public void Start() { inner.Start(); }

        public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (killed) return;
            lock (gate) { if (frozen) return; }
            Interlocked.Increment(ref datagramsOut);
            Interlocked.Add(ref bytesOut, count);
            inner.Send(datagram, offset, count, to);
        }

        private void OnInner(byte[] datagram, IPEndPoint from)
        {
            if (killed) return;
            lock (gate)
            {
                if (frozen)
                {
                    if (held.Count >= FrozenBufferDatagrams) Interlocked.Increment(ref droppedWhileFrozen);
                    else held.Enqueue(new KeyValuePair<byte[], IPEndPoint>(datagram, from));
                    return;
                }
            }
            Interlocked.Increment(ref datagramsIn);
            DatagramHandler h = Received;
            if (h != null) h(datagram, from);
        }

        public void Freeze()
        {
            lock (gate) { frozen = true; }
        }

        /// <summary>Wakes the player: everything that piled up is handed over at once, oldest first.</summary>
        public void Thaw()
        {
            List<KeyValuePair<byte[], IPEndPoint>> flush;
            lock (gate)
            {
                frozen = false;
                flush = new List<KeyValuePair<byte[], IPEndPoint>>(held);
                held.Clear();
            }
            DatagramHandler h = Received;
            for (int i = 0; i < flush.Count; i++)
            {
                Interlocked.Increment(ref datagramsIn);
                if (h != null) h(flush[i].Key, flush[i].Value);
            }
        }

        public void Kill()
        {
            killed = true;
            lock (gate) { held.Clear(); }
        }

        public void Dispose()
        {
            inner.Received -= OnInner;
            inner.Dispose();
        }
    }

    /// <summary>A scripted STUN client: sends nothing, answers after a short delay with what the test chose.</summary>
    public sealed class FakeStun : IStun
    {
        private readonly IClock clock;
        private readonly object gate = new object();
        private StunResult result = new StunResult();
        private IPEndPoint[] pending;
        private long doneAtMs;

        /// <summary>What each server "saw". Null = each server saw the transport's own endpoint (an open or easy router).</summary>
        public IPEndPoint[] Script;
        /// <summary>True = no server answers.</summary>
        public bool Silent;
        public int AnswerDelayMs = 30;
        public int BeginCalls;

        public FakeStun(IClock clock)
        {
            this.clock = clock;
        }

        public void Begin(ITransport transport, IPEndPoint[] servers)
        {
            lock (gate)
            {
                BeginCalls++;
                int n = servers == null ? 0 : servers.Length;
                pending = new IPEndPoint[n];
                for (int i = 0; i < n; i++)
                {
                    if (Silent) pending[i] = null;
                    else if (Script != null && i < Script.Length) pending[i] = Script[i];
                    else pending[i] = transport == null ? null : transport.LocalEndPoint;
                }
                doneAtMs = clock.NowMs + (Silent ? Proto.StunTimeoutMs : AnswerDelayMs);
                StunResult r = new StunResult();
                r.State = StunState.Running;
                r.Mapped = new IPEndPoint[n];
                result = r;
            }
        }

        public bool HandleDatagram(byte[] datagram, IPEndPoint from)
        {
            return false;
        }

        public StunResult Result { get { lock (gate) { return result; } } }

        public void Tick()
        {
            lock (gate)
            {
                if (pending == null || result.State != StunState.Running) return;
                if (clock.NowMs < doneAtMs) return;
                StunResult r = new StunResult();
                r.State = StunState.Done;
                r.Mapped = pending;
                int answers = 0;
                for (int i = 0; i < pending.Length; i++) if (pending[i] != null) answers++;
                r.Answers = answers;
                result = r;
                pending = null;
            }
        }
    }

    /// <summary>A scripted router: maps nothing for real, just records what it was asked.</summary>
    public sealed class FakePortMapper : IPortMapper
    {
        public bool Succeed;
        public IPAddress ExternalAddress;
        public int MapCalls;
        public int UnmapCalls;
        public int LastInternalPort;

        public PortMapResult TryMapUdp(int internalPort, int externalPort, string description, int timeoutMs)
        {
            Interlocked.Increment(ref MapCalls);
            LastInternalPort = internalPort;
            PortMapResult r = new PortMapResult();
            r.Mapped = Succeed;
            r.ExternalPort = externalPort;
            r.ExternalAddress = ExternalAddress;
            r.Problem = Succeed ? null : "The test router does not do port mapping.";
            return r;
        }

        public void Unmap(int externalPort)
        {
            Interlocked.Increment(ref UnmapCalls);
        }
    }

    /// <summary>
    /// The outside world as one rig player sees it. Never touches DNS, a router or a real network
    /// adapter. In-memory mode opens endpoints on an IImpairedNetwork; socket mode opens real UDP
    /// sockets that are forced onto this player's loopback address whatever bind address is asked for.
    /// </summary>
    public sealed class RigEnvironment : INetworkEnvironment
    {
        private readonly IImpairedNetwork network;
        private readonly IPAddress myAddress;
        private readonly bool realSockets;
        private readonly FakeStun stun;
        private readonly FakePortMapper mapper = new FakePortMapper();
        private readonly List<GateTransport> opened = new List<GateTransport>();

        /// <summary>What GetLanAddresses returns. Empty by default (a player with no home network worth mentioning).</summary>
        public IPAddress[] LanAddresses = new IPAddress[0];
        /// <summary>What GetBroadcastAddresses returns. Empty by default, so a home-network search sends nothing.</summary>
        public IPAddress[] BroadcastAddresses = new IPAddress[0];
        /// <summary>Made-up server endpoints handed to the fake STUN; nothing is ever sent to them.</summary>
        public IPEndPoint[] StunServers = new IPEndPoint[]
        {
            new IPEndPoint(new IPAddress(new byte[] { 192, 0, 2, 1 }), 3478),
            new IPEndPoint(new IPAddress(new byte[] { 192, 0, 2, 2 }), 3478)
        };

        public RigEnvironment(IImpairedNetwork network, IPAddress myAddress, IClock clock)
        {
            this.network = network;
            this.myAddress = myAddress;
            realSockets = network == null;
            stun = new FakeStun(clock);
        }

        public IPAddress MyAddress { get { return myAddress; } }
        public FakeStun Stun { get { return stun; } }
        public FakePortMapper Mapper { get { return mapper; } }
        /// <summary>The most recently opened transport (the overlay's socket), or null.</summary>
        public GateTransport Gate
        {
            get { lock (opened) { return opened.Count == 0 ? null : opened[opened.Count - 1]; } }
        }

        public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount)
        {
            if (portCount < 1) portCount = 1;
            for (int i = 0; i < portCount; i++)
            {
                IPEndPoint ep = new IPEndPoint(myAddress, preferredPort + i);
                ITransport inner = null;
                try
                {
                    if (realSockets) inner = new UdpLoopbackTransport(ep);
                    else inner = network.CreateEndpoint(ep);
                }
                catch (SocketException) { inner = null; }
                catch (InvalidOperationException) { inner = null; }
                catch (ArgumentException) { inner = null; }
                if (inner == null) continue;
                GateTransport g = new GateTransport(inner);
                lock (opened) { opened.Add(g); }
                return g;
            }
            throw new IOException("No free port for the overlay socket.");
        }

        public IPEndPoint[] ResolveStunServers() { return StunServers; }
        public IPAddress[] GetLanAddresses() { return LanAddresses; }
        public IPAddress[] GetBroadcastAddresses() { return BroadcastAddresses; }
        public IStun CreateStun() { return stun; }
        public IPortMapper PortMapper { get { return mapper; } }
    }
}
