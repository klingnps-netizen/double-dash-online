using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo.Tests
{
    /// <summary>
    /// The loopback "cable" between a fake Dolphin and the app's Dolphin port when the run is
    /// simulated (fake clock, one thread). Two ITransport ends; nothing moves until Pump(), which
    /// the world calls once per step and which drains both directions until quiet. That keeps a
    /// simulated run deterministic and free of re-entrant calls into a package.
    /// </summary>
    public sealed class MemoryCable
    {
        private sealed class End : ITransport
        {
            private readonly MemoryCable cable;
            private readonly IPEndPoint address;
            internal readonly Queue<KeyValuePair<byte[], IPEndPoint>> Inbox = new Queue<KeyValuePair<byte[], IPEndPoint>>();
            internal End Other;
            internal bool Started;
            internal bool Closed;

            internal End(MemoryCable cable, IPEndPoint address)
            {
                this.cable = cable;
                this.address = address;
            }

            public IPEndPoint LocalEndPoint { get { return address; } }
            public event DatagramHandler Received;

            public void Start() { Started = true; }

            public void Send(byte[] datagram, int offset, int count, IPEndPoint to)
            {
                if (Closed || Other.Closed) return;
                lock (cable.gate)
                {
                    Other.Inbox.Enqueue(new KeyValuePair<byte[], IPEndPoint>(Bytes.Slice(datagram, offset, count), address));
                }
            }

            internal void Hand(byte[] data, IPEndPoint from)
            {
                DatagramHandler h = Received;
                if (h != null && Started && !Closed) h(data, from);
            }

            public void Dispose() { Closed = true; }
        }

        private readonly object gate = new object();
        private readonly End app;
        private readonly End game;

        public MemoryCable(IPEndPoint appSide, IPEndPoint gameSide)
        {
            app = new End(this, appSide);
            game = new End(this, gameSide);
            app.Other = game;
            game.Other = app;
        }

        /// <summary>The end the Dolphin port listens on.</summary>
        public ITransport AppSide { get { return app; } }
        /// <summary>The end the fake Dolphin holds.</summary>
        public ITransport GameSide { get { return game; } }

        /// <summary>Moves everything queued, including whatever the receivers send in answer. Returns datagrams moved.</summary>
        public int Pump()
        {
            int moved = 0;
            for (int round = 0; round < 100000; round++)
            {
                KeyValuePair<byte[], IPEndPoint> item;
                End target;
                lock (gate)
                {
                    if (app.Inbox.Count > 0)
                    {
                        item = app.Inbox.Dequeue();
                        target = app;
                    }
                    else if (game.Inbox.Count > 0)
                    {
                        item = game.Inbox.Dequeue();
                        target = game;
                    }
                    else
                    {
                        return moved;
                    }
                }
                target.Hand(item.Key, item.Value);
                moved++;
            }
            throw new InvalidOperationException("The game cable never went quiet: two ends are answering each other without end.");
        }
    }
}
