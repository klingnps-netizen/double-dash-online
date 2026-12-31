using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Ddo.NetL2
{
    /// <summary>A datagram that arrived. The buffer is reused: copy what you keep before returning.</summary>
    internal delegate void DatagramHandler(byte[] buffer, int length, IPEndPoint from);

    /// <summary>
    /// One UDP socket bound to a loopback address, with its receive thread. Used by the Dolphin
    /// port and the Dolphin hub. It refuses to bind anything that is not loopback, so nothing in
    /// this package can listen on a real network.
    /// </summary>
    internal sealed class LoopbackSocket
    {
        private readonly object sendGate = new object();
        private Socket socket;
        private Thread thread;
        private volatile bool running;
        private DatagramHandler handler;
        private IPEndPoint localEndPoint;
        private long oversizedDatagrams;

        public bool IsOpen { get { return running; } }
        public IPEndPoint LocalEndPoint { get { return localEndPoint; } }
        public long OversizedDatagrams { get { return Interlocked.Read(ref oversizedDatagrams); } }

        /// <summary>Throws ArgumentException for a non-loopback address and SocketException when the port cannot be bound.</summary>
        public void Open(string bindAddress, int port, DatagramHandler onDatagram, string threadName)
        {
            if (running) return;
            IPAddress address;
            if (!IPAddress.TryParse(bindAddress, out address)
                || address.AddressFamily != AddressFamily.InterNetwork
                || !IPAddress.IsLoopback(address))
            {
                throw new ArgumentException("The game link may only listen on this PC (a 127.x.x.x address).");
            }
            if (port < 0 || port > 65535) throw new ArgumentException("The game link port is out of range.");

            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                s.ExclusiveAddressUse = true;
                try
                {
                    // Windows reports "connection reset" on a UDP socket after sending to a port
                    // nobody listens on (a Dolphin that has just closed). Switch that off.
                    s.IOControl(unchecked((int)0x9800000C), new byte[] { 0, 0, 0, 0 }, null);
                }
                catch (Exception)
                {
                }
                try
                {
                    s.ReceiveBufferSize = 1024 * 1024;
                    s.SendBufferSize = 512 * 1024;
                }
                catch (Exception)
                {
                }
                s.Bind(new IPEndPoint(address, port));
            }
            catch (Exception)
            {
                try { s.Close(); } catch (Exception) { }
                throw;
            }

            socket = s;
            localEndPoint = (IPEndPoint)s.LocalEndPoint;
            handler = onDatagram;
            running = true;
            Thread t = new Thread(ReceiveLoop);
            t.IsBackground = true;
            t.Name = threadName ?? "ddo-l2";
            try { t.Priority = ThreadPriority.AboveNormal; } catch (Exception) { }
            thread = t;
            t.Start(s);
        }

        public void Close()
        {
            Socket s;
            Thread t;
            lock (sendGate)
            {
                if (!running && socket == null) return;
                running = false;
                s = socket;
                t = thread;
                socket = null;
                thread = null;
            }
            if (s != null)
            {
                try { s.Close(); } catch (Exception) { }
            }
            if (t != null && t != Thread.CurrentThread)
            {
                try { t.Join(2000); } catch (Exception) { }
            }
        }

        /// <summary>Best effort; false when the socket is closed or the send failed. Never throws.</summary>
        public bool Send(byte[] data, int length, IPEndPoint to)
        {
            if (data == null || to == null || length < 0 || length > data.Length) return false;
            lock (sendGate)
            {
                Socket s = socket;
                if (s == null || !running) return false;
                try
                {
                    s.SendTo(data, 0, length, SocketFlags.None, to);
                    return true;
                }
                catch (SocketException)
                {
                    return false;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        private void ReceiveLoop(object state)
        {
            Socket s = (Socket)state;
            // Larger than anything Dolphin sends (4 + 2047), so an oversized datagram is seen whole
            // and counted instead of raising an error.
            byte[] buffer = new byte[65536];
            int errorsInARow = 0;
            while (running)
            {
                int length;
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                try
                {
                    length = s.ReceiveFrom(buffer, 0, buffer.Length, SocketFlags.None, ref from);
                    errorsInARow = 0;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException e)
                {
                    if (!running) break;
                    if (e.SocketErrorCode == SocketError.MessageSize)
                    {
                        Interlocked.Increment(ref oversizedDatagrams);
                        continue;
                    }
                    if (e.SocketErrorCode == SocketError.Interrupted
                        || e.SocketErrorCode == SocketError.NotSocket
                        || e.SocketErrorCode == SocketError.OperationAborted
                        || e.SocketErrorCode == SocketError.Shutdown)
                    {
                        break;
                    }
                    errorsInARow++;
                    if (errorsInARow > 50) Thread.Sleep(10);
                    continue;
                }
                catch (Exception)
                {
                    if (!running) break;
                    errorsInARow++;
                    if (errorsInARow > 50) Thread.Sleep(10);
                    continue;
                }

                DatagramHandler h = handler;
                if (h == null) continue;
                try
                {
                    h(buffer, length, from as IPEndPoint);
                }
                catch (Exception)
                {
                    // A handler must never take the receive thread down. The owner counts and logs.
                }
            }
        }
    }
}
