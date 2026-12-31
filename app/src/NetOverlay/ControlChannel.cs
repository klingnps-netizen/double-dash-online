using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Ddo.NetOverlay
{
    /// <summary>
    /// One direction pair of the reliable control channel (CONTRACTS.md section 5), without any
    /// socket: the overlay hands it payloads and the clock, and sends what it returns.
    ///
    /// Sending: a message is cut into fragments of at most 1100 bytes with consecutive unit numbers.
    /// A unit may be on the wire only while it is less than 32 above the lowest unacknowledged unit.
    /// Each unit is retransmitted after 200 ms, then 400, 800, 1600, 1600 ...; a unit still
    /// unacknowledged 10 s after its first send means the peer is lost.
    ///
    /// Receiving: every CONTROL payload is answered with an ACK payload; units are handed on strictly
    /// in order and FIRST..LAST joined into one message.
    /// </summary>
    public sealed class ControlChannel
    {
        private sealed class Unit
        {
            public uint Number;
            public byte[] Payload;      // unit number | flags | fragment
            public long FirstSentMs = -1;
            public long NextDueMs;
            public int IntervalMs;
        }

        /// <summary>Most bytes that may wait unsent before SendControl says no.</summary>
        public const int MaxQueuedBytes = 1 << 20;

        // ---- sending ----
        private readonly List<Unit> flight = new List<Unit>();      // sent, not acknowledged; ascending
        private readonly Queue<Unit> waiting = new Queue<Unit>();   // not sent yet
        private uint nextUnit = 1;
        private long queuedBytes;

        // ---- receiving ----
        private uint cumulative;                                     // every unit <= this was received
        private readonly Dictionary<uint, byte[]> early = new Dictionary<uint, byte[]>();
        private MemoryStream assembling;
        private long brokenMessages;
        private long retransmits;

        /// <summary>True while anything is unsent or unacknowledged.</summary>
        public bool HasWork { get { return flight.Count > 0 || waiting.Count > 0; } }
        public int UnacknowledgedUnits { get { return flight.Count; } }
        public int WaitingUnits { get { return waiting.Count; } }
        /// <summary>Messages thrown away because they were too long or their FIRST/LAST pattern broke.</summary>
        public long BrokenMessages { get { return brokenMessages; } }
        public long Retransmits { get { return retransmits; } }
        public uint ReceivedThrough { get { return cumulative; } }

        /// <summary>Queues one message. False if it is empty, too long, or too much is already waiting.</summary>
        public bool Enqueue(string json)
        {
            if (json == null) return false;
            byte[] bytes;
            try { bytes = Encoding.UTF8.GetBytes(json); }
            catch (ArgumentException) { return false; }
            if (bytes.Length == 0 || bytes.Length > Proto.ControlMaxMessageBytes) return false;
            if (queuedBytes + bytes.Length > MaxQueuedBytes) return false;
            int offset = 0;
            while (offset < bytes.Length)
            {
                int take = Math.Min(Proto.ControlFragmentBytes, bytes.Length - offset);
                byte flags = 0;
                if (offset == 0) flags |= Wire.ControlFirst;
                if (offset + take == bytes.Length) flags |= Wire.ControlLast;
                Unit u = new Unit();
                u.Number = nextUnit++;
                u.Payload = new byte[5 + take];
                Bytes.WriteU32(u.Payload, 0, u.Number);
                u.Payload[4] = flags;
                Buffer.BlockCopy(bytes, offset, u.Payload, 5, take);
                waiting.Enqueue(u);
                queuedBytes += take;
                offset += take;
            }
            return true;
        }

        /// <summary>
        /// Adds to output every CONTROL payload that must go out now: new units the window allows, and
        /// units whose retransmit time has come.
        /// </summary>
        public void CollectDue(long nowMs, List<byte[]> output)
        {
            for (int i = 0; i < flight.Count; i++)
            {
                Unit u = flight[i];
                if (nowMs >= u.NextDueMs)
                {
                    u.IntervalMs = Math.Min(u.IntervalMs * 2, Proto.ControlRetransmitMaxMs);
                    u.NextDueMs = nowMs + u.IntervalMs;
                    retransmits++;
                    output.Add(u.Payload);
                }
            }
            while (waiting.Count > 0)
            {
                Unit u = waiting.Peek();
                uint lowest = flight.Count > 0 ? flight[0].Number : u.Number;
                if (u.Number - lowest >= (uint)Proto.ControlWindow) break;
                waiting.Dequeue();
                u.FirstSentMs = nowMs;
                u.IntervalMs = Proto.ControlRetransmitFirstMs;
                u.NextDueMs = nowMs + u.IntervalMs;
                flight.Add(u);
                output.Add(u.Payload);
            }
        }

        /// <summary>True once some unit has been unacknowledged for ControlGiveUpMs since its first send.</summary>
        public bool HasGivenUp(long nowMs)
        {
            // flight is in ascending unit order, and units are first sent in that order.
            return flight.Count > 0 && nowMs - flight[0].FirstSentMs >= Proto.ControlGiveUpMs;
        }

        /// <summary>Throws away everything not yet delivered to the peer.</summary>
        public void DiscardOutgoing()
        {
            flight.Clear();
            waiting.Clear();
            queuedBytes = 0;
        }

        /// <summary>An ACK payload from the peer. False if malformed.</summary>
        public bool OnAck(byte[] payload)
        {
            if (payload == null || payload.Length != 8) return false;
            uint cum = Bytes.ReadU32(payload, 0);
            uint mask = Bytes.ReadU32(payload, 4);
            if (cum >= nextUnit) return false;          // acknowledges something never sent
            for (int i = flight.Count - 1; i >= 0; i--)
            {
                Unit u = flight[i];
                bool acked = u.Number <= cum;
                if (!acked)
                {
                    uint ahead = u.Number - cum - 1;
                    if (ahead < 32 && (mask & (1u << (int)ahead)) != 0) acked = true;
                }
                if (acked)
                {
                    queuedBytes -= u.Payload.Length - 5;
                    flight.RemoveAt(i);
                }
            }
            if (queuedBytes < 0) queuedBytes = 0;
            return true;
        }

        /// <summary>
        /// A CONTROL payload from the peer. Complete messages are added to delivered, in order.
        /// Returns the ACK payload to send back (always, also for repeats), or null if the payload
        /// was malformed.
        /// </summary>
        public byte[] OnControl(byte[] payload, List<string> delivered)
        {
            if (payload == null || payload.Length < 6 || payload.Length > 5 + Proto.ControlFragmentBytes) return null;
            uint number = Bytes.ReadU32(payload, 0);
            if (number == 0) return null;
            if ((payload[4] & ~(Wire.ControlFirst | Wire.ControlLast)) != 0) return null;
            if (number > cumulative && number - cumulative <= (uint)Proto.ControlWindow && !early.ContainsKey(number))
            {
                early[number] = payload;
            }
            byte[] unit;
            while (early.TryGetValue(cumulative + 1, out unit))
            {
                early.Remove(cumulative + 1);
                cumulative++;
                Accept(unit, delivered);
            }
            return BuildAck();
        }

        private void Accept(byte[] unit, List<string> delivered)
        {
            bool first = (unit[4] & Wire.ControlFirst) != 0;
            bool last = (unit[4] & Wire.ControlLast) != 0;
            if (first)
            {
                if (assembling != null) brokenMessages++;   // the message before never finished
                assembling = new MemoryStream();
            }
            else if (assembling == null)
            {
                // A continuation with nothing to continue: part of a message already thrown away.
                return;
            }
            if (assembling.Length + (unit.Length - 5) > Proto.ControlMaxMessageBytes)
            {
                brokenMessages++;
                assembling = null;
                return;
            }
            assembling.Write(unit, 5, unit.Length - 5);
            if (!last) return;
            byte[] whole = assembling.ToArray();
            assembling = null;
            string text;
            try
            {
                text = Encoding.UTF8.GetString(whole);
            }
            catch (ArgumentException)
            {
                brokenMessages++;
                return;
            }
            delivered.Add(text);
        }

        private byte[] BuildAck()
        {
            byte[] ack = new byte[8];
            Bytes.WriteU32(ack, 0, cumulative);
            uint mask = 0;
            if (early.Count > 0)
            {
                for (int i = 0; i < 32; i++)
                {
                    if (early.ContainsKey(cumulative + 1 + (uint)i)) mask |= 1u << i;
                }
            }
            Bytes.WriteU32(ack, 4, mask);
            return ack;
        }
    }
}
