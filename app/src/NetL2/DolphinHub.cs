using System;
using System.Net;
using System.Net.Sockets;

namespace Ddo.NetL2
{
    /// <summary>
    /// Several Dolphins on one PC, all pointed at the same loopback port (DESIGN 1.5 way (a)).
    /// The hub owns the one socket and gives each room slot its own IDolphinPort; a Dolphin lands
    /// in the seat of the adapter address it was started with (00:09:bf:77:01:0N+1 = slot N).
    /// For the lab and for tests only - the product uses one port per app.
    /// </summary>
    public sealed class DolphinHub : IDisposable
    {
        private readonly object gate = new object();
        private readonly DolphinPortOptions options;
        private readonly ILog log;
        private readonly LoopbackSocket socket = new LoopbackSocket();
        private readonly DolphinPort[] seats = new DolphinPort[Proto.MaxPlayers];
        private long unroutable;

        public DolphinHub(DolphinPortOptions options, IClock clock, ILog log)
        {
            this.options = options ?? new DolphinPortOptions();
            this.log = log ?? NullLog.Instance;
            for (int i = 0; i < seats.Length; i++)
            {
                seats[i] = new DolphinPort(this, clock, this.log);
                seats[i].Start();
            }
        }

        /// <summary>Binds the shared socket. Throws PortBusyException.</summary>
        public void Start()
        {
            try
            {
                socket.Open(options.BindAddress, options.Port, HandleDatagram, "ddo-dolphin-hub");
            }
            catch (SocketException e)
            {
                throw new PortBusyException("The port the game needs on this PC is already in use.", e);
            }
            log.App("l2", "Hub is listening for games on this PC.");
        }

        public void Stop()
        {
            socket.Close();
        }

        public void Dispose()
        {
            Stop();
        }

        public bool IsRunning { get { return socket.IsOpen; } }
        public IPEndPoint LocalEndPoint { get { return socket.LocalEndPoint; } }

        /// <summary>The port of one seat. Its Start/Stop only switch that seat on and off.</summary>
        public IDolphinPort GetPort(int slot)
        {
            if (!SlotAddress.IsValidSlot(slot)) throw new ArgumentOutOfRangeException("slot");
            return seats[slot];
        }

        /// <summary>Datagrams that belonged to no seat (no slot address in them, sender unknown).</summary>
        public long UnroutableDatagrams { get { lock (gate) { return unroutable; } } }

        internal bool Send(byte[] data, int length, IPEndPoint to)
        {
            return socket.Send(data, length, to);
        }

        internal void HandleDatagram(byte[] buffer, int length, IPEndPoint from)
        {
            if (buffer == null || from == null || length < 0 || length > buffer.Length) return;

            // 1. A sender some seat already knows.
            for (int i = 0; i < seats.Length; i++)
            {
                IPEndPoint known = seats[i].ClientEndPoint;
                if (known != null && known.Equals(from))
                {
                    seats[i].HandleDatagram(buffer, length, from);
                    return;
                }
            }

            // 2. A new sender: the seat is named by the slot address in "connect;dolphin<address>;"
            //    or by the source address of a frame.
            int slot = -1;
            if (length >= 8 + 24 && buffer[0] == (byte)'c' && buffer[1] == (byte)'o' && buffer[7] == (byte)';')
            {
                string id = System.Text.Encoding.ASCII.GetString(buffer, 8, 24);
                byte[] mac = DolphinPort.ParseDolphinId(id);
                if (mac != null) slot = SlotAddress.SlotOfMac(mac, 0);
            }
            else if (length >= 4 + 12 && buffer[0] == (byte)'e' && buffer[1] == (byte)';' && buffer[2] == (byte)'e' && buffer[3] == (byte)';')
            {
                slot = SlotAddress.SlotOfMac(buffer, 4 + 6);
            }

            if (slot < 0)
            {
                lock (gate) { unroutable++; }
                return;
            }
            seats[slot].HandleDatagram(buffer, length, from);
        }
    }
}
