using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Ddo.Tests.Reference
{
    /// <summary>
    /// The keys of one direction of one pair with the AES and HMAC objects kept alive, so sealing
    /// a datagram does not rebuild them each time. Produces exactly the bytes of
    /// OverlayCrypto.SealSession / OpenSession (the rig self-test compares them).
    /// </summary>
    public sealed class PairCipher : IDisposable
    {
        private readonly AesManaged aes;
        private readonly ICryptoTransform ecb;
        private readonly HMACSHA256 mac;
        private readonly byte[] counters = new byte[16 * 96];
        private readonly byte[] stream = new byte[16 * 96];

        public PairCipher(KeyPair keys)
        {
            aes = new AesManaged();
            aes.Mode = CipherMode.ECB;
            aes.Padding = PaddingMode.None;
            aes.KeySize = 256;
            aes.Key = keys.EncKey;
            ecb = aes.CreateEncryptor();
            mac = new HMACSHA256(keys.MacKey);
        }

        private void Xor(byte[] nonce, int nonceOffset, byte[] data, int offset, int count)
        {
            if (count <= 0) return;
            int blocks = (count + 15) / 16;
            for (int i = 0; i < blocks; i++)
            {
                Buffer.BlockCopy(nonce, nonceOffset, counters, i * 16, 8);
                counters[i * 16 + 8] = 0; counters[i * 16 + 9] = 0; counters[i * 16 + 10] = 0; counters[i * 16 + 11] = 0;
                Bytes.WriteU32(counters, i * 16 + 12, (uint)i);
            }
            ecb.TransformBlock(counters, 0, blocks * 16, stream, 0);
            for (int i = 0; i < count; i++) data[offset + i] ^= stream[i];
        }

        public byte[] Seal(byte[] header, byte[] payload, int offset, int count)
        {
            byte[] d = new byte[Wire.HeaderBytes + count + Wire.TagBytes];
            Buffer.BlockCopy(header, 0, d, 0, Wire.HeaderBytes);
            if (count > 0) Buffer.BlockCopy(payload, offset, d, Wire.HeaderBytes, count);
            Xor(d, Wire.OffSequence, d, Wire.HeaderBytes, count);
            byte[] tag = mac.ComputeHash(d, 0, Wire.HeaderBytes + count);
            Buffer.BlockCopy(tag, 0, d, Wire.HeaderBytes + count, Wire.TagBytes);
            return d;
        }

        /// <summary>True if the tag is right. Does not decrypt.</summary>
        public bool Check(byte[] d)
        {
            if (d == null || d.Length < Wire.HeaderBytes + Wire.TagBytes) return false;
            int count = d.Length - Wire.HeaderBytes - Wire.TagBytes;
            byte[] tag = mac.ComputeHash(d, 0, Wire.HeaderBytes + count);
            return Bytes.SameConstantTime(tag, 0, d, Wire.HeaderBytes + count, Wire.TagBytes);
        }

        public byte[] Decrypt(byte[] d)
        {
            int count = d.Length - Wire.HeaderBytes - Wire.TagBytes;
            byte[] p = Bytes.Slice(d, Wire.HeaderBytes, count);
            Xor(d, Wire.OffSequence, p, 0, count);
            return p;
        }

        public void Dispose()
        {
            ecb.Dispose();
            aes.Dispose();
            mac.Dispose();
        }
    }

    /// <summary>
    /// Reference fake of the NetOverlay package, written from CONTRACTS.md sections 4, 5 and 6 by
    /// the test-rig builder so the rig can run before the product overlay exists. It follows the
    /// documented wire format, but it is unreviewed, simplified where the document allows a choice,
    /// and is NOT the product. One lock; events are raised outside it.
    /// </summary>
    public sealed class RefOverlay : IOverlay
    {
        private sealed class PingRecord
        {
            public uint Id;
            public long SentMs;
            public IPEndPoint To;
            public bool ViaHost;
        }

        private sealed class ControlUnit
        {
            public uint Number;
            public byte Flags;
            public byte[] Data;
            public long FirstSentMs;
            public long LastSentMs;
            public int IntervalMs;
        }

        private sealed class Peer
        {
            public int Slot;
            public int Epoch;
            public List<IPEndPoint> Candidates = new List<IPEndPoint>();
            /// <summary>Where datagrams for this peer go when the path is direct.</summary>
            public IPEndPoint Endpoint;
            public LinkPath Path;
            public PairCipher Tx;
            public PairCipher Rx;
            public ulong TxSeq;
            public ulong RxHighest;
            public ulong RxMaskLow;
            public ulong RxMaskHigh;
            public long UniqueReceived;
            public long AddedMs;
            public long LastHeardMs;
            public bool Confirmed;
            public bool Dead;
            public bool SilentReported;
            public bool IsHostLink;
            public long PunchStartMs;
            public long LastPunchMs = -1;
            public long LastRelayTryMs = -1;
            public long LastPingMs = -1;
            public long LastPongMs = -1;
            public uint NextPingId = 1;
            public List<PingRecord> Pings = new List<PingRecord>();
            public int RttMs = -1;
            public int JitterMs;
            public long FramesSent;
            public long FramesReceived;
            public long RepeatsDropped;
            public uint NextUnit = 1;
            public List<ControlUnit> Unacked = new List<ControlUnit>();
            public Queue<ControlUnit> Waiting = new Queue<ControlUnit>();
            public uint RxCumulative;
            public Dictionary<uint, ControlUnit> RxPending = new Dictionary<uint, ControlUnit>();
            public MemoryStream Assembling;
            public Queue<long[]> LossSamples = new Queue<long[]>();
            public long LastLossSampleMs = -1;
            public int LossPercent;
        }

        private sealed class PendingHello
        {
            public IPEndPoint From;
            public byte[] Nonce;
            public string Key;
        }

        private sealed class Answered
        {
            public byte[] Bytes;
            public long AtMs;
        }

        private readonly object gate = new object();
        private readonly INetworkEnvironment environment;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly RandomNumberGenerator rng = RandomNumberGenerator.Create();
        private readonly Dictionary<int, Peer> peers = new Dictionary<int, Peer>();
        private readonly OverlayCounters counters = new OverlayCounters();
        private List<Action> after = new List<Action>();
        private ITransport transport;
        private IStun stun;
        private bool testRunning;
        private bool portMapped;
        private int mappedPort;
        private ConnectionReport lastReport;

        private int mySlot = -1;
        private int myEpoch;
        private byte[] secret;
        private int match;
        private bool hosting;
        private KeyPair hostJoinKeys;
        private long nextHelloId = 1;
        private readonly Dictionary<long, PendingHello> pendingHellos = new Dictionary<long, PendingHello>();
        private readonly Dictionary<string, Answered> answered = new Dictionary<string, Answered>();
        private readonly Dictionary<string, List<long>> helloFailures = new Dictionary<string, List<long>>();
        private readonly Dictionary<string, long> bannedUntil = new Dictionary<string, long>();
        private readonly Dictionary<string, long> lastVersionRefuse = new Dictionary<string, long>();

        private bool joining;
        private JoinTarget joinTarget;
        private KeyPair joinKeys;
        private byte[] joinNonce;
        private byte[] helloBytes;
        private long joinStartMs;
        private long lastHelloMs;

        private string announcement;
        private readonly List<long> lanAnswerTimes = new List<long>();
        private byte[] lanNonce;
        private long lanSearchUntilMs = -1;

        public RefOverlay(INetworkEnvironment environment, IClock clock, ILog log)
        {
            if (environment == null) throw new ArgumentNullException("environment");
            if (clock == null) throw new ArgumentNullException("clock");
            this.environment = environment;
            this.clock = clock;
            this.log = log;
        }

        public event PeerFrameHandler FrameReceived;
        public event Action<ConnectionReport> ConnectionTestCompleted;
        public event Action<LanRoom> LanRoomFound;
        public event Action<HelloRequest> HelloReceived;
        public event Action<JoinResult> JoinCompleted;
        public event ControlHandler ControlReceived;
        public event Action<int, string> PeerLost;
        public event Action<int, LinkPath> PathChanged;

        // ---- plumbing -----------------------------------------------------------------------------

        private void Flush()
        {
            List<Action> run;
            lock (gate)
            {
                if (after.Count == 0) return;
                run = after;
                after = new List<Action>();
            }
            for (int i = 0; i < run.Count; i++) run[i]();
        }

        private byte[] RandomBytes(int n)
        {
            byte[] b = new byte[n];
            rng.GetBytes(b);
            return b;
        }

        private static string AddressKey(IPEndPoint ep)
        {
            return ep.Address.ToString();
        }

        private void SendRaw(byte[] d, IPEndPoint to)
        {
            if (transport == null || to == null) return;
            counters.DatagramsSent++;
            transport.Send(d, 0, d.Length, to);
        }

        // ---- socket -------------------------------------------------------------------------------

        public void Open(OverlayOptions options)
        {
            if (options == null) options = new OverlayOptions();
            ITransport t = environment.OpenTransport(options.BindAddress, options.PreferredPort, options.PortCount);
            lock (gate)
            {
                transport = t;
                stun = environment.CreateStun();
            }
            t.Received += OnDatagram;
            t.Start();
            log.App("overlay", "The network socket is open.");
        }

        public void Close()
        {
            LeaveSession();
            ReleasePortMapping();
            ITransport t;
            lock (gate)
            {
                t = transport;
                transport = null;
            }
            if (t != null)
            {
                t.Received -= OnDatagram;
                t.Dispose();
            }
        }

        public bool IsOpen { get { lock (gate) { return transport != null; } } }
        public IPEndPoint LocalEndPoint { get { lock (gate) { return transport == null ? null : transport.LocalEndPoint; } } }
        public void Dispose() { Close(); }

        // ---- connection test ------------------------------------------------------------------------

        public void BeginConnectionTest()
        {
            lock (gate)
            {
                if (transport == null || testRunning) return;
                testRunning = true;
                stun.Begin(transport, environment.ResolveStunServers());
            }
        }

        public ConnectionReport LastConnectionReport { get { lock (gate) { return lastReport; } } }

        public void ReleasePortMapping()
        {
            int port = 0;
            lock (gate)
            {
                if (portMapped) port = mappedPort;
                portMapped = false;
            }
            if (port != 0 && environment.PortMapper != null) environment.PortMapper.Unmap(port);
        }

        private void FinishConnectionTestLocked()
        {
            StunResult r = stun.Result;
            if (r == null || r.State != StunState.Done) return;
            testRunning = false;
            int localPort = transport.LocalEndPoint.Port;
            PortMapResult map = null;
            if (environment.PortMapper != null) map = environment.PortMapper.TryMapUdp(localPort, localPort, Proto.UpnpDescription, Proto.UpnpTimeoutMs);
            bool mapped = map != null && map.Mapped;
            if (mapped)
            {
                portMapped = true;
                mappedPort = map.ExternalPort;
            }

            IPEndPoint first = null;
            bool differ = false;
            for (int i = 0; i < r.Mapped.Length; i++)
            {
                if (r.Mapped[i] == null) continue;
                if (first == null) first = r.Mapped[i];
                else if (!first.Equals(r.Mapped[i])) differ = true;
            }
            IPAddress[] lan = environment.GetLanAddresses() ?? new IPAddress[0];
            ConnectionReport report = new ConnectionReport();
            report.LocalPort = localPort;
            report.UpnpMapped = mapped;
            List<IPEndPoint> lanEps = new List<IPEndPoint>();
            bool carrierGrade = false;
            bool open = false;
            for (int i = 0; i < lan.Length; i++)
            {
                lanEps.Add(new IPEndPoint(lan[i], localPort));
                if (NetText.IsCarrierGradeNat(lan[i])) carrierGrade = true;
                if (first != null && lan[i].Equals(first.Address)) open = true;
            }
            if (first != null && transport.LocalEndPoint.Address.Equals(first.Address)) open = true;
            if (map != null && NetText.IsCarrierGradeNat(map.ExternalAddress)) carrierGrade = true;
            report.LanEndPoints = lanEps.ToArray();

            if (first == null) report.Nat = NatKind.NoAnswer;
            else if (open) report.Nat = NatKind.Open;
            else if (differ) report.Nat = NatKind.Difficult;
            else report.Nat = NatKind.Easy;

            if (first != null) report.PublicEndPoint = mapped ? new IPEndPoint(first.Address, map.ExternalPort) : first;

            if (open || mapped) report.CanHost = HostAbility.Yes;
            else if (first == null || carrierGrade) report.CanHost = HostAbility.HomeNetworkOnly;
            else if (differ) report.CanHost = HostAbility.Unlikely;
            else report.CanHost = HostAbility.Probably;

            switch (report.CanHost)
            {
                case HostAbility.Yes: report.Headline = "Good. Friends should be able to connect to you."; break;
                case HostAbility.Probably: report.Headline = "Probably fine. Most friends will be able to connect to you."; break;
                case HostAbility.Unlikely: report.Headline = "Your router makes hosting difficult. Let a friend host, or forward UDP port 47820 to this PC."; break;
                default: report.Headline = "You can't host over the internet from this connection. You can still join a friend's room, or host on your home network."; break;
            }
            report.Details = new string[] { "Reference overlay: scripted connection test." };
            lastReport = report;
            after.Add(delegate
            {
                Action<ConnectionReport> h = ConnectionTestCompleted;
                if (h != null) h(report);
            });
        }

        // ---- home-network rooms -------------------------------------------------------------------

        public void SetLanAnnouncement(string jsonOrNull)
        {
            lock (gate) { announcement = jsonOrNull; }
        }

        public void BeginLanSearch()
        {
            lock (gate)
            {
                if (transport == null) return;
                lanNonce = RandomBytes(8);
                lanSearchUntilMs = clock.NowMs + Proto.LanSearchMs;
                byte[] q = new byte[14];
                Encoding.ASCII.GetBytes(Wire.MagicLanQuery, 0, 4, q, 0);
                Bytes.WriteU16(q, 4, Proto.ProtocolVersion);
                Buffer.BlockCopy(lanNonce, 0, q, 6, 8);
                IPAddress[] targets = environment.GetBroadcastAddresses() ?? new IPAddress[0];
                for (int i = 0; i < targets.Length; i++)
                {
                    for (int p = 0; p < Proto.OverlayPortCount; p++) SendRaw(q, new IPEndPoint(targets[i], Proto.OverlayPortFirst + p));
                }
            }
        }

        private void OnLanQueryLocked(byte[] d, IPEndPoint from)
        {
            if (announcement == null || !hosting || d.Length != 14) return;
            // The answer carries the room bits. Give it to the home network only, never to an internet address.
            if (!NetText.IsPrivate(from.Address))
            {
                counters.HellosIgnored++;
                return;
            }
            if (Bytes.ReadU16(d, 4) != Proto.ProtocolVersion) return;
            long now = clock.NowMs;
            while (lanAnswerTimes.Count > 0 && now - lanAnswerTimes[0] >= 1000) lanAnswerTimes.RemoveAt(0);
            if (lanAnswerTimes.Count >= 5) return;
            lanAnswerTimes.Add(now);
            byte[] json = Encoding.UTF8.GetBytes(announcement);
            byte[] a = new byte[16 + json.Length];
            Encoding.ASCII.GetBytes(Wire.MagicLanAnswer, 0, 4, a, 0);
            Bytes.WriteU16(a, 4, Proto.ProtocolVersion);
            Buffer.BlockCopy(d, 6, a, 6, 8);
            Bytes.WriteU16(a, 14, json.Length);
            Buffer.BlockCopy(json, 0, a, 16, json.Length);
            SendRaw(a, from);
        }

        private void OnLanAnswerLocked(byte[] d, IPEndPoint from)
        {
            if (lanNonce == null || d.Length < 16 || clock.NowMs > lanSearchUntilMs) return;
            if (!Bytes.Same(d, 6, lanNonce, 0, 8)) return;
            int len = Bytes.ReadU16(d, 14);
            if (16 + len != d.Length) return;
            LanRoom room = new LanRoom();
            room.From = from;
            room.Json = Encoding.UTF8.GetString(d, 16, len);
            after.Add(delegate
            {
                Action<LanRoom> h = LanRoomFound;
                if (h != null) h(room);
            });
        }

        // ---- join handshake: host -------------------------------------------------------------------

        public void StartHosting(HostingInfo info)
        {
            if (info == null || info.RoomSecret == null || info.RoomSecret.Length != 32) throw new ArgumentException("room secret must be 32 bytes");
            lock (gate)
            {
                ClearSessionLocked();
                hosting = true;
                mySlot = Proto.HostSlot;
                myEpoch = info.HostEpoch;
                secret = (byte[])info.RoomSecret.Clone();
                hostJoinKeys = OverlayCrypto.DeriveJoinKeys(info.RoomBits);
                match = 0;
            }
        }

        private byte[] BuildRefuse(byte[] nonce, int nonceOffset, string code, string text)
        {
            byte[] c = Encoding.ASCII.GetBytes(code ?? "");
            byte[] t = Encoding.UTF8.GetBytes(text ?? "");
            byte[] r = new byte[15 + c.Length + 2 + t.Length];
            Encoding.ASCII.GetBytes(Wire.MagicRefuse, 0, 4, r, 0);
            Bytes.WriteU16(r, 4, Proto.ProtocolVersion);
            Buffer.BlockCopy(nonce, nonceOffset, r, 6, 8);
            r[14] = (byte)c.Length;
            Buffer.BlockCopy(c, 0, r, 15, c.Length);
            Bytes.WriteU16(r, 15 + c.Length, t.Length);
            Buffer.BlockCopy(t, 0, r, 17 + c.Length, t.Length);
            return r;
        }

        private void OnHelloLocked(byte[] d, IPEndPoint from)
        {
            if (!hosting || d.Length < 32) return;
            int version = Bytes.ReadU16(d, 4);
            int len = Bytes.ReadU16(d, 14);
            if (len > Proto.MaxHelloJsonBytes || 16 + len + 16 != d.Length) return;
            long now = clock.NowMs;
            string addr = AddressKey(from);
            long until;
            if (bannedUntil.TryGetValue(addr, out until))
            {
                if (now < until)
                {
                    counters.HellosIgnored++;
                    return;
                }
                bannedUntil.Remove(addr);
            }
            if (version != Proto.ProtocolVersion)
            {
                long last;
                if (lastVersionRefuse.TryGetValue(addr, out last) && now - last < 1000) return;
                lastVersionRefuse[addr] = now;
                SendRaw(BuildRefuse(d, 6, RefuseCode.Version, Texts.RefusedVersion), from);
                return;
            }
            byte[] tag = OverlayCrypto.Tag(hostJoinKeys.MacKey, d, 0, 16 + len);
            if (!Bytes.SameConstantTime(tag, 0, d, 16 + len, 16))
            {
                List<long> fails;
                if (!helloFailures.TryGetValue(addr, out fails))
                {
                    fails = new List<long>();
                    helloFailures[addr] = fails;
                }
                while (fails.Count > 0 && now - fails[0] >= Proto.HelloFailureWindowMs) fails.RemoveAt(0);
                fails.Add(now);
                if (fails.Count >= Proto.HelloFailuresPerWindow)
                {
                    fails.Clear();
                    bannedUntil[addr] = now + Proto.HelloBanMs;
                    SendRaw(BuildRefuse(d, 6, RefuseCode.Rate, Texts.RefusedRate), from);
                }
                else
                {
                    SendRaw(BuildRefuse(d, 6, RefuseCode.BadCode, Texts.BadCode), from);
                }
                return;
            }
            string key = from.ToString() + "|" + Bytes.ToHex(Bytes.Slice(d, 6, 8));
            Answered old;
            if (answered.TryGetValue(key, out old))
            {
                if (old.Bytes != null) SendRaw(old.Bytes, from);
                return;
            }
            Answered slot = new Answered();
            slot.AtMs = now;
            answered[key] = slot;
            PendingHello p = new PendingHello();
            p.From = from;
            p.Nonce = Bytes.Slice(d, 6, 8);
            p.Key = key;
            HelloRequest request = new HelloRequest();
            request.Id = nextHelloId++;
            request.Json = Encoding.UTF8.GetString(d, 16, len);
            request.From = from;
            pendingHellos[request.Id] = p;
            counters.HellosReceived++;
            after.Add(delegate
            {
                Action<HelloRequest> h = HelloReceived;
                if (h != null) h(request);
            });
        }

        public void AcceptHello(HelloRequest request, int slot, int epoch, string joinedJson)
        {
            if (request == null) return;
            lock (gate)
            {
                PendingHello p;
                if (!hosting || !pendingHellos.TryGetValue(request.Id, out p)) return;
                pendingHellos.Remove(request.Id);
                byte[] json = Encoding.UTF8.GetBytes(joinedJson ?? "{}");
                byte[] plain = new byte[39 + json.Length];
                plain[0] = (byte)slot;
                Bytes.WriteU16(plain, 1, epoch);
                Bytes.WriteU16(plain, 3, myEpoch);
                Buffer.BlockCopy(secret, 0, plain, 5, 32);
                Bytes.WriteU16(plain, 37, json.Length);
                Buffer.BlockCopy(json, 0, plain, 39, json.Length);
                byte[] hostNonce = RandomBytes(8);
                byte[] j = new byte[22 + plain.Length + 16];
                Encoding.ASCII.GetBytes(Wire.MagicJoined, 0, 4, j, 0);
                Bytes.WriteU16(j, 4, Proto.ProtocolVersion);
                Buffer.BlockCopy(p.Nonce, 0, j, 6, 8);
                Buffer.BlockCopy(hostNonce, 0, j, 14, 8);
                Buffer.BlockCopy(plain, 0, j, 22, plain.Length);
                OverlayCrypto.Ctr(hostJoinKeys.EncKey, hostNonce, 0, j, 22, plain.Length);
                byte[] tag = OverlayCrypto.Tag(hostJoinKeys.MacKey, j, 0, 22 + plain.Length);
                Buffer.BlockCopy(tag, 0, j, 22 + plain.Length, 16);
                Answered a;
                if (answered.TryGetValue(p.Key, out a)) a.Bytes = j;

                Peer old;
                if (peers.TryGetValue(slot, out old)) DropPeerLocked(old);
                Peer peer = NewPeerLocked(slot, epoch);
                peer.Endpoint = p.From;
                peer.IsHostLink = true;
                peers[slot] = peer;
                SendRaw(j, p.From);
            }
            Flush();
        }

        public void RefuseHello(HelloRequest request, string refuseCode, string text)
        {
            if (request == null) return;
            lock (gate)
            {
                PendingHello p;
                if (!pendingHellos.TryGetValue(request.Id, out p)) return;
                pendingHellos.Remove(request.Id);
                byte[] r = BuildRefuse(p.Nonce, 0, refuseCode, text);
                Answered a;
                if (answered.TryGetValue(p.Key, out a)) a.Bytes = r;
                SendRaw(r, p.From);
            }
        }

        // ---- join handshake: guest ------------------------------------------------------------------

        public void BeginJoin(JoinTarget target, string helloJson)
        {
            if (target == null) throw new ArgumentNullException("target");
            lock (gate)
            {
                if (transport == null) throw new InvalidOperationException("The overlay socket is not open.");
                ClearSessionLocked();
                joining = true;
                joinTarget = target;
                joinKeys = OverlayCrypto.DeriveJoinKeys(target.RoomBits);
                joinNonce = RandomBytes(8);
                byte[] json = Encoding.UTF8.GetBytes(helloJson ?? "{}");
                byte[] h = new byte[16 + json.Length + 16];
                Encoding.ASCII.GetBytes(Wire.MagicHello, 0, 4, h, 0);
                Bytes.WriteU16(h, 4, Proto.ProtocolVersion);
                Buffer.BlockCopy(joinNonce, 0, h, 6, 8);
                Bytes.WriteU16(h, 14, json.Length);
                Buffer.BlockCopy(json, 0, h, 16, json.Length);
                byte[] tag = OverlayCrypto.Tag(joinKeys.MacKey, h, 0, 16 + json.Length);
                Buffer.BlockCopy(tag, 0, h, 16 + json.Length, 16);
                helloBytes = h;
                joinStartMs = clock.NowMs;
                lastHelloMs = joinStartMs;
                SendHelloLocked();
            }
        }

        private void SendHelloLocked()
        {
            IPEndPoint[] eps = joinTarget.EndPoints ?? new IPEndPoint[0];
            for (int i = 0; i < eps.Length; i++) SendRaw(helloBytes, eps[i]);
        }

        public void CancelJoin()
        {
            lock (gate)
            {
                if (!joining) return;
                joining = false;
                JoinResult r = new JoinResult();
                r.Outcome = JoinOutcome.Cancelled;
                QueueJoinResult(r);
            }
            Flush();
        }

        private void QueueJoinResult(JoinResult r)
        {
            after.Add(delegate
            {
                Action<JoinResult> h = JoinCompleted;
                if (h != null) h(r);
            });
        }

        private void OnJoinedLocked(byte[] d, IPEndPoint from)
        {
            if (!joining || d.Length < 22 + 39 + 16) return;
            if (!Bytes.Same(d, 6, joinNonce, 0, 8)) return;
            int n = d.Length - 22 - 16;
            byte[] tag = OverlayCrypto.Tag(joinKeys.MacKey, d, 0, 22 + n);
            if (!Bytes.SameConstantTime(tag, 0, d, 22 + n, 16)) return;
            byte[] plain = Bytes.Slice(d, 22, n);
            OverlayCrypto.Ctr(joinKeys.EncKey, d, 14, plain, 0, n);
            int jsonLength = Bytes.ReadU16(plain, 37);
            if (39 + jsonLength != n) return;
            int slot = plain[0];
            if (slot < 1 || slot >= Proto.MaxPlayers) return;
            joining = false;
            hosting = false;
            mySlot = slot;
            myEpoch = Bytes.ReadU16(plain, 1);
            int hostEpoch = Bytes.ReadU16(plain, 3);
            secret = Bytes.Slice(plain, 5, 32);
            match = 0;
            Peer host = NewPeerLocked(Proto.HostSlot, hostEpoch);
            host.Endpoint = from;
            host.IsHostLink = true;
            host.Confirmed = true;
            host.Path = NetText.IsPrivate(from.Address) ? LinkPath.Lan : LinkPath.Direct;
            peers[Proto.HostSlot] = host;
            JoinResult r = new JoinResult();
            r.Outcome = JoinOutcome.Joined;
            r.Slot = slot;
            r.Epoch = myEpoch;
            r.HostEpoch = hostEpoch;
            r.JoinedJson = Encoding.UTF8.GetString(plain, 39, jsonLength);
            QueueJoinResult(r);
            SendPingLocked(host, host.Endpoint, false);
        }

        private void OnRefuseLocked(byte[] d)
        {
            if (!joining || d.Length < 17) return;
            if (!Bytes.Same(d, 6, joinNonce, 0, 8)) return;
            int c = d[14];
            if (15 + c + 2 > d.Length) return;
            int t = Bytes.ReadU16(d, 15 + c);
            if (17 + c + t > d.Length) return;
            joining = false;
            JoinResult r = new JoinResult();
            r.Outcome = JoinOutcome.Refused;
            r.RefuseCode = Encoding.ASCII.GetString(d, 15, c);
            r.RefuseText = Encoding.UTF8.GetString(d, 17 + c, t);
            r.HostProtocol = Bytes.ReadU16(d, 4);
            QueueJoinResult(r);
        }

        // ---- session ----------------------------------------------------------------------------------

        public int MySlot { get { lock (gate) { return mySlot; } } }
        public int Match { get { lock (gate) { return match; } } }

        public void SetMatch(int newMatch)
        {
            lock (gate) { match = newMatch; }
        }

        /// <summary>The reference overlay retries a relayed pair's direct path by its own idle rule; the phase is not needed.</summary>
        public void SetLobby(bool inLobby)
        {
        }

        private Peer NewPeerLocked(int slot, int epoch)
        {
            Peer p = new Peer();
            p.Slot = slot;
            p.Epoch = epoch;
            p.Tx = new PairCipher(OverlayCrypto.DerivePairKeys(secret, mySlot, slot, myEpoch, epoch));
            p.Rx = new PairCipher(OverlayCrypto.DerivePairKeys(secret, slot, mySlot, epoch, myEpoch));
            p.AddedMs = clock.NowMs;
            p.LastHeardMs = p.AddedMs;
            p.PunchStartMs = p.AddedMs;
            return p;
        }

        private void DropPeerLocked(Peer p)
        {
            p.Dead = true;
            if (p.Tx != null) p.Tx.Dispose();
            if (p.Rx != null) p.Rx.Dispose();
            p.Tx = null;
            p.Rx = null;
        }

        private void ClearSessionLocked()
        {
            foreach (Peer p in peers.Values) DropPeerLocked(p);
            peers.Clear();
            pendingHellos.Clear();
            answered.Clear();
            mySlot = -1;
            myEpoch = 0;
            secret = null;
            hosting = false;
            joining = false;
            match = 0;
        }

        public void SetPeers(PeerInfo[] list)
        {
            lock (gate)
            {
                if (mySlot < 0) return;
                if (list == null) list = new PeerInfo[0];
                HashSet<int> keep = new HashSet<int>();
                for (int i = 0; i < list.Length; i++)
                {
                    PeerInfo info = list[i];
                    if (info == null || !SlotAddress.IsValidSlot(info.Slot) || info.Slot == mySlot) continue;
                    keep.Add(info.Slot);
                    Peer p;
                    if (peers.TryGetValue(info.Slot, out p) && p.Epoch != info.Epoch)
                    {
                        DropPeerLocked(p);
                        peers.Remove(info.Slot);
                        p = null;
                    }
                    if (p == null)
                    {
                        if (hosting) continue; // the host only learns peers through AcceptHello
                        p = NewPeerLocked(info.Slot, info.Epoch);
                        peers[info.Slot] = p;
                    }
                    if (p.IsHostLink || info.EndPoints == null) continue;
                    for (int k = 0; k < info.EndPoints.Length; k++)
                    {
                        IPEndPoint ep = info.EndPoints[k];
                        if (ep != null && !p.Candidates.Contains(ep) && p.Candidates.Count < 8) p.Candidates.Add(ep);
                    }
                }
                List<int> gone = new List<int>();
                foreach (KeyValuePair<int, Peer> kv in peers)
                {
                    if (!keep.Contains(kv.Key)) gone.Add(kv.Key);
                }
                for (int i = 0; i < gone.Count; i++)
                {
                    DropPeerLocked(peers[gone[i]]);
                    peers.Remove(gone[i]);
                }
            }
        }

        public void LeaveSession()
        {
            lock (gate)
            {
                if (mySlot >= 0)
                {
                    foreach (Peer p in peers.Values)
                    {
                        if (p.Dead) continue;
                        for (int i = 0; i < Proto.ByeRepeat; i++) SendSealedLocked(p, Wire.TypeBye, new byte[0], 0, 0, null, false, false);
                    }
                }
                ClearSessionLocked();
            }
        }

        private IPEndPoint HostEndpointLocked()
        {
            Peer host;
            if (hosting || !peers.TryGetValue(Proto.HostSlot, out host)) return null;
            return host.Endpoint;
        }

        /// <summary>Seals one datagram for a peer and sends it: to an explicit endpoint, through the host, or on the peer's current path.</summary>
        private void SendSealedLocked(Peer p, byte type, byte[] payload, int offset, int count, IPEndPoint explicitTo, bool forceViaHost, bool twice)
        {
            if (p.Tx == null || transport == null) return;
            IPEndPoint to = explicitTo;
            if (to == null)
            {
                if (forceViaHost || p.Path == LinkPath.ViaHost) to = HostEndpointLocked();
                else to = p.Endpoint;
            }
            if (to == null) return;
            byte[] header = new byte[Wire.HeaderBytes];
            p.TxSeq++;
            Wire.WriteHeader(header, type, mySlot, p.Slot, myEpoch, match, p.TxSeq);
            byte[] d = p.Tx.Seal(header, payload, offset, count);
            SendRaw(d, to);
            if (twice) SendRaw(d, to);
        }

        public void SendFrame(int targetMask, byte[] frame, bool duplicate)
        {
            if (frame == null || frame.Length > Proto.MaxGameFrameBytes) return;
            lock (gate)
            {
                if (mySlot < 0) return;
                foreach (Peer p in peers.Values)
                {
                    if ((targetMask & (1 << p.Slot)) == 0 || p.Dead || p.Path == LinkPath.None) continue;
                    p.FramesSent++;
                    SendSealedLocked(p, Wire.TypeFrame, frame, 0, frame.Length, null, false, duplicate);
                }
            }
        }

        private void SendPingLocked(Peer p, IPEndPoint to, bool viaHost)
        {
            PingRecord r = new PingRecord();
            r.Id = p.NextPingId++;
            r.SentMs = clock.NowMs;
            r.To = to;
            r.ViaHost = viaHost;
            p.Pings.Add(r);
            if (p.Pings.Count > 64) p.Pings.RemoveAt(0);
            byte[] payload = new byte[12];
            Bytes.WriteU32(payload, 0, r.Id);
            Bytes.WriteU64(payload, 4, (ulong)r.SentMs);
            SendSealedLocked(p, Wire.TypePing, payload, 0, 12, viaHost ? null : to, viaHost, false);
        }

        private void SetPathLocked(Peer p, LinkPath path)
        {
            if (p.Path == path) return;
            p.Path = path;
            int slot = p.Slot;
            log.Online("overlay", LogFormat.Player(slot) + " is now reached: " + NetText.PathWord(path) + ".");
            after.Add(delegate
            {
                Action<int, LinkPath> h = PathChanged;
                if (h != null) h(slot, path);
            });
        }

        private void RaiseLostLocked(Peer p, string why)
        {
            if (p.Dead) return;
            p.Dead = true;
            int slot = p.Slot;
            after.Add(delegate
            {
                Action<int, string> h = PeerLost;
                if (h != null) h(slot, why);
            });
        }

        // ---- receive ---------------------------------------------------------------------------------

        private void OnDatagram(byte[] d, IPEndPoint from)
        {
            if (d == null || from == null) return;
            lock (gate)
            {
                if (transport == null) return;
                counters.DatagramsReceived++;
                if (d.Length < 4 || d.Length > Proto.MaxDatagramBytes)
                {
                    counters.BadMagicOrSize++;
                }
                else if (d[0] == Wire.SessionMagic)
                {
                    OnSessionLocked(d, from);
                }
                else if (Wire.HasMagic(d, Wire.MagicHello)) OnHelloLocked(d, from);
                else if (Wire.HasMagic(d, Wire.MagicJoined)) OnJoinedLocked(d, from);
                else if (Wire.HasMagic(d, Wire.MagicRefuse)) OnRefuseLocked(d);
                else if (Wire.HasMagic(d, Wire.MagicLanQuery)) OnLanQueryLocked(d, from);
                else if (Wire.HasMagic(d, Wire.MagicLanAnswer)) OnLanAnswerLocked(d, from);
                else if ((d[0] == 0 || d[0] == 1) && d.Length >= 8 && d[4] == 0x21 && d[5] == 0x12 && d[6] == 0xA4 && d[7] == 0x42)
                {
                    if (stun != null) stun.HandleDatagram(d, from);
                }
                else
                {
                    counters.BadMagicOrSize++;
                }
            }
            Flush();
        }

        private void OnSessionLocked(byte[] d, IPEndPoint from)
        {
            if (d.Length < Wire.HeaderBytes + Wire.TagBytes)
            {
                counters.BadMagicOrSize++;
                return;
            }
            if (mySlot < 0)
            {
                counters.UnknownSenderOrEpoch++;
                return;
            }
            int sender = d[Wire.OffSender];
            int receiver = d[Wire.OffReceiver];
            Peer p;
            if (receiver != mySlot)
            {
                Peer target;
                if (hosting && peers.TryGetValue(sender, out p) && peers.TryGetValue(receiver, out target)
                    && !p.Dead && !target.Dead && p.Endpoint != null && p.Endpoint.Equals(from) && target.Endpoint != null)
                {
                    counters.RelayedForOthers++;
                    SendRaw(d, target.Endpoint);
                }
                else if (hosting)
                {
                    counters.RelayRefused++;
                }
                else
                {
                    counters.UnknownSenderOrEpoch++;
                }
                return;
            }
            if (!peers.TryGetValue(sender, out p) || p.Rx == null || Bytes.ReadU16(d, Wire.OffEpoch) != (p.Epoch & 0xFFFF))
            {
                counters.UnknownSenderOrEpoch++;
                return;
            }
            if (!p.Rx.Check(d))
            {
                counters.FailedAuthentication++;
                return;
            }
            ulong seq = Bytes.ReadU64(d, Wire.OffSequence);
            if (!AcceptSequence(p, seq))
            {
                counters.Replayed++;
                p.RepeatsDropped++;
                return;
            }
            byte[] payload = p.Rx.Decrypt(d);
            long now = clock.NowMs;
            p.LastHeardMs = now;
            p.SilentReported = false;
            p.Confirmed = true;
            p.UniqueReceived++;
            if (p.Dead) return;

            IPEndPoint hostEp = HostEndpointLocked();
            bool relayed = !p.IsHostLink && hostEp != null && hostEp.Equals(from);
            if (p.IsHostLink)
            {
                p.Endpoint = from;
                if (hosting && p.Path == LinkPath.None) SetPathLocked(p, NetText.IsPrivate(from.Address) ? LinkPath.Lan : LinkPath.Direct);
            }
            else if (!relayed && !p.Candidates.Contains(from) && p.Candidates.Count < 8)
            {
                p.Candidates.Add(from);
            }

            switch (d[Wire.OffType])
            {
                case Wire.TypeFrame:
                    if (Bytes.ReadU16(d, Wire.OffMatch) != (match & 0xFFFF))
                    {
                        counters.WrongMatch++;
                        return;
                    }
                    if (payload.Length < Proto.MinGameFrameBytes || payload.Length > Proto.MaxGameFrameBytes) return;
                    p.FramesReceived++;
                    {
                        int slot = p.Slot;
                        after.Add(delegate
                        {
                            PeerFrameHandler h = FrameReceived;
                            if (h != null) h(slot, payload);
                        });
                    }
                    break;
                case Wire.TypePing:
                    if (payload.Length == 12) SendSealedLocked(p, Wire.TypePong, payload, 0, 12, relayed ? null : from, relayed, false);
                    break;
                case Wire.TypePong:
                    if (payload.Length == 12) OnPongLocked(p, Bytes.ReadU32(payload, 0), from, relayed, now);
                    break;
                case Wire.TypeControl:
                    OnControlLocked(p, payload);
                    break;
                case Wire.TypeAck:
                    OnAckLocked(p, payload);
                    break;
                case Wire.TypeBye:
                    RaiseLostLocked(p, "bye");
                    break;
                default:
                    break;
            }
        }

        private static bool AcceptSequence(Peer p, ulong seq)
        {
            if (seq == 0) return false;
            if (seq > p.RxHighest)
            {
                ulong shift = seq - p.RxHighest;
                if (shift >= 128)
                {
                    p.RxMaskLow = 0;
                    p.RxMaskHigh = 0;
                }
                else if (shift >= 64)
                {
                    p.RxMaskHigh = p.RxMaskLow << (int)(shift - 64);
                    p.RxMaskLow = 0;
                }
                else
                {
                    p.RxMaskHigh = (p.RxMaskHigh << (int)shift) | (shift == 0 ? 0 : (p.RxMaskLow >> (int)(64 - shift)));
                    p.RxMaskLow <<= (int)shift;
                }
                p.RxMaskLow |= 1;
                p.RxHighest = seq;
                return true;
            }
            ulong back = p.RxHighest - seq;
            if (back >= (ulong)Proto.ReplayWindow) return false;
            if (back < 64)
            {
                ulong bit = 1UL << (int)back;
                if ((p.RxMaskLow & bit) != 0) return false;
                p.RxMaskLow |= bit;
            }
            else
            {
                ulong bit = 1UL << (int)(back - 64);
                if ((p.RxMaskHigh & bit) != 0) return false;
                p.RxMaskHigh |= bit;
            }
            return true;
        }

        private void OnPongLocked(Peer p, uint id, IPEndPoint from, bool relayed, long now)
        {
            PingRecord record = null;
            for (int i = 0; i < p.Pings.Count; i++)
            {
                if (p.Pings[i].Id == id)
                {
                    record = p.Pings[i];
                    p.Pings.RemoveAt(i);
                    break;
                }
            }
            if (record == null) return;
            int sample = (int)(now - record.SentMs);
            if (p.IsHostLink)
            {
                p.LastPongMs = now;
                AddRtt(p, sample);
                if (p.Path == LinkPath.None) SetPathLocked(p, NetText.IsPrivate(from.Address) ? LinkPath.Lan : LinkPath.Direct);
                return;
            }
            if (record.ViaHost || relayed)
            {
                if (p.Path == LinkPath.None)
                {
                    p.RttMs = -1;
                    SetPathLocked(p, LinkPath.ViaHost);
                }
                if (p.Path == LinkPath.ViaHost)
                {
                    p.LastPongMs = now;
                    AddRtt(p, sample);
                }
                return;
            }
            // a direct answer from an endpoint: that endpoint works
            bool isPrivate = NetText.IsPrivate(from.Address);
            bool better = p.Path == LinkPath.None || p.Path == LinkPath.ViaHost || (p.Path == LinkPath.Direct && isPrivate && !from.Equals(p.Endpoint));
            if (better)
            {
                p.Endpoint = from;
                p.RttMs = -1;
                SetPathLocked(p, isPrivate ? LinkPath.Lan : LinkPath.Direct);
            }
            if (from.Equals(p.Endpoint) && (p.Path == LinkPath.Lan || p.Path == LinkPath.Direct))
            {
                p.LastPongMs = now;
                AddRtt(p, sample);
            }
        }

        private static void AddRtt(Peer p, int sample)
        {
            if (sample < 0) sample = 0;
            if (p.RttMs < 0)
            {
                p.RttMs = sample;
                p.JitterMs = 0;
                return;
            }
            p.JitterMs += (Math.Abs(sample - p.RttMs) - p.JitterMs) / 4;
            p.RttMs += (sample - p.RttMs) / 8;
        }

        // ---- reliable control channel -------------------------------------------------------------------

        public bool SendControl(int toSlot, string json)
        {
            if (json == null) return false;
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            if (bytes.Length > Proto.ControlMaxMessageBytes) return false;
            lock (gate)
            {
                Peer p;
                if (mySlot < 0 || !peers.TryGetValue(toSlot, out p) || p.Dead || !p.IsHostLink) return false;
                int offset = 0;
                bool first = true;
                do
                {
                    int take = Math.Min(Proto.ControlFragmentBytes, bytes.Length - offset);
                    ControlUnit u = new ControlUnit();
                    u.Number = p.NextUnit++;
                    u.Data = Bytes.Slice(bytes, offset, take);
                    offset += take;
                    if (first) u.Flags |= Wire.ControlFirst;
                    if (offset >= bytes.Length) u.Flags |= Wire.ControlLast;
                    first = false;
                    p.Waiting.Enqueue(u);
                }
                while (offset < bytes.Length);
                PumpControlLocked(p);
            }
            return true;
        }

        private void PumpControlLocked(Peer p)
        {
            long now = clock.NowMs;
            while (p.Unacked.Count < Proto.ControlWindow && p.Waiting.Count > 0)
            {
                ControlUnit u = p.Waiting.Dequeue();
                u.FirstSentMs = now;
                u.LastSentMs = now;
                u.IntervalMs = Proto.ControlRetransmitFirstMs;
                p.Unacked.Add(u);
                SendUnitLocked(p, u);
            }
        }

        private void SendUnitLocked(Peer p, ControlUnit u)
        {
            byte[] payload = new byte[5 + u.Data.Length];
            Bytes.WriteU32(payload, 0, u.Number);
            payload[4] = u.Flags;
            Buffer.BlockCopy(u.Data, 0, payload, 5, u.Data.Length);
            SendSealedLocked(p, Wire.TypeControl, payload, 0, payload.Length, null, false, false);
        }

        private void OnControlLocked(Peer p, byte[] payload)
        {
            if (payload.Length < 5 || payload.Length > 5 + Proto.ControlFragmentBytes) return;
            uint number = Bytes.ReadU32(payload, 0);
            if (number > p.RxCumulative && number <= p.RxCumulative + 64 && !p.RxPending.ContainsKey(number))
            {
                ControlUnit u = new ControlUnit();
                u.Number = number;
                u.Flags = payload[4];
                u.Data = Bytes.Slice(payload, 5, payload.Length - 5);
                p.RxPending[number] = u;
            }
            ControlUnit next;
            while (p.RxPending.TryGetValue(p.RxCumulative + 1, out next))
            {
                p.RxPending.Remove(p.RxCumulative + 1);
                p.RxCumulative++;
                bool first = (next.Flags & Wire.ControlFirst) != 0;
                bool last = (next.Flags & Wire.ControlLast) != 0;
                if (first) p.Assembling = new MemoryStream();
                if (p.Assembling == null) continue;
                p.Assembling.Write(next.Data, 0, next.Data.Length);
                if (p.Assembling.Length > Proto.ControlMaxMessageBytes)
                {
                    p.Assembling = null;
                    continue;
                }
                if (last)
                {
                    string json = Encoding.UTF8.GetString(p.Assembling.ToArray());
                    p.Assembling = null;
                    int slot = p.Slot;
                    after.Add(delegate
                    {
                        ControlHandler h = ControlReceived;
                        if (h != null) h(slot, json);
                    });
                }
            }
            byte[] ack = new byte[8];
            Bytes.WriteU32(ack, 0, p.RxCumulative);
            uint mask = 0;
            for (int i = 0; i < 32; i++)
            {
                if (p.RxPending.ContainsKey(p.RxCumulative + 1 + (uint)i)) mask |= 1u << i;
            }
            Bytes.WriteU32(ack, 4, mask);
            SendSealedLocked(p, Wire.TypeAck, ack, 0, 8, null, false, false);
        }

        private void OnAckLocked(Peer p, byte[] payload)
        {
            if (payload.Length != 8) return;
            uint cumulative = Bytes.ReadU32(payload, 0);
            uint mask = Bytes.ReadU32(payload, 4);
            for (int i = p.Unacked.Count - 1; i >= 0; i--)
            {
                uint n = p.Unacked[i].Number;
                bool done = n <= cumulative;
                if (!done && n > cumulative && n - cumulative - 1 < 32) done = (mask & (1u << (int)(n - cumulative - 1))) != 0;
                if (done) p.Unacked.RemoveAt(i);
            }
            PumpControlLocked(p);
        }

        // ---- time -----------------------------------------------------------------------------------

        public void Tick()
        {
            lock (gate)
            {
                if (transport == null) return;
                long now = clock.NowMs;
                if (stun != null)
                {
                    stun.Tick();
                    if (testRunning) FinishConnectionTestLocked();
                }
                if (joining)
                {
                    if (now - joinStartMs >= Proto.JoinTimeoutMs)
                    {
                        joining = false;
                        JoinResult r = new JoinResult();
                        r.Outcome = JoinOutcome.NoAnswer;
                        QueueJoinResult(r);
                    }
                    else if (now - lastHelloMs >= Proto.HelloRetransmitMs)
                    {
                        lastHelloMs = now;
                        SendHelloLocked();
                    }
                }
                if (answered.Count > 0 && (now & 1023) == 0)
                {
                    List<string> old = new List<string>();
                    foreach (KeyValuePair<string, Answered> kv in answered) if (now - kv.Value.AtMs > 30000) old.Add(kv.Key);
                    for (int i = 0; i < old.Count; i++) answered.Remove(old[i]);
                }
                if (mySlot >= 0)
                {
                    List<Peer> list = new List<Peer>(peers.Values);
                    for (int i = 0; i < list.Count; i++) TickPeerLocked(list[i], now);
                }
            }
            Flush();
        }

        private void TickPeerLocked(Peer p, long now)
        {
            if (p.Dead) return;
            if (hosting && !p.Confirmed && now - p.AddedMs >= Proto.JoinConfirmMs)
            {
                RaiseLostLocked(p, "silent");
                return;
            }
            if (now - p.LastHeardMs >= Proto.PeerSilenceMs)
            {
                if (hosting || p.IsHostLink)
                {
                    RaiseLostLocked(p, "silent");
                    return;
                }
                // Another guest went quiet. Whether it is still a member is the host's decision, not
                // mine: say so once, drop the path, and keep trying to reach it for as long as the
                // host lists it (a PC that slept for 8 s and woke up must be able to come back).
                if (!p.SilentReported)
                {
                    p.SilentReported = true;
                    int silentSlot = p.Slot;
                    after.Add(delegate
                    {
                        Action<int, string> h = PeerLost;
                        if (h != null) h(silentSlot, "silent");
                    });
                }
                if (p.Path != LinkPath.None)
                {
                    p.LastPongMs = -1;
                    p.RttMs = -1;
                    p.PunchStartMs = now;
                    SetPathLocked(p, LinkPath.None);
                }
            }

            // control retransmits
            for (int i = 0; i < p.Unacked.Count; i++)
            {
                ControlUnit u = p.Unacked[i];
                if (now - u.FirstSentMs >= Proto.ControlGiveUpMs)
                {
                    p.Unacked.Clear();
                    p.Waiting.Clear();
                    RaiseLostLocked(p, "control");
                    return;
                }
                if (now - u.LastSentMs >= u.IntervalMs)
                {
                    u.LastSentMs = now;
                    u.IntervalMs = Math.Min(u.IntervalMs * 2, Proto.ControlRetransmitMaxMs);
                    SendUnitLocked(p, u);
                }
            }

            // loss figure
            if (p.LastLossSampleMs < 0 || now - p.LastLossSampleMs >= 1000)
            {
                p.LastLossSampleMs = now;
                p.LossSamples.Enqueue(new long[] { (long)p.RxHighest, p.UniqueReceived });
                while (p.LossSamples.Count > 6) p.LossSamples.Dequeue();
                long[] oldest = p.LossSamples.Peek();
                long expected = (long)p.RxHighest - oldest[0];
                long got = p.UniqueReceived - oldest[1];
                p.LossPercent = expected <= 0 ? 0 : (int)Math.Max(0, Math.Min(100, Math.Round(100.0 * (expected - got) / expected)));
            }

            while (p.Pings.Count > 0 && now - p.Pings[0].SentMs > 10000) p.Pings.RemoveAt(0);

            if (p.IsHostLink)
            {
                if (p.LastPingMs < 0 || now - p.LastPingMs >= Proto.PingIntervalMs)
                {
                    p.LastPingMs = now;
                    SendPingLocked(p, p.Endpoint, false);
                }
                return;
            }

            // a guest's link to another guest: punch, fall back to the host, keep alive
            bool direct = p.Path == LinkPath.Lan || p.Path == LinkPath.Direct;
            if (p.Path != LinkPath.None && p.LastPongMs >= 0 && now - p.LastPongMs >= 4000)
            {
                p.LastPongMs = -1;
                p.RttMs = -1;
                p.PunchStartMs = now;
                SetPathLocked(p, LinkPath.None);
                direct = false;
            }
            if (!direct)
            {
                if (now - p.PunchStartMs >= Proto.PunchRetryMs) p.PunchStartMs = now;
                bool punching = now - p.PunchStartMs < Proto.PunchDurationMs;
                if (punching && (p.LastPunchMs < 0 || now - p.LastPunchMs >= Proto.PunchIntervalMs))
                {
                    p.LastPunchMs = now;
                    for (int i = 0; i < p.Candidates.Count; i++) SendPingLocked(p, p.Candidates[i], false);
                }
                if (!punching && p.Path == LinkPath.None && (p.LastRelayTryMs < 0 || now - p.LastRelayTryMs >= 500))
                {
                    p.LastRelayTryMs = now;
                    SendPingLocked(p, null, true);
                }
            }
            if (p.Path != LinkPath.None && (p.LastPingMs < 0 || now - p.LastPingMs >= Proto.PingIntervalMs))
            {
                p.LastPingMs = now;
                if (p.LastPongMs < 0) p.LastPongMs = now;
                if (p.Path == LinkPath.ViaHost) SendPingLocked(p, null, true);
                else SendPingLocked(p, p.Endpoint, false);
            }
        }

        // ---- peers ----------------------------------------------------------------------------------

        private LinkStats StatsOf(Peer p)
        {
            LinkStats s = new LinkStats();
            s.Slot = p.Slot;
            s.Path = p.Dead ? LinkPath.None : p.Path;
            s.Verified = s.Path != LinkPath.None;
            s.RttMs = p.RttMs;
            s.JitterMs = p.JitterMs;
            s.LossPercent = p.LossPercent;
            s.LastHeardMs = p.LastHeardMs;
            s.FramesSent = p.FramesSent;
            s.FramesReceived = p.FramesReceived;
            s.RepeatsDropped = p.RepeatsDropped;
            return s;
        }

        public LinkStats GetLinkStats(int slot)
        {
            lock (gate)
            {
                Peer p;
                return peers.TryGetValue(slot, out p) ? StatsOf(p) : null;
            }
        }

        public LinkStats[] GetAllLinkStats()
        {
            lock (gate)
            {
                List<LinkStats> list = new List<LinkStats>();
                foreach (Peer p in peers.Values) list.Add(StatsOf(p));
                list.Sort(delegate(LinkStats a, LinkStats b) { return a.Slot.CompareTo(b.Slot); });
                return list.ToArray();
            }
        }

        public IPEndPoint GetObservedEndPoint(int slot)
        {
            lock (gate)
            {
                Peer p;
                return peers.TryGetValue(slot, out p) ? p.Endpoint : null;
            }
        }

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
                return c;
            }
        }
    }
}
