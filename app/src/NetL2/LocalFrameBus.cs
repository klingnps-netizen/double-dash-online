using System;
using System.Threading;

namespace Ddo.NetL2
{
    /// <summary>
    /// An overlay stand-in that lives in one process: up to 8 frame carriers, one per slot, joined
    /// directly. A frame sent on one carrier is handed, on the sender's thread, to every carrier
    /// named in the target mask. Used by the hub (several Dolphins on one PC) and by tests.
    /// It carries exactly what IFrameCarrier promises: one copy per target (the "duplicate" send
    /// is counted but the repeat is not delivered, as the real overlay drops it), nothing to a
    /// slot nobody has asked a carrier for, nothing back to the sender.
    /// </summary>
    public sealed class LocalFrameBus
    {
        private sealed class Seat : IFrameCarrier
        {
            private readonly LocalFrameBus bus;
            private readonly int slot;

            public Seat(LocalFrameBus bus, int slot)
            {
                this.bus = bus;
                this.slot = slot;
            }

            public event PeerFrameHandler FrameReceived;

            public void SendFrame(int targetMask, byte[] frame, bool duplicate)
            {
                bus.Send(slot, targetMask, frame, duplicate);
            }

            public void Receive(int fromSlot, byte[] frame)
            {
                PeerFrameHandler h = FrameReceived;
                if (h != null) h(fromSlot, frame);
            }
        }

        private readonly object gate = new object();
        private readonly Seat[] seats = new Seat[Proto.MaxPlayers];
        private long framesCarried;
        private long datagramsSent;
        private long duplicateSends;
        private long toAbsentSlot;

        /// <summary>
        /// Test hook: return false to lose the frame on its way from one slot to another
        /// (arguments: from slot, to slot, frame). Null = nothing is lost.
        /// </summary>
        public Func<int, int, byte[], bool> Deliverable;

        /// <summary>The carrier for one slot. The same object every time.</summary>
        public IFrameCarrier GetCarrier(int slot)
        {
            if (!SlotAddress.IsValidSlot(slot)) throw new ArgumentOutOfRangeException("slot");
            lock (gate)
            {
                if (seats[slot] == null) seats[slot] = new Seat(this, slot);
                return seats[slot];
            }
        }

        /// <summary>Frames handed to a receiving carrier (one per target).</summary>
        public long FramesCarried { get { return Interlocked.Read(ref framesCarried); } }
        /// <summary>Datagrams the real overlay would have put on the wire (a duplicate send counts twice).</summary>
        public long DatagramsSent { get { return Interlocked.Read(ref datagramsSent); } }
        /// <summary>SendFrame calls that asked for a duplicate.</summary>
        public long DuplicateSends { get { return Interlocked.Read(ref duplicateSends); } }
        /// <summary>Targets that had no carrier (nobody in that slot on this bus).</summary>
        public long ToAbsentSlot { get { return Interlocked.Read(ref toAbsentSlot); } }

        private void Send(int fromSlot, int targetMask, byte[] frame, bool duplicate)
        {
            if (frame == null) return;
            if (duplicate) Interlocked.Increment(ref duplicateSends);
            for (int to = 0; to < seats.Length; to++)
            {
                if (to == fromSlot || (targetMask & (1 << to)) == 0) continue;
                Seat seat;
                lock (gate) { seat = seats[to]; }
                if (seat == null)
                {
                    Interlocked.Increment(ref toAbsentSlot);
                    continue;
                }
                Interlocked.Add(ref datagramsSent, duplicate ? 2 : 1);
                Func<int, int, byte[], bool> deliverable = Deliverable;
                if (deliverable != null && !deliverable(fromSlot, to, frame)) continue;
                // "The array belongs to the receiver": every receiver gets its own copy.
                byte[] copy = new byte[frame.Length];
                Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
                Interlocked.Increment(ref framesCarried);
                seat.Receive(fromSlot, copy);
            }
        }
    }
}
