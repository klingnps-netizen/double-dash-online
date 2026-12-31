using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Ddo.NetOverlay
{
    /// <summary>
    /// The real UDP socket. One receive thread at above-normal priority; sends never block (a full
    /// send buffer drops the datagram and counts it). Windows' "connection reset" behaviour for UDP is
    /// switched off, so an unreachable peer can never break the socket.
    /// </summary>
    public sealed class UdpTransport : ITransport
    {
        private const int SioUdpConnReset = unchecked((int)0x9800000C);

        private readonly Socket socket;
        private readonly ILog log;
        private readonly IPEndPoint local;
        private readonly object gate = new object();
        private Thread thread;
        private volatile bool closed;
        private long sendDrops;
        private bool handlerFaultLogged;

        public event DatagramHandler Received;

        /// <summary>Binds at once. Throws SocketException if the port cannot be bound.</summary>
        public UdpTransport(IPAddress bindAddress, int port, ILog log)
        {
            this.log = log ?? NullLog.Instance;
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.ExclusiveAddressUse = true;
                s.Bind(new IPEndPoint(bindAddress, port));
                try { s.IOControl(SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null); }
                catch (SocketException) { }
                catch (InvalidOperationException) { }
                catch (NotSupportedException) { }
                try { s.EnableBroadcast = true; }
                catch (SocketException) { }
                try { s.ReceiveBufferSize = 1 << 20; }
                catch (SocketException) { }
                try { s.SendBufferSize = 1 << 18; }
                catch (SocketException) { }
                s.Blocking = false;
                local = (IPEndPoint)s.LocalEndPoint;
            }
            catch
            {
                s.Close();
                throw;
            }
            socket = s;
        }

        public IPEndPoint LocalEndPoint { get { return local; } }

        /// <summary>Datagrams that could not be queued because the send buffer was full.</summary>
        public long SendDrops { get { return Interlocked.Read(ref sendDrops); } }

        public void Start()
        {
            lock (gate)
            {
                if (thread != null || closed) return;
                thread = new Thread(ReceiveLoop);
                thread.IsBackground = true;
                thread.Name = "ddo-overlay-rx";
                thread.Priority = ThreadPriority.AboveNormal;
                thread.Start();
            }
        }

        public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
        {
            if (closed || datagram == null || to == null) return;
            if (offset < 0 || count < 0 || offset + count > datagram.Length) return;
            try
            {
                socket.SendTo(datagram, offset, count, SocketFlags.None, to);
            }
            catch (SocketException e)
            {
                if (e.SocketErrorCode == SocketError.WouldBlock || e.SocketErrorCode == SocketError.NoBufferSpaceAvailable)
                {
                    Interlocked.Increment(ref sendDrops);
                }
                // unreachable, refused, no route: best effort, nothing to do
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
        }

        private void ReceiveLoop()
        {
            byte[] buffer = new byte[2048];
            while (!closed)
            {
                try
                {
                    if (!socket.Poll(200000, SelectMode.SelectRead)) continue;
                    EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    int n = socket.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref remote);
                    if (n <= 0) continue;
                    byte[] datagram = new byte[n];
                    Buffer.BlockCopy(buffer, 0, datagram, 0, n);
                    DatagramHandler handler = Received;
                    if (handler == null) continue;
                    try
                    {
                        handler(datagram, (IPEndPoint)remote);
                    }
                    catch (Exception e)
                    {
                        if (!handlerFaultLogged)
                        {
                            handlerFaultLogged = true;
                            log.App("overlay", "A network handler failed (" + e.GetType().Name + "). The datagram was dropped.");
                        }
                    }
                }
                catch (SocketException e)
                {
                    if (closed) break;
                    SocketError code = e.SocketErrorCode;
                    if (code == SocketError.WouldBlock || code == SocketError.ConnectionReset
                        || code == SocketError.MessageSize || code == SocketError.Interrupted
                        || code == SocketError.NetworkReset || code == SocketError.TimedOut)
                    {
                        continue;
                    }
                    Thread.Sleep(1);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception)
                {
                    if (closed) break;
                    Thread.Sleep(1);
                }
            }
        }

        public void Dispose()
        {
            Thread t;
            lock (gate)
            {
                if (closed) return;
                closed = true;
                t = thread;
            }
            try { socket.Close(); }
            catch (Exception) { }
            if (t != null && t != Thread.CurrentThread)
            {
                t.Join(1000);
            }
        }
    }
}
