using System;
using System.Net;
using System.Security.Cryptography;

namespace Ddo.NetOverlay
{
    /// <summary>The few pieces of STUN (RFC 5389) the connection test needs: a Binding Request and reading the answer.</summary>
    public static class StunMessage
    {
        public const int HeaderBytes = 20;
        public const int TypeBindingRequest = 0x0001;
        public const int TypeBindingSuccess = 0x0101;
        public const int TypeBindingError = 0x0111;
        public const int AttrMappedAddress = 0x0001;
        public const int AttrXorMappedAddress = 0x0020;
        /// <summary>The number some older servers use for XOR-MAPPED-ADDRESS.</summary>
        public const int AttrXorMappedAddressOld = 0x8020;

        private static readonly byte[] Cookie = { 0x21, 0x12, 0xA4, 0x42 };

        /// <summary>First byte 0x00 or 0x01, at least a header, magic cookie in bytes 4-7.</summary>
        public static bool LooksLikeStun(byte[] datagram)
        {
            if (datagram == null || datagram.Length < HeaderBytes) return false;
            if (datagram[0] != 0x00 && datagram[0] != 0x01) return false;
            return datagram[4] == Cookie[0] && datagram[5] == Cookie[1] && datagram[6] == Cookie[2] && datagram[7] == Cookie[3];
        }

        /// <summary>A 20-byte Binding Request: type 0x0001, length 0, cookie, the 12-byte transaction id.</summary>
        public static byte[] BuildBindingRequest(byte[] transactionId)
        {
            if (transactionId == null || transactionId.Length != 12) throw new ArgumentException("transaction id must be 12 bytes");
            byte[] m = new byte[HeaderBytes];
            Bytes.WriteU16(m, 0, TypeBindingRequest);
            Bytes.WriteU16(m, 2, 0);
            Buffer.BlockCopy(Cookie, 0, m, 4, 4);
            Buffer.BlockCopy(transactionId, 0, m, 8, 12);
            return m;
        }

        /// <summary>
        /// Reads any well-formed STUN message. mapped is the XOR-MAPPED-ADDRESS (IPv4) if present,
        /// else the MAPPED-ADDRESS, else null. False if the bytes are not a well-formed STUN message.
        /// Never throws.
        /// </summary>
        public static bool TryParse(byte[] datagram, out int messageType, out byte[] transactionId, out IPEndPoint mapped)
        {
            messageType = 0;
            transactionId = null;
            mapped = null;
            if (!LooksLikeStun(datagram)) return false;
            if ((datagram[0] & 0xC0) != 0) return false;
            int length = Bytes.ReadU16(datagram, 2);
            if ((length & 3) != 0) return false;
            if (HeaderBytes + length > datagram.Length) return false;
            messageType = Bytes.ReadU16(datagram, 0);
            transactionId = Bytes.Slice(datagram, 8, 12);

            IPEndPoint plain = null;
            IPEndPoint xored = null;
            int pos = HeaderBytes;
            int end = HeaderBytes + length;
            while (pos + 4 <= end)
            {
                int type = Bytes.ReadU16(datagram, pos);
                int size = Bytes.ReadU16(datagram, pos + 2);
                int value = pos + 4;
                if (value + size > end) return false;
                if ((type == AttrXorMappedAddress || type == AttrXorMappedAddressOld) && xored == null)
                {
                    xored = ReadAddress(datagram, value, size, true);
                }
                else if (type == AttrMappedAddress && plain == null)
                {
                    plain = ReadAddress(datagram, value, size, false);
                }
                pos = value + ((size + 3) & ~3);
            }
            mapped = xored ?? plain;
            return true;
        }

        private static IPEndPoint ReadAddress(byte[] d, int value, int size, bool xor)
        {
            if (size < 8) return null;
            if (d[value + 1] != 0x01) return null;       // IPv4 only
            int port = Bytes.ReadU16(d, value + 2);
            byte[] address = Bytes.Slice(d, value + 4, 4);
            if (xor)
            {
                port ^= 0x2112;
                for (int i = 0; i < 4; i++) address[i] ^= Cookie[i];
            }
            return new IPEndPoint(new IPAddress(address), port);
        }

        /// <summary>For tests and the in-memory test server: a Binding Success with one XOR-MAPPED-ADDRESS.</summary>
        public static byte[] BuildBindingSuccess(byte[] transactionId, IPEndPoint mapped, bool xor)
        {
            if (transactionId == null || transactionId.Length != 12) throw new ArgumentException("transaction id must be 12 bytes");
            byte[] m = new byte[HeaderBytes + 12];
            Bytes.WriteU16(m, 0, TypeBindingSuccess);
            Bytes.WriteU16(m, 2, 12);
            Buffer.BlockCopy(Cookie, 0, m, 4, 4);
            Buffer.BlockCopy(transactionId, 0, m, 8, 12);
            Bytes.WriteU16(m, 20, xor ? AttrXorMappedAddress : AttrMappedAddress);
            Bytes.WriteU16(m, 22, 8);
            m[24] = 0;
            m[25] = 0x01;
            byte[] address = mapped.Address.GetAddressBytes();
            int port = mapped.Port;
            if (xor)
            {
                port ^= 0x2112;
                for (int i = 0; i < 4; i++) address[i] ^= Cookie[i];
            }
            Bytes.WriteU16(m, 26, port);
            Buffer.BlockCopy(address, 0, m, 28, 4);
            return m;
        }
    }

    /// <summary>
    /// Minimal STUN Binding client that shares the overlay's socket. One request per server,
    /// retransmitted every StunRetransmitMs; a server that has not answered StunTimeoutMs after the
    /// start counts as silent. Driven by Tick() and HandleDatagram(); never blocks.
    /// </summary>
    public sealed class StunClient : IStun
    {
        private sealed class Query
        {
            public IPEndPoint Server;
            public byte[] TransactionId;
            public byte[] Request;
            public long NextSendMs;
            public bool Done;
            public IPEndPoint Mapped;
        }

        private readonly object gate = new object();
        private readonly IClock clock;
        private ITransport transport;
        private Query[] queries = new Query[0];
        private long startedMs;
        private StunState state = StunState.Idle;

        public StunClient(IClock clock)
        {
            if (clock == null) throw new ArgumentNullException("clock");
            this.clock = clock;
        }

        public StunResult Result
        {
            get
            {
                lock (gate)
                {
                    StunResult r = new StunResult();
                    r.State = state;
                    r.Mapped = new IPEndPoint[queries.Length];
                    int answers = 0;
                    for (int i = 0; i < queries.Length; i++)
                    {
                        r.Mapped[i] = queries[i].Mapped;
                        if (queries[i].Mapped != null) answers++;
                    }
                    r.Answers = answers;
                    return r;
                }
            }
        }

        public void Begin(ITransport transport, IPEndPoint[] servers)
        {
            lock (gate)
            {
                this.transport = transport;
                int n = servers == null ? 0 : servers.Length;
                queries = new Query[n];
                long now = clock.NowMs;
                startedMs = now;
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
                {
                    for (int i = 0; i < n; i++)
                    {
                        Query q = new Query();
                        q.Server = servers[i];
                        q.TransactionId = new byte[12];
                        rng.GetBytes(q.TransactionId);
                        q.Request = StunMessage.BuildBindingRequest(q.TransactionId);
                        q.NextSendMs = now;
                        if (q.Server == null) q.Done = true;
                        queries[i] = q;
                    }
                }
                state = (n == 0 || transport == null) ? StunState.Done : StunState.Running;
                if (state == StunState.Running) SendDue(now);
            }
        }

        public bool HandleDatagram(byte[] datagram, IPEndPoint from)
        {
            if (!StunMessage.LooksLikeStun(datagram)) return false;
            int type;
            byte[] id;
            IPEndPoint mapped;
            if (!StunMessage.TryParse(datagram, out type, out id, out mapped)) return true;   // STUN-shaped but broken: consumed
            lock (gate)
            {
                if (state != StunState.Running) return true;
                for (int i = 0; i < queries.Length; i++)
                {
                    Query q = queries[i];
                    if (q.Done || !Bytes.Same(q.TransactionId, 0, id, 0, 12)) continue;
                    if (type == StunMessage.TypeBindingSuccess)
                    {
                        if (mapped != null && mapped.Port != 0)
                        {
                            q.Mapped = mapped;
                            q.Done = true;
                        }
                    }
                    else if (type == StunMessage.TypeBindingError)
                    {
                        q.Done = true;
                    }
                    break;
                }
                CheckDone();
            }
            return true;
        }

        public void Tick()
        {
            lock (gate)
            {
                if (state != StunState.Running) return;
                long now = clock.NowMs;
                if (now - startedMs >= Proto.StunTimeoutMs)
                {
                    for (int i = 0; i < queries.Length; i++) queries[i].Done = true;
                    state = StunState.Done;
                    return;
                }
                SendDue(now);
            }
        }

        private void SendDue(long now)
        {
            for (int i = 0; i < queries.Length; i++)
            {
                Query q = queries[i];
                if (q.Done || now < q.NextSendMs) continue;
                q.NextSendMs = now + Proto.StunRetransmitMs;
                transport.Send(q.Request, 0, q.Request.Length, q.Server);
            }
        }

        private void CheckDone()
        {
            for (int i = 0; i < queries.Length; i++)
            {
                if (!queries[i].Done) return;
            }
            state = StunState.Done;
        }
    }
}
