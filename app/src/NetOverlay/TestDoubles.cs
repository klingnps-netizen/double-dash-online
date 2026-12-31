using System;
using System.Collections.Generic;
using System.IO;
using System.Net;

namespace Ddo.NetOverlay
{
    /// <summary>
    /// The outside world for tests: the transport is an endpoint of an in-memory IImpairedNetwork,
    /// STUN and the port mapper are whatever the test passes in (null = no answer / no mapping).
    /// Contacts nothing outside the process.
    /// </summary>
    public sealed class TestEnvironment : INetworkEnvironment
    {
        private readonly IImpairedNetwork network;
        private readonly IPAddress myAddress;
        private readonly IStun stun;
        private readonly IPortMapper mapper;
        private IPEndPoint[] stunServers;

        public TestEnvironment(IImpairedNetwork network, IPAddress myAddress, IStun stun, IPortMapper mapper)
        {
            if (network == null) throw new ArgumentNullException("network");
            if (myAddress == null) throw new ArgumentNullException("myAddress");
            this.network = network;
            this.myAddress = myAddress;
            this.stun = stun;
            this.mapper = mapper;
            // Placeholders from the documentation range; nothing real is ever sent to them.
            stunServers = new IPEndPoint[]
            {
                new IPEndPoint(IPAddress.Parse("192.0.2.1"), 3478),
                new IPEndPoint(IPAddress.Parse("192.0.2.2"), 3478)
            };
        }

        /// <summary>What ResolveStunServers returns (addresses on the in-memory network).</summary>
        public IPEndPoint[] StunServers
        {
            get { return stunServers; }
            set { stunServers = value ?? new IPEndPoint[0]; }
        }

        public IPortMapper PortMapper { get { return mapper; } }

        public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount)
        {
            if (portCount < 1) portCount = 1;
            for (int i = 0; i < portCount; i++)
            {
                try
                {
                    return network.CreateEndpoint(new IPEndPoint(myAddress, preferredPort + i));
                }
                catch (InvalidOperationException)
                {
                    // taken: try the next one
                }
            }
            throw new IOException("No free network port was found for " + Proto.AppName + ".");
        }

        public IPEndPoint[] ResolveStunServers()
        {
            return (IPEndPoint[])stunServers.Clone();
        }

        public IPAddress[] GetLanAddresses()
        {
            return new IPAddress[] { myAddress };
        }

        public IPAddress[] GetBroadcastAddresses()
        {
            byte[] b = myAddress.GetAddressBytes();
            b[3] = 255;
            return new IPAddress[] { new IPAddress(b) };
        }

        public IStun CreateStun()
        {
            return stun;
        }
    }

    /// <summary>A STUN client that sends nothing and reports what the test scripted.</summary>
    public sealed class FakeStun : IStun
    {
        private readonly IPEndPoint[] mapped;
        private StunState state = StunState.Idle;

        /// <param name="mapped">What each server "saw" (null entries = that server did not answer).</param>
        public FakeStun(params IPEndPoint[] mapped)
        {
            this.mapped = mapped ?? new IPEndPoint[0];
        }

        public int BeginCalls { get; private set; }

        public void Begin(ITransport transport, IPEndPoint[] servers)
        {
            BeginCalls++;
            state = StunState.Done;
        }

        public bool HandleDatagram(byte[] datagram, IPEndPoint from)
        {
            return StunMessage.LooksLikeStun(datagram);
        }

        public void Tick() { }

        public StunResult Result
        {
            get
            {
                StunResult r = new StunResult();
                r.State = state;
                if (state == StunState.Done)
                {
                    r.Mapped = (IPEndPoint[])mapped.Clone();
                    for (int i = 0; i < mapped.Length; i++) if (mapped[i] != null) r.Answers++;
                }
                return r;
            }
        }
    }

    /// <summary>A port mapper that touches no router.</summary>
    public sealed class FakePortMapper : IPortMapper
    {
        private readonly bool works;
        private readonly IPAddress externalAddress;
        private readonly List<int> mappedPorts = new List<int>();
        private readonly object gate = new object();

        public FakePortMapper(bool works, IPAddress externalAddress)
        {
            this.works = works;
            this.externalAddress = externalAddress;
        }

        public int MapCalls { get; private set; }
        public int UnmapCalls { get; private set; }
        public int[] MappedPorts { get { lock (gate) { return mappedPorts.ToArray(); } } }

        public PortMapResult TryMapUdp(int internalPort, int externalPort, string description, int timeoutMs)
        {
            PortMapResult r = new PortMapResult();
            lock (gate)
            {
                MapCalls++;
                if (works)
                {
                    r.Mapped = true;
                    r.ExternalPort = externalPort;
                    r.ExternalAddress = externalAddress;
                    if (!mappedPorts.Contains(externalPort)) mappedPorts.Add(externalPort);
                }
                else
                {
                    r.Problem = "The router does not offer automatic port opening (UPnP is off or missing).";
                    r.ExternalAddress = externalAddress;
                }
            }
            return r;
        }

        public void Unmap(int externalPort)
        {
            lock (gate)
            {
                UnmapCalls++;
                mappedPorts.Remove(externalPort);
            }
        }
    }

    /// <summary>
    /// A STUN server on the in-memory network: answers every Binding Request with the source
    /// endpoint it saw. Lets tests run the real StunClient end to end without leaving the process.
    /// </summary>
    public sealed class FakeStunServer : IDisposable
    {
        private readonly ITransport transport;
        private readonly bool xor;

        public FakeStunServer(IImpairedNetwork network, IPEndPoint address, bool xorMapped)
        {
            xor = xorMapped;
            transport = network.CreateEndpoint(address);
            transport.Received += OnDatagram;
            transport.Start();
        }

        public IPEndPoint EndPoint { get { return transport.LocalEndPoint; } }
        public int Requests { get; private set; }
        /// <summary>True: receive, count, and stay silent.</summary>
        public bool Silent { get; set; }

        private void OnDatagram(byte[] datagram, IPEndPoint from)
        {
            int type;
            byte[] id;
            IPEndPoint ignored;
            if (!StunMessage.TryParse(datagram, out type, out id, out ignored)) return;
            if (type != StunMessage.TypeBindingRequest) return;
            Requests++;
            if (Silent) return;
            byte[] answer = StunMessage.BuildBindingSuccess(id, from, xor);
            transport.Send(answer, 0, answer.Length, from);
        }

        public void Dispose()
        {
            transport.Dispose();
        }
    }

    public enum FakeNatKind
    {
        /// <summary>One outside port per inside socket; anyone may send to it.</summary>
        FullCone = 0,
        /// <summary>One outside port per inside socket; only endpoints the socket has sent to may answer.</summary>
        PortRestricted = 1,
        /// <summary>A new outside port for every destination; only that destination may answer ("difficult").</summary>
        Symmetric = 2
    }

    /// <summary>
    /// A home router for tests, sitting on the in-memory network. PCs "behind" it get a transport with
    /// a private address; datagrams to the internet leave from the router's public address through a
    /// mapping, and what comes back is filtered the way that kind of router filters. PCs behind the
    /// same router reach each other directly by their private addresses (same /24).
    /// Use a different /24 for every router in one test: the in-memory network has one address space.
    /// </summary>
    public sealed class FakeNatRouter
    {
        private sealed class Mapping
        {
            public NatClient Owner;
            public ITransport Outside;
            public IPEndPoint OnlyPeer;                       // symmetric: the one destination
            public HashSet<ulong> SentTo = new HashSet<ulong>();
            public bool Forwarded;
            /// <summary>When something last went out through it.</summary>
            public long UsedMs;
        }

        private sealed class NatClient : ITransport
        {
            private readonly FakeNatRouter router;
            private readonly ITransport lan;
            private bool disposed;

            public event DatagramHandler Received;

            public NatClient(FakeNatRouter router, IPEndPoint privateEndPoint)
            {
                this.router = router;
                lan = router.network.CreateEndpoint(privateEndPoint);
                lan.Received += OnLan;
            }

            public IPEndPoint LocalEndPoint { get { return lan.LocalEndPoint; } }

            public void Start()
            {
                lan.Start();
            }

            public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
            {
                if (disposed || to == null) return;
                uint mine = ImpairedNetwork.AddressValue(lan.LocalEndPoint.Address) & 0xFFFFFF00u;
                uint target = ImpairedNetwork.AddressValue(to.Address);
                if (target == 0xFFFFFFFFu || (target & 0xFFFFFF00u) == mine)
                {
                    lan.Send(datagram, offset, count, to);       // same home network (or its broadcast)
                    return;
                }
                if (NetText.IsPrivate(to.Address)) return;       // somebody else's home network: unreachable
                router.SendOut(this, datagram, offset, count, to);
            }

            private void OnLan(byte[] datagram, IPEndPoint from)
            {
                uint mine = ImpairedNetwork.AddressValue(lan.LocalEndPoint.Address) & 0xFFFFFF00u;
                if ((ImpairedNetwork.AddressValue(from.Address) & 0xFFFFFF00u) != mine) return;
                Raise(datagram, from);
            }

            internal void Raise(byte[] datagram, IPEndPoint from)
            {
                DatagramHandler handler = Received;
                if (handler != null && !disposed) handler(datagram, from);
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                lan.Dispose();
                router.Forget(this);
            }
        }

        private readonly IImpairedNetwork network;
        private readonly IPAddress publicAddress;
        private readonly FakeNatKind kind;
        private readonly bool hairpin;
        private readonly object gate = new object();
        private readonly List<Mapping> mappings = new List<Mapping>();
        private int nextPort = 20000;

        public FakeNatRouter(IImpairedNetwork network, IPAddress publicAddress, FakeNatKind kind, bool hairpin)
        {
            if (network == null) throw new ArgumentNullException("network");
            if (publicAddress == null) throw new ArgumentNullException("publicAddress");
            this.network = network;
            this.publicAddress = publicAddress;
            this.kind = kind;
            this.hairpin = hairpin;
        }

        public IPAddress PublicAddress { get { return publicAddress; } }
        public int MappingCount { get { lock (gate) { ForgetSilentLocked(); return mappings.Count; } } }

        /// <summary>With ForgetAfterMs: the time this router lives in.</summary>
        public IClock Clock { get; set; }
        /// <summary>A port through which nothing has gone out for this long is closed again (0: never). Forwarded ports stay.</summary>
        public int ForgetAfterMs { get; set; }

        /// <summary>A socket of a PC behind this router.</summary>
        public ITransport CreateClient(IPEndPoint privateEndPoint)
        {
            return new NatClient(this, privateEndPoint);
        }

        /// <summary>An environment for a PC behind this router (its overlay opens its socket through here).</summary>
        public INetworkEnvironment CreateEnvironment(IPAddress privateAddress, IStun stun, IPortMapper mapper, IPEndPoint[] stunServers)
        {
            return new NatEnvironment(this, privateAddress, stun, mapper, stunServers);
        }

        /// <summary>A hand-made (or UPnP) port forward: public port -> the client's socket, open to everyone.</summary>
        public void Forward(int publicPort, ITransport client)
        {
            NatClient c = client as NatClient;
            if (c == null) throw new ArgumentException("not a client of a FakeNatRouter");
            lock (gate)
            {
                // The rule takes the port over from whatever happened to use it so far.
                for (int i = mappings.Count - 1; i >= 0; i--)
                {
                    if (mappings[i].Outside.LocalEndPoint.Port != publicPort) continue;
                    mappings[i].Outside.Dispose();
                    mappings.RemoveAt(i);
                }
                Mapping m = new Mapping();
                m.Owner = c;
                m.Forwarded = true;
                m.Outside = OpenOutside(m, publicPort);
                mappings.Add(m);
            }
        }

        private ITransport OpenOutside(Mapping m, int port)
        {
            ITransport t = network.CreateEndpoint(new IPEndPoint(publicAddress, port));
            t.Received += delegate(byte[] datagram, IPEndPoint from) { OnOutside(m, datagram, from); };
            t.Start();
            return t;
        }

        private void SendOut(NatClient client, byte[] datagram, int offset, int count, IPEndPoint to)
        {
            Mapping m;
            lock (gate)
            {
                if (to.Address.Equals(publicAddress) && !hairpin) return;
                ForgetSilentLocked();
                m = null;
                for (int i = 0; i < mappings.Count; i++)
                {
                    Mapping c = mappings[i];
                    if (!ReferenceEquals(c.Owner, client)) continue;
                    if (c.Forwarded)
                    {
                        // Who came in through a forwarded port is answered through it, on every kind of router.
                        if (kind != FakeNatKind.Symmetric || c.SentTo.Contains(ImpairedNetwork.KeyOf(to))) { m = c; break; }
                        continue;
                    }
                    if (kind == FakeNatKind.Symmetric && !SameEndPoint(c.OnlyPeer, to)) continue;
                    m = c;
                    break;
                }
                if (m == null)
                {
                    m = new Mapping();
                    m.Owner = client;
                    if (kind == FakeNatKind.Symmetric) m.OnlyPeer = to;
                    int port = 0;
                    if (kind != FakeNatKind.Symmetric)
                    {
                        // Like most home routers: keep the inside port number if it is free outside.
                        try
                        {
                            m.Outside = OpenOutside(m, client.LocalEndPoint.Port);
                            port = client.LocalEndPoint.Port;
                        }
                        catch (InvalidOperationException) { }
                    }
                    while (port == 0)
                    {
                        int candidate = nextPort++;
                        try
                        {
                            m.Outside = OpenOutside(m, candidate);
                            port = candidate;
                        }
                        catch (InvalidOperationException) { }
                    }
                    mappings.Add(m);
                }
                m.SentTo.Add(ImpairedNetwork.KeyOf(to));
                if (Clock != null) m.UsedMs = Clock.NowMs;
            }
            m.Outside.Send(datagram, offset, count, to);
        }

        private void OnOutside(Mapping m, byte[] datagram, IPEndPoint from)
        {
            lock (gate)
            {
                ForgetSilentLocked();
                if (!mappings.Contains(m)) return;
                if (m.Forwarded)
                {
                    m.SentTo.Add(ImpairedNetwork.KeyOf(from));
                }
                else
                {
                    if (kind == FakeNatKind.Symmetric && !SameEndPoint(m.OnlyPeer, from)) return;
                    if (kind == FakeNatKind.PortRestricted && !m.SentTo.Contains(ImpairedNetwork.KeyOf(from))) return;
                }
            }
            m.Owner.Raise(datagram, from);
        }

        private void ForgetSilentLocked()
        {
            if (Clock == null || ForgetAfterMs <= 0) return;
            for (int i = mappings.Count - 1; i >= 0; i--)
            {
                if (mappings[i].Forwarded || Clock.NowMs - mappings[i].UsedMs < ForgetAfterMs) continue;
                mappings[i].Outside.Dispose();
                mappings.RemoveAt(i);
            }
        }

        private void Forget(NatClient client)
        {
            lock (gate)
            {
                for (int i = mappings.Count - 1; i >= 0; i--)
                {
                    if (!ReferenceEquals(mappings[i].Owner, client)) continue;
                    mappings[i].Outside.Dispose();
                    mappings.RemoveAt(i);
                }
            }
        }

        private static bool SameEndPoint(IPEndPoint a, IPEndPoint b)
        {
            return a != null && b != null && a.Port == b.Port && a.Address.Equals(b.Address);
        }

        private sealed class NatEnvironment : INetworkEnvironment
        {
            private readonly FakeNatRouter router;
            private readonly IPAddress privateAddress;
            private readonly IStun stun;
            private readonly IPortMapper mapper;
            private readonly IPEndPoint[] stunServers;

            public NatEnvironment(FakeNatRouter router, IPAddress privateAddress, IStun stun, IPortMapper mapper, IPEndPoint[] stunServers)
            {
                this.router = router;
                this.privateAddress = privateAddress;
                this.stun = stun;
                this.mapper = mapper;
                this.stunServers = stunServers ?? new IPEndPoint[0];
            }

            public IPortMapper PortMapper { get { return mapper; } }

            public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount)
            {
                if (portCount < 1) portCount = 1;
                for (int i = 0; i < portCount; i++)
                {
                    try
                    {
                        return router.CreateClient(new IPEndPoint(privateAddress, preferredPort + i));
                    }
                    catch (InvalidOperationException) { }
                }
                throw new IOException("No free network port was found for " + Proto.AppName + ".");
            }

            public IPEndPoint[] ResolveStunServers() { return (IPEndPoint[])stunServers.Clone(); }
            public IPAddress[] GetLanAddresses() { return new IPAddress[] { privateAddress }; }

            public IPAddress[] GetBroadcastAddresses()
            {
                byte[] b = privateAddress.GetAddressBytes();
                b[3] = 255;
                return new IPAddress[] { new IPAddress(b) };
            }

            public IStun CreateStun() { return stun; }
        }
    }
}
