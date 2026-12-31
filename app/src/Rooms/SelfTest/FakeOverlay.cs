using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>
    /// An in-memory stand-in for the NetOverlay package, for the room tests. Nothing here opens a
    /// socket: the addresses are only names for the nodes of this fake network.
    ///
    /// What it models, following CONTRACTS.md sections 5 and 6:
    ///  - the HELLO / REFUSE / JOINED handshake, with retransmits, the join timeout, wrong room bits
    ///    ("badcode", then "rate"), another protocol version ("version") and the host's 5 s confirm;
    ///  - the reliable control channel as real datagrams: each one can be lost, delayed or overtaken;
    ///    units are acknowledged, retransmitted at 200 ms doubling to 1600 ms, delivered in order,
    ///    and a unit unacknowledged for 10 s raises PeerLost(slot, "control");
    ///  - BYE (three copies), silence (8 s) and a node that dies without a word;
    ///  - paths between members: lan / direct / via host / none, verified after a delay, per pair;
    ///  - the home-network search.
    /// Deterministic: one FakeClock and one seeded random generator.
    /// </summary>
    public sealed class FakeNet : ITickable
    {
        public readonly FakeClock Clock;
        internal readonly object Gate = new object();
        private readonly Random rnd;
        private readonly List<FakeOverlay> nodes = new List<FakeOverlay>();
        private readonly List<Packet> flight = new List<Packet>();
        private readonly Queue<Action> events = new Queue<Action>();
        private readonly HashSet<string> blocked = new HashSet<string>();
        private readonly HashSet<string> noDirect = new HashSet<string>();
        private bool dispatching;
        private long order;
        private long nonce = 1000;
        private int nextId = 1;

        /// <summary>0-100: chance that any one datagram is lost.</summary>
        public double LossPercent;
        public int MinDelayMs = 1;
        public int MaxDelayMs = 3;
        /// <summary>0-100: chance that a datagram is held back up to ReorderExtraMs longer, so later ones overtake it.</summary>
        public double ReorderPercent;
        public int ReorderExtraMs = 80;
        /// <summary>How long two guests need to verify a direct path.</summary>
        public int DirectVerifyMs = 40;
        public int ViaHostVerifyMs = 120;
        /// <summary>True: events are also raised at the end of every overlay call, not only in Tick().</summary>
        public bool SyncEvents;
        public long SentCount;
        public long LostCount;

        public FakeNet(FakeClock clock, int seed)
        {
            Clock = clock;
            rnd = new Random(seed);
        }

        /// <summary>lanGroup -1 = alone behind its own router; nodes with the same group share a home network.</summary>
        public FakeOverlay CreateNode(int lanGroup)
        {
            lock (Gate)
            {
                int id = nextId++;
                IPEndPoint pub = new IPEndPoint(new IPAddress(new byte[] { 203, 0, 113, (byte)(lanGroup >= 0 ? 200 + lanGroup : id) }), Proto.OverlayPortFirst + (lanGroup >= 0 ? id % 16 : 0));
                IPEndPoint lan = new IPEndPoint(new IPAddress(new byte[] { 192, 168, (byte)(lanGroup >= 0 ? lanGroup : 100 + id % 100), (byte)(10 + id % 200) }), Proto.OverlayPortFirst);
                FakeOverlay node = new FakeOverlay(this, id, pub, lan, lanGroup);
                nodes.Add(node);
                return node;
            }
        }

        /// <summary>A fresh app at the same addresses (the old one is dead): what a restart looks like from outside.</summary>
        public FakeOverlay Restart(FakeOverlay old)
        {
            lock (Gate)
            {
                old.Dead = true;
                nodes.Remove(old);
                FakeOverlay node = new FakeOverlay(this, nextId++, old.PublicEndPoint, old.LanEndPoint, old.LanGroup);
                node.ProtocolVersion = old.ProtocolVersion;
                nodes.Add(node);
                return node;
            }
        }

        public void SetBlocked(FakeOverlay a, FakeOverlay b, bool on)
        {
            lock (Gate) { if (on) blocked.Add(PairKey(a, b)); else blocked.Remove(PairKey(a, b)); }
        }

        /// <summary>The pair cannot connect directly; it gets a path through the host instead.</summary>
        public void SetNoDirect(FakeOverlay a, FakeOverlay b, bool on)
        {
            lock (Gate) { if (on) noDirect.Add(PairKey(a, b)); else noDirect.Remove(PairKey(a, b)); }
        }

        public void Tick()
        {
            lock (Gate)
            {
                long now = Clock.NowMs;
                while (true)
                {
                    int best = -1;
                    for (int i = 0; i < flight.Count; i++)
                    {
                        Packet p = flight[i];
                        if (p.DueMs > now) continue;
                        if (best < 0 || p.DueMs < flight[best].DueMs || (p.DueMs == flight[best].DueMs && p.Order < flight[best].Order)) best = i;
                    }
                    if (best < 0) break;
                    Packet next = flight[best];
                    flight.RemoveAt(best);
                    if (!next.To.Dead && next.To.IsOpenLocked && !IsBlocked(next.From, next.To)) next.To.Receive(next, now);
                }
                FakeOverlay[] all = nodes.ToArray();
                for (int i = 0; i < all.Length; i++)
                {
                    if (!all[i].Dead) all[i].TickLocked(now);
                }
            }
            Dispatch();
        }

        // ---- used by the nodes (Gate held) ---------------------------------------------------------

        internal long NextNonce() { return ++nonce; }

        internal void Send(FakeOverlay from, FakeOverlay to, Packet p)
        {
            if (to == null || from.Dead) return;
            SentCount++;
            if (IsBlocked(from, to) || rnd.NextDouble() * 100.0 < LossPercent)
            {
                LostCount++;
                return;
            }
            int delay = MinDelayMs + (MaxDelayMs > MinDelayMs ? rnd.Next(MaxDelayMs - MinDelayMs + 1) : 0);
            if (ReorderPercent > 0 && rnd.NextDouble() * 100.0 < ReorderPercent) delay += rnd.Next(ReorderExtraMs + 1);
            p.From = from;
            p.To = to;
            p.DueMs = Clock.NowMs + delay;
            p.Order = ++order;
            flight.Add(p);
        }

        internal void Raise(Action action)
        {
            events.Enqueue(action);
        }

        internal bool IsBlocked(FakeOverlay a, FakeOverlay b)
        {
            return blocked.Contains(PairKey(a, b));
        }

        internal bool IsNoDirect(FakeOverlay a, FakeOverlay b)
        {
            return noDirect.Contains(PairKey(a, b));
        }

        internal FakeOverlay Resolve(IPEndPoint ep, FakeOverlay asker)
        {
            if (ep == null) return null;
            for (int i = 0; i < nodes.Count; i++)
            {
                FakeOverlay n = nodes[i];
                if (n == asker) continue;
                if (n.LanGroup >= 0 && n.LanGroup == asker.LanGroup && n.LanEndPoint.Equals(ep)) return n;
            }
            for (int i = 0; i < nodes.Count; i++)
            {
                FakeOverlay n = nodes[i];
                if (n == asker) continue;
                // Two nodes behind one router share the public address; from outside, only the first is reachable there.
                if (n.PublicEndPoint.Equals(ep) && (n.LanGroup < 0 || n.LanGroup != asker.LanGroup)) return n;
            }
            return null;
        }

        internal FakeOverlay[] NodesOnLan(FakeOverlay asker)
        {
            List<FakeOverlay> list = new List<FakeOverlay>();
            if (asker.LanGroup < 0) return list.ToArray();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (nodes[i] != asker && nodes[i].LanGroup == asker.LanGroup) list.Add(nodes[i]);
            }
            return list.ToArray();
        }

        /// <summary>Where a datagram from one node appears to come from at another.</summary>
        internal static IPEndPoint SourceSeenBy(FakeOverlay from, FakeOverlay at)
        {
            return from.LanGroup >= 0 && from.LanGroup == at.LanGroup ? from.LanEndPoint : from.PublicEndPoint;
        }

        internal void AfterCall()
        {
            if (SyncEvents) Dispatch();
        }

        private void Dispatch()
        {
            if (System.Threading.Monitor.IsEntered(Gate)) return;
            while (true)
            {
                Action a;
                lock (Gate)
                {
                    if (dispatching || events.Count == 0) return;
                    dispatching = true;
                    a = events.Dequeue();
                }
                try { a(); }
                finally { lock (Gate) { dispatching = false; } }
            }
        }

        private static string PairKey(FakeOverlay a, FakeOverlay b)
        {
            // By public endpoint and LAN endpoint, so a restarted node keeps its links' behaviour.
            string ka = a.PublicEndPoint + "/" + a.LanEndPoint;
            string kb = b.PublicEndPoint + "/" + b.LanEndPoint;
            return string.CompareOrdinal(ka, kb) < 0 ? ka + "|" + kb : kb + "|" + ka;
        }
    }

    internal enum PacketKind { Hello, Refuse, Joined, Control, Ack, Bye, LanAnswer }

    internal sealed class Packet
    {
        public PacketKind Kind;
        public FakeOverlay From;
        public FakeOverlay To;
        public long DueMs;
        public long Order;
        public long Nonce;
        public int Protocol;
        public int RoomBits;
        public string Json;
        public string Code;
        public string Text;
        public int Slot;        // sender slot (session packets) or slot given (JOINED)
        public int ToSlot;
        public int Epoch;       // sender epoch (session packets) or the guest's epoch (JOINED)
        public int PeerEpoch;   // receiver epoch (session packets) or the host's epoch (JOINED)
        public int Unit;
    }

    public sealed class FakeOverlay : IOverlay
    {
        private sealed class Unit
        {
            public int Number;
            public string Json;
            public long FirstSentMs;
            public long NextMs;
            public int IntervalMs;
        }

        private sealed class Peer
        {
            public int Slot;
            public int Epoch;
            public FakeOverlay Node;
            public IPEndPoint Observed;
            public LinkPath Path;
            public LinkPath Candidate;
            public long CandidateSinceMs = -1;
            public long LastHeardMs;
            public long AddedMs;
            public bool Confirmed;
            public int NextUnit = 1;
            public readonly List<Unit> Unacked = new List<Unit>();
            public readonly Queue<Unit> Backlog = new Queue<Unit>();
            public int Expected = 1;
            public readonly Dictionary<int, string> Buffer = new Dictionary<int, string>();
        }

        private sealed class HelloEntry
        {
            public FakeOverlay Node;
            public long Nonce;
            public Packet Answer;
        }

        private sealed class FailEntry
        {
            public readonly Queue<long> Times = new Queue<long>();
            public long BannedUntilMs = -1;
            public long LastVersionRefuseMs = -100000;
        }

        private readonly FakeNet net;
        public readonly int Id;
        public readonly IPEndPoint PublicEndPoint;
        public readonly IPEndPoint LanEndPoint;
        public readonly int LanGroup;
        /// <summary>Set to another number to play "a different version of the online mod".</summary>
        public int ProtocolVersion = Proto.ProtocolVersion;
        /// <summary>Test hook: a broken overlay that takes BeginJoin and then never says anything.</summary>
        public bool NeverAnswerJoin;
        /// <summary>The node has died without a word: it sends nothing, hears nothing, raises nothing.</summary>
        internal bool Dead;
        /// <summary>Every call the room logic made, in order, for tests that check ordering ("SetPeers 1,2", "SetMatch 3", "SendControl 2 room").</summary>
        public readonly List<string> Calls = new List<string>();

        private bool open;
        private bool hosting;
        private int roomBits;
        private int mySlot = -1;
        private int myEpoch;
        private int match;
        private string announcement;
        private readonly Dictionary<int, Peer> peers = new Dictionary<int, Peer>();

        private bool joining;
        private long joinNonce;
        private int joinBits;
        private string joinHello;
        private long joinStartMs;
        private long lastHelloMs;
        private readonly List<FakeOverlay> joinTargets = new List<FakeOverlay>();

        private long nextRequestId = 1;
        private readonly Dictionary<string, HelloEntry> hellos = new Dictionary<string, HelloEntry>();
        private readonly Dictionary<long, HelloEntry> pending = new Dictionary<long, HelloEntry>();
        private readonly Dictionary<int, FailEntry> fails = new Dictionary<int, FailEntry>();

        public event Action<HelloRequest> HelloReceived;
        public event Action<JoinResult> JoinCompleted;
        public event ControlHandler ControlReceived;
        public event Action<int, string> PeerLost;
        public event Action<int, LinkPath> PathChanged;
        public event Action<LanRoom> LanRoomFound;
        public event PeerFrameHandler FrameReceived { add { } remove { } }
        public event Action<ConnectionReport> ConnectionTestCompleted { add { } remove { } }

        internal FakeOverlay(FakeNet net, int id, IPEndPoint publicEndPoint, IPEndPoint lanEndPoint, int lanGroup)
        {
            this.net = net;
            Id = id;
            PublicEndPoint = publicEndPoint;
            LanEndPoint = lanEndPoint;
            LanGroup = lanGroup;
        }

        internal bool IsOpenLocked { get { return open; } }

        private void Note(string call)
        {
            lock (Calls) { Calls.Add(call); }
        }

        /// <summary>Test hook: die without saying goodbye.</summary>
        public void Kill()
        {
            lock (net.Gate) { Dead = true; }
        }

        public int PeerCount { get { lock (net.Gate) { return peers.Count; } } }
        public bool IsHosting { get { lock (net.Gate) { return hosting; } } }
        public string Announcement { get { lock (net.Gate) { return announcement; } } }

        // ---- socket -------------------------------------------------------------------------------

        public void Open(OverlayOptions options)
        {
            lock (net.Gate) { open = true; }
        }

        public void Close()
        {
            lock (net.Gate)
            {
                LeaveLocked();
                open = false;
            }
            net.AfterCall();
        }

        public bool IsOpen { get { lock (net.Gate) { return open; } } }
        public IPEndPoint LocalEndPoint { get { lock (net.Gate) { return open ? LanEndPoint : null; } } }

        public void BeginConnectionTest() { }
        public ConnectionReport LastConnectionReport { get { return null; } }
        public void ReleasePortMapping() { }
        public void SendFrame(int targetMask, byte[] frame, bool duplicate) { }
        public void Dispose() { Close(); }
        public OverlayCounters GetCounters() { return new OverlayCounters(); }
        public void Tick() { }

        // ---- home network ----------------------------------------------------------------------------

        public void SetLanAnnouncement(string jsonOrNull)
        {
            lock (net.Gate)
            {
                Note("SetLanAnnouncement " + (jsonOrNull == null ? "null" : "json"));
                announcement = jsonOrNull;
            }
        }

        public void BeginLanSearch()
        {
            lock (net.Gate)
            {
                Note("BeginLanSearch");
                if (Dead || !open) return;
                FakeOverlay[] others = net.NodesOnLan(this);
                for (int i = 0; i < others.Length; i++)
                {
                    FakeOverlay n = others[i];
                    if (n.Dead || !n.open || n.announcement == null || n.ProtocolVersion != ProtocolVersion) continue;
                    Packet p = new Packet();
                    p.Kind = PacketKind.LanAnswer;
                    p.Json = n.announcement;
                    net.Send(n, this, p);
                }
            }
            net.AfterCall();
        }

        // ---- handshake, host side ------------------------------------------------------------------------

        public void StartHosting(HostingInfo info)
        {
            if (info == null) throw new ArgumentNullException("info");
            if (info.RoomSecret == null || info.RoomSecret.Length != 32) throw new ArgumentException("The room secret must be 32 bytes.");
            lock (net.Gate)
            {
                Note("StartHosting");
                if (!open) throw new InvalidOperationException("closed");
                hosting = true;
                roomBits = info.RoomBits;
                mySlot = Proto.HostSlot;
                myEpoch = info.HostEpoch;
                peers.Clear();
                hellos.Clear();
                pending.Clear();
                fails.Clear();
            }
        }

        public void AcceptHello(HelloRequest request, int slot, int epoch, string joinedJson)
        {
            lock (net.Gate)
            {
                Note("AcceptHello " + slot);
                HelloEntry entry;
                if (request == null || !hosting || !pending.TryGetValue(request.Id, out entry) || entry.Answer != null) return;
                pending.Remove(request.Id);
                long now = net.Clock.NowMs;
                Peer p = new Peer();
                p.Slot = slot;
                p.Epoch = epoch;
                p.Node = entry.Node;
                p.Observed = FakeNet.SourceSeenBy(entry.Node, this);
                p.Path = DirectKind(entry.Node);
                p.AddedMs = now;
                p.LastHeardMs = now;
                peers[slot] = p;
                Packet a = new Packet();
                a.Kind = PacketKind.Joined;
                a.Nonce = entry.Nonce;
                a.Protocol = ProtocolVersion;
                a.Slot = slot;
                a.Epoch = epoch;
                a.PeerEpoch = myEpoch;
                a.Json = joinedJson;
                entry.Answer = a;
                net.Send(this, entry.Node, Copy(a));
            }
            net.AfterCall();
        }

        public void RefuseHello(HelloRequest request, string refuseCode, string text)
        {
            lock (net.Gate)
            {
                Note("RefuseHello " + refuseCode);
                HelloEntry entry;
                if (request == null || !pending.TryGetValue(request.Id, out entry) || entry.Answer != null) return;
                pending.Remove(request.Id);
                Packet a = new Packet();
                a.Kind = PacketKind.Refuse;
                a.Nonce = entry.Nonce;
                a.Protocol = ProtocolVersion;
                a.Code = refuseCode;
                a.Text = text;
                entry.Answer = a;
                net.Send(this, entry.Node, Copy(a));
            }
            net.AfterCall();
        }

        // ---- handshake, guest side --------------------------------------------------------------------------

        public void BeginJoin(JoinTarget target, string helloJson)
        {
            if (target == null) throw new ArgumentNullException("target");
            lock (net.Gate)
            {
                Note("BeginJoin " + target.EndPoints.Length);
                if (!open) throw new InvalidOperationException("closed");
                joining = true;
                joinNonce = net.NextNonce();
                joinBits = target.RoomBits;
                joinHello = helloJson;
                joinStartMs = net.Clock.NowMs;
                joinTargets.Clear();
                for (int i = 0; i < target.EndPoints.Length; i++)
                {
                    FakeOverlay n = net.Resolve(target.EndPoints[i], this);
                    if (n != null && !joinTargets.Contains(n)) joinTargets.Add(n);
                }
                SendHellos();
            }
            net.AfterCall();
        }

        public void CancelJoin()
        {
            lock (net.Gate)
            {
                Note("CancelJoin");
                if (!joining) return;
                joining = false;
                JoinResult r = new JoinResult();
                r.Outcome = JoinOutcome.Cancelled;
                RaiseJoin(r);
            }
            net.AfterCall();
        }

        private void SendHellos()
        {
            lastHelloMs = net.Clock.NowMs;
            for (int i = 0; i < joinTargets.Count; i++)
            {
                Packet p = new Packet();
                p.Kind = PacketKind.Hello;
                p.Nonce = joinNonce;
                p.Protocol = ProtocolVersion;
                p.RoomBits = joinBits;
                p.Json = joinHello;
                net.Send(this, joinTargets[i], p);
            }
        }

        // ---- session ---------------------------------------------------------------------------------------------

        public int MySlot { get { lock (net.Gate) { return mySlot; } } }
        public int Match { get { lock (net.Gate) { return match; } } }
        public int MyEpoch { get { lock (net.Gate) { return myEpoch; } } }

        public void SetPeers(PeerInfo[] list)
        {
            lock (net.Gate)
            {
                StringBuilder sb = new StringBuilder("SetPeers");
                for (int i = 0; list != null && i < list.Length; i++) sb.Append(i == 0 ? " " : ",").Append(list[i].Slot);
                Note(sb.ToString());
                if (mySlot < 0 || list == null) return;
                long now = net.Clock.NowMs;
                List<int> gone = new List<int>();
                foreach (KeyValuePair<int, Peer> pair in peers)
                {
                    bool keep = false;
                    for (int i = 0; i < list.Length; i++)
                    {
                        if (list[i].Slot == pair.Key && list[i].Epoch == pair.Value.Epoch) keep = true;
                    }
                    if (!keep && !(mySlot != Proto.HostSlot && pair.Key == Proto.HostSlot)) gone.Add(pair.Key);
                }
                for (int i = 0; i < gone.Count; i++) peers.Remove(gone[i]);
                for (int i = 0; i < list.Length; i++)
                {
                    PeerInfo info = list[i];
                    if (info.Slot == mySlot) continue;
                    Peer known;
                    if (peers.TryGetValue(info.Slot, out known))
                    {
                        // Same member, newer endpoint list: try the new ones if the old ones led nowhere.
                        for (int k = 0; info.EndPoints != null && k < info.EndPoints.Length && known.Node == null; k++)
                        {
                            known.Node = net.Resolve(info.EndPoints[k], this);
                        }
                        continue;
                    }
                    Peer p = new Peer();
                    p.Slot = info.Slot;
                    p.Epoch = info.Epoch;
                    p.AddedMs = now;
                    p.LastHeardMs = now;
                    for (int k = 0; info.EndPoints != null && k < info.EndPoints.Length && p.Node == null; k++)
                    {
                        p.Node = net.Resolve(info.EndPoints[k], this);
                    }
                    peers[info.Slot] = p;
                }
            }
            net.AfterCall();
        }

        public void SetMatch(int newMatch)
        {
            lock (net.Gate)
            {
                Note("SetMatch " + newMatch);
                match = newMatch;
            }
        }

        public void SetLobby(bool inLobby)
        {
        }

        public void LeaveSession()
        {
            lock (net.Gate)
            {
                Note("LeaveSession");
                LeaveLocked();
            }
            net.AfterCall();
        }

        private void LeaveLocked()
        {
            if (mySlot >= 0)
            {
                foreach (KeyValuePair<int, Peer> pair in peers)
                {
                    Peer p = pair.Value;
                    if (p.Node == null) continue;
                    for (int i = 0; i < Proto.ByeRepeat; i++)
                    {
                        Packet bye = new Packet();
                        bye.Kind = PacketKind.Bye;
                        bye.Slot = mySlot;
                        bye.ToSlot = p.Slot;
                        bye.Epoch = myEpoch;
                        bye.PeerEpoch = p.Epoch;
                        net.Send(this, p.Node, bye);
                    }
                }
            }
            peers.Clear();
            hosting = false;
            mySlot = -1;
            myEpoch = 0;
            hellos.Clear();
            pending.Clear();
        }

        public bool SendControl(int toSlot, string json)
        {
            bool ok;
            lock (net.Gate)
            {
                string type = "?";
                JsonObject o;
                if (Json.TryParseObject(json, out o)) type = o.GetString("t", "?");
                Note("SendControl " + toSlot + " " + type);
                Peer p;
                ok = false;
                if (!Dead && mySlot >= 0 && json != null && peers.TryGetValue(toSlot, out p)
                    && (mySlot == Proto.HostSlot || toSlot == Proto.HostSlot)
                    && Encoding.UTF8.GetByteCount(json) <= Proto.ControlMaxMessageBytes)
                {
                    Unit u = new Unit();
                    u.Number = p.NextUnit++;
                    u.Json = json;
                    u.FirstSentMs = -1;
                    if (p.Unacked.Count < Proto.ControlWindow)
                    {
                        p.Unacked.Add(u);
                        Transmit(p, u, net.Clock.NowMs);
                    }
                    else
                    {
                        p.Backlog.Enqueue(u);
                    }
                    ok = true;
                }
            }
            net.AfterCall();
            return ok;
        }

        private void Transmit(Peer p, Unit u, long now)
        {
            if (u.FirstSentMs < 0)
            {
                u.FirstSentMs = now;
                u.IntervalMs = Proto.ControlRetransmitFirstMs;
            }
            else
            {
                u.IntervalMs = Math.Min(u.IntervalMs * 2, Proto.ControlRetransmitMaxMs);
            }
            u.NextMs = now + u.IntervalMs;
            Packet c = new Packet();
            c.Kind = PacketKind.Control;
            c.Slot = mySlot;
            c.ToSlot = p.Slot;
            c.Epoch = myEpoch;
            c.PeerEpoch = p.Epoch;
            c.Unit = u.Number;
            c.Json = u.Json;
            net.Send(this, p.Node, c);
        }

        public LinkStats GetLinkStats(int slot)
        {
            lock (net.Gate)
            {
                Peer p;
                if (!peers.TryGetValue(slot, out p)) return null;
                LinkStats s = new LinkStats();
                s.Slot = slot;
                s.Path = p.Path;
                s.Verified = p.Path != LinkPath.None;
                if (s.Verified)
                {
                    // A little movement, so "numbers only" changes happen.
                    s.RttMs = net.MinDelayMs + net.MaxDelayMs + (int)((net.Clock.NowMs / 700 + slot + mySlot) % 4);
                    s.JitterMs = 1;
                    s.LossPercent = (int)net.LossPercent;
                }
                s.LastHeardMs = p.LastHeardMs;
                return s;
            }
        }

        public LinkStats[] GetAllLinkStats()
        {
            int[] slots;
            lock (net.Gate)
            {
                slots = new int[peers.Count];
                peers.Keys.CopyTo(slots, 0);
            }
            List<LinkStats> list = new List<LinkStats>();
            for (int i = 0; i < slots.Length; i++)
            {
                LinkStats s = GetLinkStats(slots[i]);
                if (s != null) list.Add(s);
            }
            return list.ToArray();
        }

        public IPEndPoint GetObservedEndPoint(int slot)
        {
            lock (net.Gate)
            {
                Peer p;
                return peers.TryGetValue(slot, out p) ? p.Observed : null;
            }
        }

        // ---- the network side (Gate held) ----------------------------------------------------------------------------

        internal void Receive(Packet p, long now)
        {
            switch (p.Kind)
            {
                case PacketKind.Hello: OnHelloPacket(p, now); break;
                case PacketKind.Refuse:
                    if (joining && p.Nonce == joinNonce)
                    {
                        joining = false;
                        JoinResult refused = new JoinResult();
                        refused.Outcome = JoinOutcome.Refused;
                        refused.RefuseCode = p.Code;
                        refused.RefuseText = p.Text;
                        refused.HostProtocol = p.Protocol;
                        RaiseJoin(refused);
                    }
                    break;
                case PacketKind.Joined:
                    if (joining && p.Nonce == joinNonce)
                    {
                        joining = false;
                        mySlot = p.Slot;
                        myEpoch = p.Epoch;
                        peers.Clear();
                        Peer host = new Peer();
                        host.Slot = Proto.HostSlot;
                        host.Epoch = p.PeerEpoch;
                        host.Node = p.From;
                        host.Observed = FakeNet.SourceSeenBy(p.From, this);
                        host.Path = DirectKind(p.From);
                        host.Confirmed = true;
                        host.AddedMs = now;
                        host.LastHeardMs = now;
                        peers[Proto.HostSlot] = host;
                        JoinResult r = new JoinResult();
                        r.Outcome = JoinOutcome.Joined;
                        r.Slot = p.Slot;
                        r.Epoch = p.Epoch;
                        r.HostEpoch = p.PeerEpoch;
                        r.JoinedJson = p.Json;
                        RaiseJoin(r);
                    }
                    break;
                case PacketKind.Control: OnControlPacket(p, now); break;
                case PacketKind.Ack:
                {
                    Peer peer = SessionPeer(p);
                    if (peer == null) break;
                    for (int i = peer.Unacked.Count - 1; i >= 0; i--)
                    {
                        if (peer.Unacked[i].Number <= p.Unit) peer.Unacked.RemoveAt(i);
                    }
                    while (peer.Backlog.Count > 0 && peer.Unacked.Count < Proto.ControlWindow)
                    {
                        Unit u = peer.Backlog.Dequeue();
                        peer.Unacked.Add(u);
                        Transmit(peer, u, now);
                    }
                    break;
                }
                case PacketKind.Bye:
                {
                    Peer peer = SessionPeer(p);
                    if (peer == null) break;
                    peers.Remove(peer.Slot);
                    RaisePeerLost(peer.Slot, "bye");
                    break;
                }
                case PacketKind.LanAnswer:
                {
                    LanRoom room = new LanRoom();
                    room.From = p.From.LanEndPoint;
                    room.Json = p.Json;
                    Action<LanRoom> handler = LanRoomFound;
                    if (handler != null) net.Raise(delegate { handler(room); });
                    break;
                }
                default: break;
            }
        }

        /// <summary>The peer a session packet is from, if its slot and both epochs are the current ones ("the keys fit").</summary>
        private Peer SessionPeer(Packet p)
        {
            Peer peer;
            if (mySlot < 0 || p.ToSlot != mySlot || p.PeerEpoch != myEpoch) return null;
            if (!peers.TryGetValue(p.Slot, out peer) || peer.Epoch != p.Epoch) return null;
            if (peer.Node != null && peer.Node != p.From) return null;
            return peer;
        }

        private void OnControlPacket(Packet p, long now)
        {
            Peer peer = SessionPeer(p);
            if (peer == null) return;
            peer.LastHeardMs = now;
            peer.Confirmed = true;
            if (p.Unit == peer.Expected)
            {
                Deliver(peer, p.Json);
                peer.Expected++;
                string next;
                while (peer.Buffer.TryGetValue(peer.Expected, out next))
                {
                    peer.Buffer.Remove(peer.Expected);
                    Deliver(peer, next);
                    peer.Expected++;
                }
            }
            else if (p.Unit > peer.Expected && peer.Buffer.Count < 64)
            {
                peer.Buffer[p.Unit] = p.Json;
            }
            Packet ack = new Packet();
            ack.Kind = PacketKind.Ack;
            ack.Slot = mySlot;
            ack.ToSlot = peer.Slot;
            ack.Epoch = myEpoch;
            ack.PeerEpoch = peer.Epoch;
            ack.Unit = peer.Expected - 1;
            net.Send(this, p.From, ack);
        }

        private void Deliver(Peer peer, string json)
        {
            ControlHandler handler = ControlReceived;
            int slot = peer.Slot;
            if (handler != null) net.Raise(delegate { handler(slot, json); });
        }

        private void OnHelloPacket(Packet p, long now)
        {
            if (!hosting) return;
            FailEntry fail;
            if (!fails.TryGetValue(p.From.Id, out fail))
            {
                fail = new FailEntry();
                fails[p.From.Id] = fail;
            }
            if (fail.BannedUntilMs >= 0 && now < fail.BannedUntilMs) return;
            if (p.Protocol != ProtocolVersion)
            {
                if (now - fail.LastVersionRefuseMs >= 1000)
                {
                    fail.LastVersionRefuseMs = now;
                    SendRefuse(p, RefuseCode.Version, "");
                }
                return;
            }
            if (p.RoomBits != roomBits)
            {
                while (fail.Times.Count > 0 && now - fail.Times.Peek() >= Proto.HelloFailureWindowMs) fail.Times.Dequeue();
                fail.Times.Enqueue(now);
                if (fail.Times.Count >= Proto.HelloFailuresPerWindow)
                {
                    fail.BannedUntilMs = now + Proto.HelloBanMs;
                    fail.Times.Clear();
                    SendRefuse(p, RefuseCode.Rate, "");
                }
                else
                {
                    SendRefuse(p, RefuseCode.BadCode, "");
                }
                return;
            }
            string key = p.From.Id + ":" + p.Nonce;
            HelloEntry entry;
            if (hellos.TryGetValue(key, out entry))
            {
                if (entry.Answer != null) net.Send(this, entry.Node, Copy(entry.Answer));
                return;
            }
            entry = new HelloEntry();
            entry.Node = p.From;
            entry.Nonce = p.Nonce;
            hellos[key] = entry;
            HelloRequest request = new HelloRequest();
            request.Id = nextRequestId++;
            request.Json = p.Json;
            request.From = FakeNet.SourceSeenBy(p.From, this);
            pending[request.Id] = entry;
            Action<HelloRequest> handler = HelloReceived;
            if (handler != null) net.Raise(delegate { handler(request); });
        }

        private void SendRefuse(Packet hello, string refuseCode, string text)
        {
            Packet a = new Packet();
            a.Kind = PacketKind.Refuse;
            a.Nonce = hello.Nonce;
            a.Protocol = ProtocolVersion;
            a.Code = refuseCode;
            a.Text = text;
            net.Send(this, hello.From, a);
        }

        internal void TickLocked(long now)
        {
            if (!open) return;
            if (joining && !NeverAnswerJoin)
            {
                if (now - joinStartMs >= Proto.JoinTimeoutMs)
                {
                    joining = false;
                    JoinResult r = new JoinResult();
                    r.Outcome = JoinOutcome.NoAnswer;
                    RaiseJoin(r);
                }
                else if (now - lastHelloMs >= Proto.HelloRetransmitMs)
                {
                    SendHellos();
                }
            }
            if (mySlot < 0) return;

            int[] slots = new int[peers.Count];
            peers.Keys.CopyTo(slots, 0);
            Array.Sort(slots);
            for (int i = 0; i < slots.Length; i++)
            {
                Peer p;
                if (!peers.TryGetValue(slots[i], out p)) continue;
                bool star = mySlot == Proto.HostSlot || p.Slot == Proto.HostSlot;
                bool mutual = IsMutual(p);

                if (star)
                {
                    if (mutual && !net.IsBlocked(this, p.Node))
                    {
                        p.LastHeardMs = now;
                        p.Confirmed = true;
                    }
                    bool unconfirmed = mySlot == Proto.HostSlot && !p.Confirmed && now - p.AddedMs >= Proto.JoinConfirmMs;
                    if (unconfirmed || now - p.LastHeardMs >= Proto.PeerSilenceMs)
                    {
                        peers.Remove(p.Slot);
                        RaisePeerLost(p.Slot, "silent");
                        continue;
                    }
                    bool gaveUp = false;
                    for (int k = 0; k < p.Unacked.Count; k++)
                    {
                        Unit u = p.Unacked[k];
                        if (now - u.FirstSentMs >= Proto.ControlGiveUpMs) { gaveUp = true; break; }
                        if (now >= u.NextMs) Transmit(p, u, now);
                    }
                    if (gaveUp)
                    {
                        peers.Remove(p.Slot);
                        RaisePeerLost(p.Slot, "control");
                    }
                    continue;
                }

                // Guest to guest: find a path.
                LinkPath want = LinkPath.None;
                if (p.Node == null)
                {
                    // None of its endpoints can be reached from here (it sits behind the host's router, say):
                    // the only way is through the host, if the host has both of us.
                    FakeOverlay other = ViaHostNode(p);
                    if (other != null && !net.IsBlocked(this, other)) want = LinkPath.ViaHost;
                }
                else if (mutual && !net.IsBlocked(this, p.Node))
                {
                    if (net.IsNoDirect(this, p.Node))
                    {
                        Peer host;
                        if (peers.TryGetValue(Proto.HostSlot, out host) && host.Node != null && !host.Node.Dead) want = LinkPath.ViaHost;
                    }
                    else
                    {
                        want = DirectKind(p.Node);
                    }
                }
                if (want == LinkPath.None)
                {
                    p.CandidateSinceMs = -1;
                    SetPath(p, LinkPath.None);
                }
                else
                {
                    p.LastHeardMs = now;
                    if (p.CandidateSinceMs < 0 || p.Candidate != want)
                    {
                        p.Candidate = want;
                        p.CandidateSinceMs = now;
                    }
                    int need = want == LinkPath.ViaHost ? net.ViaHostVerifyMs : net.DirectVerifyMs;
                    if (now - p.CandidateSinceMs >= need) SetPath(p, want);
                }
            }
        }

        /// <summary>The other end is alive, is who I think it is, and thinks the same of me.</summary>
        private bool IsMutual(Peer p)
        {
            FakeOverlay other = p.Node;
            if (other == null || other.Dead || !other.open) return false;
            if (other.mySlot != p.Slot || other.myEpoch != p.Epoch) return false;
            Peer back;
            if (!other.peers.TryGetValue(mySlot, out back)) return false;
            return back.Epoch == myEpoch && (back.Node == this || back.Node == null);
        }

        /// <summary>The node the host knows under that slot and epoch, when that node also lists me.</summary>
        private FakeOverlay ViaHostNode(Peer p)
        {
            Peer host;
            if (!peers.TryGetValue(Proto.HostSlot, out host) || host.Node == null || host.Node.Dead) return null;
            Peer there;
            if (!host.Node.peers.TryGetValue(p.Slot, out there) || there.Epoch != p.Epoch || there.Node == null) return null;
            FakeOverlay other = there.Node;
            if (other.Dead || !other.open || other.mySlot != p.Slot || other.myEpoch != p.Epoch) return null;
            Peer back;
            if (!other.peers.TryGetValue(mySlot, out back) || back.Epoch != myEpoch) return null;
            return other;
        }

        private LinkPath DirectKind(FakeOverlay other)
        {
            return LanGroup >= 0 && other.LanGroup == LanGroup ? LinkPath.Lan : LinkPath.Direct;
        }

        private void SetPath(Peer p, LinkPath path)
        {
            if (p.Path == path) return;
            p.Path = path;
            Action<int, LinkPath> handler = PathChanged;
            int slot = p.Slot;
            if (handler != null) net.Raise(delegate { handler(slot, path); });
        }

        private void RaisePeerLost(int slot, string reason)
        {
            Action<int, string> handler = PeerLost;
            if (handler != null) net.Raise(delegate { handler(slot, reason); });
        }

        private void RaiseJoin(JoinResult r)
        {
            Action<JoinResult> handler = JoinCompleted;
            if (handler != null) net.Raise(delegate { handler(r); });
        }

        private static Packet Copy(Packet p)
        {
            Packet c = new Packet();
            c.Kind = p.Kind;
            c.Nonce = p.Nonce;
            c.Protocol = p.Protocol;
            c.RoomBits = p.RoomBits;
            c.Json = p.Json;
            c.Code = p.Code;
            c.Text = p.Text;
            c.Slot = p.Slot;
            c.ToSlot = p.ToSlot;
            c.Epoch = p.Epoch;
            c.PeerEpoch = p.PeerEpoch;
            c.Unit = p.Unit;
            return c;
        }
    }
}
