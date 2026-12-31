using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Ddo.NetOverlay
{
    /// <summary>
    /// The in-memory network for tests (IImpairedNetwork). Deterministic: every random choice comes
    /// from one seeded generator, time comes from the IClock, and datagrams are delivered only inside
    /// Tick(), ordered by due time and then by the order they were sent. A datagram sent while Tick()
    /// is delivering waits for the next Tick().
    ///
    /// Broadcast: a datagram to 255.255.255.255 goes to every endpoint in the sender's /24 with that
    /// port; one to a.b.c.255 goes to every endpoint in a.b.c.0/24 with that port (the sender included,
    /// as on a real network). Each copy is impaired on its own.
    /// </summary>
    public sealed class ImpairedNetwork : IImpairedNetwork
    {
        private struct Item
        {
            public long Due;
            public long Order;
            public byte[] Data;
            public IPEndPoint From;
            public IPEndPoint To;
        }

        private readonly object gate = new object();
        private readonly IClock clock;
        private readonly Random random;
        private readonly Dictionary<ulong, ImpairedEndpoint> endpoints = new Dictionary<ulong, ImpairedEndpoint>();
        private readonly Dictionary<ulong, LinkImpairment> links = new Dictionary<ulong, LinkImpairment>();
        private readonly HashSet<ulong> blocked = new HashSet<ulong>();
        private readonly List<Item> heap = new List<Item>();
        private LinkImpairment defaults = new LinkImpairment();
        private long nextOrder;
        private long sent;
        private long delivered;
        private long lost;
        private long duplicated;

        public ImpairedNetwork(IClock clock, int seed)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            this.clock = clock;
            random = new Random(seed);
        }

        /// <summary>Test tap: raised for every datagram handed to an endpoint (datagram, from, to), just before the endpoint sees it.</summary>
        public event Action<byte[], IPEndPoint, IPEndPoint> DatagramDelivered;

        public int PendingCount { get { lock (gate) { return heap.Count; } } }
        public long DeliveredCount { get { lock (gate) { return delivered; } } }
        /// <summary>Dropped by loss, by a block, or because nobody was listening at the destination.</summary>
        public long LostCount { get { lock (gate) { return lost; } } }
        /// <summary>Unicast copies accepted from senders (a broadcast counts once per receiver).</summary>
        public long SentCount { get { lock (gate) { return sent; } } }
        /// <summary>Extra copies made by the duplication impairment. Sent + Duplicated = Delivered + Lost + Pending, always.</summary>
        public long DuplicatedCount { get { lock (gate) { return duplicated; } } }

        public ITransport CreateEndpoint(IPEndPoint address)
        {
            if (address == null) throw new ArgumentNullException("address");
            if (address.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("IPv4 only");
            ulong key = KeyOf(address);
            lock (gate)
            {
                if (endpoints.ContainsKey(key)) throw new InvalidOperationException("That test address is already taken.");
                ImpairedEndpoint ep = new ImpairedEndpoint(this, new IPEndPoint(address.Address, address.Port));
                endpoints[key] = ep;
                return ep;
            }
        }

        public void SetDefault(LinkImpairment impairment)
        {
            lock (gate) { defaults = impairment == null ? new LinkImpairment() : impairment.Clone(); }
        }

        public void SetLink(IPAddress from, IPAddress to, LinkImpairment impairment)
        {
            if (from == null || to == null) return;
            ulong key = ((ulong)AddressValue(from) << 32) | AddressValue(to);
            lock (gate)
            {
                if (impairment == null) links.Remove(key);
                else links[key] = impairment.Clone();
            }
        }

        public void SetBlocked(IPAddress a, IPAddress b, bool isBlocked)
        {
            if (a == null || b == null) return;
            ulong ab = ((ulong)AddressValue(a) << 32) | AddressValue(b);
            ulong ba = ((ulong)AddressValue(b) << 32) | AddressValue(a);
            lock (gate)
            {
                if (isBlocked) { blocked.Add(ab); blocked.Add(ba); }
                else { blocked.Remove(ab); blocked.Remove(ba); }
            }
        }

        public void Tick()
        {
            List<Item> due = null;
            long now = clock.NowMs;
            lock (gate)
            {
                while (heap.Count > 0 && heap[0].Due <= now)
                {
                    if (due == null) due = new List<Item>();
                    due.Add(Pop());
                }
            }
            if (due == null) return;
            for (int i = 0; i < due.Count; i++)
            {
                Item item = due[i];
                ImpairedEndpoint target;
                lock (gate)
                {
                    if (!endpoints.TryGetValue(KeyOf(item.To), out target) || !target.IsListening)
                    {
                        lost++;
                        continue;
                    }
                    delivered++;
                }
                Action<byte[], IPEndPoint, IPEndPoint> tap = DatagramDelivered;
                if (tap != null) tap(item.Data, item.From, item.To);
                target.Raise(item.Data, item.From);
            }
        }

        internal void Remove(ImpairedEndpoint endpoint)
        {
            lock (gate)
            {
                ulong key = KeyOf(endpoint.LocalEndPoint);
                ImpairedEndpoint current;
                if (endpoints.TryGetValue(key, out current) && ReferenceEquals(current, endpoint)) endpoints.Remove(key);
            }
        }

        internal void Submit(IPEndPoint from, byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (datagram == null || to == null || from == null) return;
            if (offset < 0 || count < 0 || offset + count > datagram.Length) return;
            if (to.AddressFamily != AddressFamily.InterNetwork) return;
            lock (gate)
            {
                uint toValue = AddressValue(to.Address);
                bool limited = toValue == 0xFFFFFFFFu;
                bool directed = !limited && (toValue & 0xFF) == 0xFF;
                if (limited || directed)
                {
                    uint prefix = (limited ? AddressValue(from.Address) : toValue) & 0xFFFFFF00u;
                    List<IPEndPoint> targets = new List<IPEndPoint>();
                    foreach (KeyValuePair<ulong, ImpairedEndpoint> pair in endpoints)
                    {
                        IPEndPoint ep = pair.Value.LocalEndPoint;
                        if (ep.Port != to.Port) continue;
                        if ((AddressValue(ep.Address) & 0xFFFFFF00u) != prefix) continue;
                        targets.Add(ep);
                    }
                    targets.Sort(CompareEndPoints);
                    for (int i = 0; i < targets.Count; i++) SubmitOne(from, datagram, offset, count, targets[i]);
                    return;
                }
                SubmitOne(from, datagram, offset, count, to);
            }
        }

        private static int CompareEndPoints(IPEndPoint a, IPEndPoint b)
        {
            ulong ka = KeyOf(a);
            ulong kb = KeyOf(b);
            return ka < kb ? -1 : (ka > kb ? 1 : 0);
        }

        // gate held
        private void SubmitOne(IPEndPoint from, byte[] datagram, int offset, int count, IPEndPoint to)
        {
            sent++;
            ulong pairKey = ((ulong)AddressValue(from.Address) << 32) | AddressValue(to.Address);
            LinkImpairment imp;
            if (!links.TryGetValue(pairKey, out imp)) imp = defaults;
            if (imp.Blocked || blocked.Contains(pairKey))
            {
                lost++;
                return;
            }
            if (imp.LossPercent > 0 && random.NextDouble() * 100.0 < imp.LossPercent)
            {
                lost++;
                return;
            }
            long now = clock.NowMs;
            long delay = DrawDelay(imp);
            if (imp.ReorderPercent > 0 && random.NextDouble() * 100.0 < imp.ReorderPercent)
            {
                delay += Math.Max(1, imp.DelayMs + imp.JitterMs);
            }
            byte[] copy = new byte[count];
            Buffer.BlockCopy(datagram, offset, copy, 0, count);
            Push(now + delay, copy, from, to);
            if (imp.DuplicatePercent > 0 && random.NextDouble() * 100.0 < imp.DuplicatePercent)
            {
                duplicated++;
                byte[] second = new byte[count];
                Buffer.BlockCopy(datagram, offset, second, 0, count);
                Push(now + DrawDelay(imp), second, from, to);
            }
        }

        private long DrawDelay(LinkImpairment imp)
        {
            long delay = imp.DelayMs > 0 ? imp.DelayMs : 0;
            if (imp.JitterMs > 0) delay += random.Next(imp.JitterMs + 1);
            return delay;
        }

        private void Push(long due, byte[] data, IPEndPoint from, IPEndPoint to)
        {
            Item item = new Item();
            item.Due = due;
            item.Order = nextOrder++;
            item.Data = data;
            item.From = from;
            item.To = to;
            heap.Add(item);
            int i = heap.Count - 1;
            while (i > 0)
            {
                int parent = (i - 1) / 2;
                if (!Before(heap[i], heap[parent])) break;
                Item t = heap[i];
                heap[i] = heap[parent];
                heap[parent] = t;
                i = parent;
            }
        }

        private Item Pop()
        {
            Item top = heap[0];
            int last = heap.Count - 1;
            heap[0] = heap[last];
            heap.RemoveAt(last);
            int i = 0;
            int n = heap.Count;
            while (true)
            {
                int left = i * 2 + 1;
                int right = left + 1;
                int best = i;
                if (left < n && Before(heap[left], heap[best])) best = left;
                if (right < n && Before(heap[right], heap[best])) best = right;
                if (best == i) break;
                Item t = heap[i];
                heap[i] = heap[best];
                heap[best] = t;
                i = best;
            }
            return top;
        }

        private static bool Before(Item a, Item b)
        {
            if (a.Due != b.Due) return a.Due < b.Due;
            return a.Order < b.Order;
        }

        internal static uint AddressValue(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            if (b.Length != 4) return 0;
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        internal static ulong KeyOf(IPEndPoint ep)
        {
            return ((ulong)AddressValue(ep.Address) << 16) | (uint)(ep.Port & 0xFFFF);
        }
    }

    /// <summary>One address on the in-memory network.</summary>
    internal sealed class ImpairedEndpoint : ITransport
    {
        private readonly ImpairedNetwork network;
        private readonly IPEndPoint local;
        private volatile bool started;
        private volatile bool disposed;

        public event DatagramHandler Received;

        public ImpairedEndpoint(ImpairedNetwork network, IPEndPoint local)
        {
            this.network = network;
            this.local = local;
        }

        public IPEndPoint LocalEndPoint { get { return local; } }
        internal bool IsListening { get { return started && !disposed; } }

        public void Start()
        {
            started = true;
        }

        public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (disposed) return;
            network.Submit(local, datagram, offset, count, to);
        }

        internal void Raise(byte[] datagram, IPEndPoint from)
        {
            DatagramHandler handler = Received;
            if (handler != null) handler(datagram, from);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            network.Remove(this);
        }
    }
}
