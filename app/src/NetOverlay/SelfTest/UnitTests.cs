using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>Pieces tested on their own: control channel, in-memory network, STUN, connection advice.</summary>
    internal static class UnitTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("control_unit_fragments_and_order", ControlFragments);
            t.Add("control_unit_backoff_and_give_up", ControlBackoff);
            t.Add("control_unit_window_of_32", ControlWindow);
            t.Add("control_unit_lossy_reordered_pipe", ControlLossyPipe);
            t.Add("control_unit_broken_patterns", ControlBroken);
            t.Add("network_is_deterministic", NetworkDeterministic);
            t.Add("network_delay_jitter_loss_dup_reorder_block", NetworkImpairments);
            t.Add("network_broadcast_stays_in_subnet", NetworkBroadcast);
            t.Add("stun_parser_hand_made_responses", StunParser);
            t.Add("stun_client_two_servers", StunClientWorks);
            t.Add("stun_client_retransmit_and_timeout", StunClientTimeout);
            t.Add("connection_advice_table", AdviceTable);
            t.Add("fake_nat_router_kinds", FakeNatKinds);
        }

        // ------------------------------------------------------------------ control channel

        private static string Text(int length, int salt)
        {
            StringBuilder sb = new StringBuilder(length);
            sb.Append("{\"t\":\"x\",\"n\":").Append(salt).Append(",\"p\":\"");
            while (sb.Length < length - 2) sb.Append((char)('a' + (sb.Length * 7 + salt) % 26));
            sb.Append("\"}");
            return sb.ToString();
        }

        private static void ControlFragments()
        {
            ControlChannel a = new ControlChannel();
            ControlChannel b = new ControlChannel();
            string small = "{\"t\":\"go\",\"match\":3}";
            string exact = Text(Proto.ControlFragmentBytes, 1);
            string twoParts = Text(Proto.ControlFragmentBytes + 1, 2);
            string biggest = Text(Proto.ControlMaxMessageBytes, 3);
            string accents = "{\"name\":\"\u00e9\u00e8\u4e2d\u6587 \ud83c\udfc1\"}";
            Check.True(a.Enqueue(small), "small");
            Check.True(a.Enqueue(exact), "exactly one fragment");
            Check.True(a.Enqueue(twoParts), "one byte more");
            Check.True(a.Enqueue(biggest), "16384 bytes");
            Check.True(a.Enqueue(accents), "non-ASCII");
            Check.False(a.Enqueue(Text(Proto.ControlMaxMessageBytes + 1, 4)), "16385 bytes is refused");
            Check.False(a.Enqueue(""), "empty is refused");
            Check.False(a.Enqueue(null), "null is refused");

            List<string> got = new List<string>();
            List<byte[]> wire = new List<byte[]>();
            long now = 0;
            int guard = 0;
            int units = 0;
            while (a.HasWork && guard++ < 100)
            {
                wire.Clear();
                a.CollectDue(now, wire);
                for (int i = 0; i < wire.Count; i++)
                {
                    units++;
                    Check.True(wire[i].Length <= 5 + Proto.ControlFragmentBytes, "fragment size");
                    byte[] ack = b.OnControl(wire[i], got);
                    Check.NotNull(ack, "ack");
                    Check.True(a.OnAck(ack), "ack accepted");
                }
                now += 10;
            }
            Check.Equal(5, got.Count, "five messages");
            Check.Equal(small, got[0], "message 1");
            Check.Equal(exact, got[1], "message 2");
            Check.Equal(twoParts, got[2], "message 3");
            Check.Equal(biggest, got[3], "message 4");
            Check.Equal(accents, got[4], "message 5");
            Check.Equal(1 + 1 + 2 + 15 + 1, units, "fragment count (16384 bytes = 15 fragments of 1100)");
            Check.Equal(0L, a.Retransmits, "nothing was retransmitted");
            Check.Equal(0L, b.BrokenMessages, "nothing broken");
        }

        private static void ControlBackoff()
        {
            ControlChannel a = new ControlChannel();
            a.Enqueue("{\"t\":\"x\"}");
            List<byte[]> wire = new List<byte[]>();
            List<long> sendTimes = new List<long>();
            for (long now = 0; now <= 11000; now++)
            {
                if (a.HasGivenUp(now))
                {
                    Check.Equal(10000L, now, "gives up exactly 10 s after the first send");
                    break;
                }
                wire.Clear();
                a.CollectDue(now, wire);
                if (wire.Count > 0) sendTimes.Add(now);
            }
            long[] expected = { 0, 200, 600, 1400, 3000, 4600, 6200, 7800, 9400 };
            Check.Equal(expected.Length, sendTimes.Count, "number of sends before giving up");
            for (int i = 0; i < expected.Length; i++) Check.Equal(expected[i], sendTimes[i], "send " + i + " (200, 400, 800, 1600, 1600 ...)");
            Check.True(a.HasGivenUp(10000), "given up");
            a.DiscardOutgoing();
            Check.False(a.HasWork, "queue discarded");
            Check.False(a.HasGivenUp(20000), "nothing left to give up on");
        }

        private static void ControlWindow()
        {
            ControlChannel a = new ControlChannel();
            ControlChannel b = new ControlChannel();
            for (int i = 0; i < 100; i++) a.Enqueue("{\"i\":" + i + "}");
            List<byte[]> wire = new List<byte[]>();
            a.CollectDue(0, wire);
            Check.Equal(Proto.ControlWindow, wire.Count, "only 32 units go out unacknowledged");
            Check.Equal(32, a.UnacknowledgedUnits, "in flight");
            Check.Equal(68, a.WaitingUnits, "waiting");
            // Deliver everything except the very first unit: nothing can be handed on, the window cannot move.
            List<string> got = new List<string>();
            byte[] ack = null;
            for (int i = 1; i < wire.Count; i++) ack = b.OnControl(wire[i], got);
            Check.Equal(0, got.Count, "nothing delivered before unit 1");
            Check.Equal(0u, Bytes.ReadU32(ack, 0), "cumulative ack still 0");
            Check.Equal(0xFFFFFFFEu, Bytes.ReadU32(ack, 4), "mask: units 2..32 received (bit 0 = unit 1 missing)");
            a.OnAck(ack);
            Check.Equal(1, a.UnacknowledgedUnits, "only unit 1 is still unacknowledged");
            List<byte[]> more = new List<byte[]>();
            a.CollectDue(1, more);
            Check.Equal(0, more.Count, "window is pinned by unit 1 (span of 32)");
            // Unit 1 arrives: everything flows.
            ack = b.OnControl(wire[0], got);
            Check.Equal(32, got.Count, "all 32 delivered in order");
            for (int i = 0; i < 32; i++) Check.Equal("{\"i\":" + i + "}", got[i], "order " + i);
            Check.Equal(32u, Bytes.ReadU32(ack, 0), "cumulative 32");
            a.OnAck(ack);
            a.CollectDue(2, more);
            Check.Equal(32, more.Count, "next 32 go out");
            // A unit far ahead of the receiver's window is not kept.
            byte[] far = new byte[6];
            Bytes.WriteU32(far, 0, 500);
            far[4] = 3;
            far[5] = (byte)'x';
            ack = b.OnControl(far, got);
            Check.Equal(32u, Bytes.ReadU32(ack, 0), "still 32");
            Check.Equal(0u, Bytes.ReadU32(ack, 4), "far unit not buffered");
            // An ACK for units never sent is refused.
            byte[] bogus = new byte[8];
            Bytes.WriteU32(bogus, 0, 5000);
            Check.False(a.OnAck(bogus), "ack beyond what was sent");
            Check.False(a.OnAck(new byte[7]), "short ack");
        }

        private sealed class Flying
        {
            public long Due;
            public byte[] Data;
            public bool ToB;
            public bool IsAck;
        }

        private static void ControlLossyPipe()
        {
            // Two channels joined by a pipe that loses 30 %, duplicates 5 % and delays 5-120 ms (so it reorders).
            Random r = new Random(4242);
            ControlChannel a = new ControlChannel();
            ControlChannel b = new ControlChannel();
            List<string> sentA = new List<string>();
            List<string> sentB = new List<string>();
            List<string> gotA = new List<string>();
            List<string> gotB = new List<string>();
            List<Flying> air = new List<Flying>();
            List<byte[]> wire = new List<byte[]>();
            int nextA = 0;
            int nextB = 0;
            for (long now = 0; now < 600000; now++)
            {
                if (now % 50 == 0 && nextA < 300)
                {
                    string m = Text(nextA % 17 == 0 ? 16384 : 20 + r.Next(2500), nextA);
                    if (a.Enqueue(m)) { sentA.Add(m); nextA++; }
                }
                if (now % 70 == 0 && nextB < 200)
                {
                    string m = Text(20 + r.Next(400), 100000 + nextB);
                    if (b.Enqueue(m)) { sentB.Add(m); nextB++; }
                }
                Check.False(a.HasGivenUp(now) || b.HasGivenUp(now), "no give-up at 30 % loss (t=" + now + ")");
                for (int side = 0; side < 2; side++)
                {
                    wire.Clear();
                    (side == 0 ? a : b).CollectDue(now, wire);
                    for (int i = 0; i < wire.Count; i++) Launch(air, r, now, wire[i], side == 0, false);
                }
                for (int i = air.Count - 1; i >= 0; i--)
                {
                    Flying f = air[i];
                    if (f.Due > now) continue;
                    air.RemoveAt(i);
                    ControlChannel target = f.ToB ? b : a;
                    if (f.IsAck) target.OnAck(f.Data);
                    else
                    {
                        byte[] ack = target.OnControl(f.Data, f.ToB ? gotB : gotA);
                        if (ack != null) Launch(air, r, now, ack, !f.ToB, true);
                    }
                }
                if (nextA >= 300 && nextB >= 200 && !a.HasWork && !b.HasWork && air.Count == 0) break;
            }
            Check.Equal(300, sentA.Count, "all of A's messages were accepted for sending");
            Check.Equal(sentA.Count, gotB.Count, "B got every message once");
            Check.Equal(sentB.Count, gotA.Count, "A got every message once");
            for (int i = 0; i < sentA.Count; i++) Check.True(sentA[i] == gotB[i], "A->B message " + i + " intact and in order");
            for (int i = 0; i < sentB.Count; i++) Check.True(sentB[i] == gotA[i], "B->A message " + i + " intact and in order");
            Check.True(a.Retransmits > 100, "loss really caused retransmits (" + a.Retransmits + ")");
            Check.Equal(0L, a.BrokenMessages + b.BrokenMessages, "no broken messages");
        }

        private static void Launch(List<Flying> air, Random r, long now, byte[] data, bool toB, bool isAck)
        {
            if (r.Next(100) < 30) return;
            int copies = r.Next(100) < 5 ? 2 : 1;
            for (int i = 0; i < copies; i++)
            {
                Flying f = new Flying();
                f.Due = now + 5 + r.Next(116);
                f.Data = data;
                f.ToB = toB;
                f.IsAck = isAck;
                air.Add(f);
            }
        }

        private static byte[] Unit(uint number, byte flags, string text)
        {
            byte[] t = Encoding.UTF8.GetBytes(text);
            byte[] u = new byte[5 + t.Length];
            Bytes.WriteU32(u, 0, number);
            u[4] = flags;
            Buffer.BlockCopy(t, 0, u, 5, t.Length);
            return u;
        }

        private static void ControlBroken()
        {
            ControlChannel b = new ControlChannel();
            List<string> got = new List<string>();
            Check.IsNull(b.OnControl(null, got), "null");
            Check.IsNull(b.OnControl(new byte[5], got), "no fragment bytes");
            Check.IsNull(b.OnControl(Unit(0, 3, "x"), got), "unit 0 does not exist");
            Check.IsNull(b.OnControl(Unit(1, 0x80, "x"), got), "unknown flag bits");
            Check.IsNull(b.OnControl(new byte[5 + Proto.ControlFragmentBytes + 1], got), "fragment too long");
            // continuation with nothing to continue
            Check.NotNull(b.OnControl(Unit(1, 0, "orphan"), got), "acked all the same");
            Check.NotNull(b.OnControl(Unit(2, Wire.ControlLast, "orphan end"), got), "acked");
            Check.Equal(0, got.Count, "orphans are not delivered");
            // FIRST, then another FIRST: the unfinished one is thrown away
            b.OnControl(Unit(3, Wire.ControlFirst, "{\"a\":"), got);
            b.OnControl(Unit(4, Wire.ControlFirst, "{\"b\":"), got);
            b.OnControl(Unit(5, Wire.ControlLast, "2}"), got);
            Check.Equal(1, got.Count, "the second message survives");
            Check.Equal("{\"b\":2}", got[0], "content");
            Check.Equal(1L, b.BrokenMessages, "one broken message counted");
            // a message that grows beyond 16384 bytes
            string chunk = new string('z', Proto.ControlFragmentBytes);
            uint n = 6;
            b.OnControl(Unit(n++, Wire.ControlFirst, chunk), got);
            for (int i = 0; i < 20; i++) b.OnControl(Unit(n++, 0, chunk), got);
            b.OnControl(Unit(n++, Wire.ControlLast, "end"), got);
            Check.Equal(1, got.Count, "the oversized message is not delivered");
            Check.Equal(2L, b.BrokenMessages, "counted");
            // and the channel still works afterwards
            b.OnControl(Unit(n++, 3, "{\"ok\":true}"), got);
            Check.Equal(2, got.Count, "next whole message is delivered");
            Check.Equal("{\"ok\":true}", got[1], "content");
            // repeats are acknowledged and not delivered twice
            byte[] ack = b.OnControl(Unit(n - 1, 3, "{\"ok\":true}"), got);
            Check.Equal(n - 1, Bytes.ReadU32(ack, 0), "cumulative unchanged on a repeat");
            Check.Equal(2, got.Count, "no double delivery");
        }

        // ------------------------------------------------------------------ in-memory network

        private static string RunTrace(int seed)
        {
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, seed);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 10;
            imp.JitterMs = 20;
            imp.LossPercent = 20;
            imp.DuplicatePercent = 10;
            imp.ReorderPercent = 10;
            net.SetDefault(imp);
            ITransport a = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 100));
            ITransport b = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("10.0.0.2"), 100));
            StringBuilder trace = new StringBuilder();
            b.Received += delegate(byte[] d, IPEndPoint from) { trace.Append(clock.NowMs).Append(':').Append(d[0]).Append(' '); };
            a.Start();
            b.Start();
            for (int i = 0; i < 400; i++)
            {
                clock.Advance(1);
                if (i < 200) a.Send(new byte[] { (byte)i }, 0, 1, b.LocalEndPoint);
                net.Tick();
            }
            trace.Append("| ").Append(net.DeliveredCount).Append(' ').Append(net.LostCount);
            return trace.ToString();
        }

        private static void NetworkDeterministic()
        {
            string one = RunTrace(7);
            string two = RunTrace(7);
            string other = RunTrace(8);
            Check.True(one == two, "same seed, same run");
            Check.True(one != other, "another seed, another run");
        }

        private static void NetworkImpairments()
        {
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, 1);
            IPAddress ia = IPAddress.Parse("10.0.0.1");
            IPAddress ib = IPAddress.Parse("10.0.0.2");
            IPAddress ic = IPAddress.Parse("10.0.0.3");
            ITransport a = net.CreateEndpoint(new IPEndPoint(ia, 5));
            ITransport b = net.CreateEndpoint(new IPEndPoint(ib, 5));
            ITransport c = net.CreateEndpoint(new IPEndPoint(ic, 5));
            Check.Throws<InvalidOperationException>(delegate { net.CreateEndpoint(new IPEndPoint(ia, 5)); }, "taken address");
            List<long> arrivals = new List<long>();
            List<int> order = new List<int>();
            IPEndPoint lastFrom = null;
            b.Received += delegate(byte[] d, IPEndPoint from) { arrivals.Add(clock.NowMs); order.Add(d[0] | (d[1] << 8)); lastFrom = from; };
            int atC = 0;
            c.Received += delegate(byte[] d, IPEndPoint from) { atC++; };
            a.Start();
            b.Start();

            // perfect wire: arrives at the next tick, bytes copied
            byte[] msg = { 1, 0 };
            a.Send(msg, 0, 2, b.LocalEndPoint);
            msg[0] = 99;
            Check.Equal(1, net.PendingCount, "queued until Tick");
            Check.Equal(0, arrivals.Count, "nothing is delivered outside Tick");
            net.Tick();
            Check.Equal(1, order.Count, "delivered in Tick");
            Check.Equal(1, order[0], "the network copied the bytes when they were sent");
            Check.True(lastFrom.Equals(a.LocalEndPoint), "source endpoint");

            // not started: nobody listening
            a.Send(msg, 0, 2, c.LocalEndPoint);
            net.Tick();
            Check.Equal(0, atC, "an endpoint receives nothing before Start()");
            c.Start();

            // delay + jitter bounds, one direction only
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 30;
            imp.JitterMs = 10;
            net.SetLink(ia, ib, imp);
            arrivals.Clear();
            order.Clear();
            long start = clock.NowMs;
            for (int i = 0; i < 500; i++) a.Send(new byte[] { (byte)i, (byte)(i >> 8) }, 0, 2, b.LocalEndPoint);
            long minDelay = long.MaxValue, maxDelay = 0;
            for (int i = 0; i < 60; i++) { clock.Advance(1); net.Tick(); }
            Check.Equal(500, arrivals.Count, "all arrive");
            for (int i = 0; i < arrivals.Count; i++)
            {
                long d = arrivals[i] - start;
                if (d < minDelay) minDelay = d;
                if (d > maxDelay) maxDelay = d;
            }
            Check.Equal(30L, minDelay, "smallest delay = DelayMs");
            Check.Equal(40L, maxDelay, "largest delay = DelayMs + JitterMs");
            b.Send(msg, 0, 2, a.LocalEndPoint);
            int atA = 0;
            a.Received += delegate(byte[] d, IPEndPoint from) { atA++; };
            net.Tick();
            Check.Equal(1, atA, "the other direction is still a perfect wire");

            // loss
            imp = new LinkImpairment();
            imp.LossPercent = 30;
            net.SetLink(ia, ib, imp);
            arrivals.Clear();
            long lostBefore = net.LostCount;
            for (int i = 0; i < 5000; i++) a.Send(msg, 0, 2, b.LocalEndPoint);
            net.Tick();
            Check.True(arrivals.Count > 3300 && arrivals.Count < 3700, "about 70 % arrive at 30 % loss, got " + arrivals.Count);
            Check.Equal(5000L - arrivals.Count, net.LostCount - lostBefore, "every missing one is counted as lost");

            // duplication
            imp = new LinkImpairment();
            imp.DuplicatePercent = 50;
            net.SetLink(ia, ib, imp);
            arrivals.Clear();
            for (int i = 0; i < 2000; i++) a.Send(msg, 0, 2, b.LocalEndPoint);
            net.Tick();
            Check.True(arrivals.Count > 2800 && arrivals.Count < 3200, "about half arrive twice, got " + arrivals.Count);

            // reordering
            imp = new LinkImpairment();
            imp.DelayMs = 5;
            imp.ReorderPercent = 20;
            net.SetLink(ia, ib, imp);
            arrivals.Clear();
            order.Clear();
            for (int i = 0; i < 300; i++)
            {
                a.Send(new byte[] { (byte)i, (byte)(i >> 8) }, 0, 2, b.LocalEndPoint);
                clock.Advance(1);
                net.Tick();
            }
            for (int i = 0; i < 30; i++) { clock.Advance(1); net.Tick(); }
            Check.Equal(300, order.Count, "reordering loses nothing");
            int outOfOrder = 0;
            for (int i = 1; i < order.Count; i++) if (order[i] < order[i - 1]) outOfOrder++;
            Check.True(outOfOrder > 20, "some arrive out of order (" + outOfOrder + ")");

            // blocked pair, both directions, then unblocked
            net.SetLink(ia, ib, null);
            net.SetBlocked(ia, ib, true);
            arrivals.Clear();
            atA = 0;
            a.Send(msg, 0, 2, b.LocalEndPoint);
            b.Send(msg, 0, 2, a.LocalEndPoint);
            a.Send(msg, 0, 2, c.LocalEndPoint);
            net.Tick();
            Check.Equal(0, arrivals.Count + atA, "nothing between a blocked pair");
            Check.Equal(1, atC, "other pairs are not affected");
            net.SetBlocked(ib, ia, false);
            a.Send(msg, 0, 2, b.LocalEndPoint);
            net.Tick();
            Check.Equal(1, arrivals.Count, "unblocked");

            // a closed endpoint frees its address and receives nothing
            c.Dispose();
            a.Send(msg, 0, 2, c.LocalEndPoint);
            net.Tick();
            Check.Equal(1, atC, "closed endpoint");
            net.CreateEndpoint(new IPEndPoint(ic, 5)).Dispose();

            Check.Equal(net.SentCount + net.DuplicatedCount, net.DeliveredCount + net.LostCount + net.PendingCount,
                "every datagram is delivered, lost or pending");
        }

        private static void NetworkBroadcast()
        {
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, 1);
            int[] got = new int[4];
            string[] addresses = { "192.168.1.10", "192.168.1.11", "192.168.2.10", "192.168.1.12" };
            int[] ports = { 47820, 47820, 47820, 47821 };
            ITransport[] t = new ITransport[4];
            for (int i = 0; i < 4; i++)
            {
                int index = i;
                t[i] = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse(addresses[i]), ports[i]));
                t[i].Received += delegate(byte[] d, IPEndPoint from) { got[index]++; };
                t[i].Start();
            }
            byte[] msg = { 1 };
            t[0].Send(msg, 0, 1, new IPEndPoint(IPAddress.Parse("192.168.1.255"), 47820));
            net.Tick();
            Check.Equal(1, got[0], "the sender hears its own broadcast, as on a real network");
            Check.Equal(1, got[1], "same subnet, same port");
            Check.Equal(0, got[2], "another subnet");
            Check.Equal(0, got[3], "another port");
            t[0].Send(msg, 0, 1, new IPEndPoint(IPAddress.Broadcast, 47821));
            net.Tick();
            Check.Equal(1, got[3], "255.255.255.255 reaches the sender's own subnet");
            Check.Equal(0, got[2], "and not another subnet");
        }

        // ------------------------------------------------------------------ STUN

        private static void StunParser()
        {
            // RFC 5769 section 2.2, sample IPv4 response: mapped address 192.0.2.1 port 32853.
            byte[] sample = Bytes.FromHex(
                "0101003c" + "2112a442" + "b7e7a701bc34d686fa87dfae"
                + "8022000b" + "7465737420766563746f7220"          // SOFTWARE "test vector" + padding
                + "00200008" + "0001a147" + "e112a643"            // XOR-MAPPED-ADDRESS
                + "00080014" + "2b91f599fd9e90c38c7489f92af9ba53f06be7d7"   // MESSAGE-INTEGRITY
                + "80280004" + "c07d4c96");                       // FINGERPRINT
            int type;
            byte[] id;
            IPEndPoint mapped;
            Check.True(StunMessage.LooksLikeStun(sample), "looks like STUN");
            Check.True(StunMessage.TryParse(sample, out type, out id, out mapped), "parses");
            Check.Equal(StunMessage.TypeBindingSuccess, type, "type");
            Check.Equal("b7e7a701bc34d686fa87dfae", Bytes.ToHex(id), "transaction id");
            Check.NotNull(mapped, "has an address");
            Check.Equal("192.0.2.1", mapped.Address.ToString(), "address un-xored");
            Check.Equal(32853, mapped.Port, "port un-xored");

            // MAPPED-ADDRESS only (an old server)
            byte[] old = Bytes.FromHex("0101000c" + "2112a442" + "000102030405060708090a0b" + "00010008" + "0001" + "1f90" + "c6336407");
            Check.True(StunMessage.TryParse(old, out type, out id, out mapped), "old style parses");
            Check.Equal("198.51.100.7", mapped.Address.ToString(), "plain address");
            Check.Equal(8080, mapped.Port, "plain port");

            // both: the xor one wins
            byte[] both = Bytes.FromHex("01010018" + "2112a442" + "000102030405060708090a0b"
                + "00010008" + "0001" + "1f90" + "0a000001"
                + "00200008" + "0001" + "a147" + "e112a643");
            Check.True(StunMessage.TryParse(both, out type, out id, out mapped), "both attributes");
            Check.Equal("192.0.2.1", mapped.Address.ToString(), "XOR-MAPPED-ADDRESS is preferred");

            // IPv6 answer: well-formed, but no IPv4 address for us
            byte[] v6 = Bytes.FromHex("01010018" + "2112a442" + "000102030405060708090a0b"
                + "00200014" + "0002" + "a147" + "00000000000000000000000000000001");
            Check.True(StunMessage.TryParse(v6, out type, out id, out mapped), "IPv6 parses");
            Check.IsNull(mapped, "no IPv4 address in it");

            // error response
            byte[] error = Bytes.FromHex("01110000" + "2112a442" + "000102030405060708090a0b");
            Check.True(StunMessage.TryParse(error, out type, out id, out mapped), "error parses");
            Check.Equal(StunMessage.TypeBindingError, type, "error type");
            Check.IsNull(mapped, "no address");

            // broken ones
            Check.False(StunMessage.TryParse(Bytes.Slice(sample, 0, 19), out type, out id, out mapped), "shorter than a header");
            Check.False(StunMessage.TryParse(Bytes.Slice(sample, 0, 40), out type, out id, out mapped), "length field points past the end");
            byte[] badCookie = (byte[])sample.Clone();
            badCookie[5] ^= 1;
            Check.False(StunMessage.TryParse(badCookie, out type, out id, out mapped), "wrong magic cookie");
            byte[] oddLength = (byte[])old.Clone();
            oddLength[3] = 0x0b;
            Check.False(StunMessage.TryParse(oddLength, out type, out id, out mapped), "length not a multiple of 4");
            byte[] attrOverrun = (byte[])old.Clone();
            attrOverrun[23] = 0x40;
            Check.False(StunMessage.TryParse(attrOverrun, out type, out id, out mapped), "attribute longer than the message");
            byte[] shortAttr = Bytes.FromHex("01010008" + "2112a442" + "000102030405060708090a0b" + "00200004" + "0001a147");
            Check.True(StunMessage.TryParse(shortAttr, out type, out id, out mapped), "attribute too short for an address still parses");
            Check.IsNull(mapped, "but gives no address");
            Check.False(StunMessage.LooksLikeStun(null), "null");
            Check.False(StunMessage.LooksLikeStun(new byte[0]), "empty");

            // request
            byte[] request = StunMessage.BuildBindingRequest(Bytes.FromHex("0102030405060708090a0b0c"));
            Check.Equal("000100002112a4420102030405060708090a0b0c", Bytes.ToHex(request), "Binding Request bytes");
            // round trip of our own builder
            byte[] made = StunMessage.BuildBindingSuccess(id, new IPEndPoint(IPAddress.Parse("203.0.113.77"), 47820), true);
            Check.True(StunMessage.TryParse(made, out type, out id, out mapped), "own response parses");
            Check.Equal("203.0.113.77:47820", mapped.ToString(), "own response round trip");
        }

        private static void StunClientWorks()
        {
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, 3);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 20;
            net.SetDefault(imp);
            FakeStunServer s1 = new FakeStunServer(net, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 19302), true);
            FakeStunServer s2 = new FakeStunServer(net, new IPEndPoint(IPAddress.Parse("198.51.100.2"), 3478), false);
            ITransport me = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 47820));
            StunClient client = new StunClient(clock);
            int notStun = 0;
            me.Received += delegate(byte[] d, IPEndPoint from) { if (!client.HandleDatagram(d, from)) notStun++; };
            me.Start();
            Check.Equal(StunState.Idle, client.Result.State, "idle before Begin");
            client.Begin(me, new IPEndPoint[] { s1.EndPoint, s2.EndPoint });
            Check.Equal(StunState.Running, client.Result.State, "running");
            long start = clock.NowMs;
            while (client.Result.State != StunState.Done && clock.NowMs - start < 5000)
            {
                clock.Advance(1);
                net.Tick();
                client.Tick();
            }
            StunResult r = client.Result;
            Check.Equal(StunState.Done, r.State, "done");
            Check.True(clock.NowMs - start <= 45, "done as soon as both answered (" + (clock.NowMs - start) + " ms)");
            Check.Equal(2, r.Answers, "two answers");
            Check.Equal("203.0.113.9:47820", r.Mapped[0].ToString(), "server 1 saw us (XOR-MAPPED-ADDRESS)");
            Check.Equal("203.0.113.9:47820", r.Mapped[1].ToString(), "server 2 saw us (MAPPED-ADDRESS)");
            Check.Equal(1, s1.Requests, "one request was enough");
            Check.Equal(0, notStun, "everything received was STUN");
            Check.False(client.HandleDatagram(new byte[] { 0xDD, 1, 2, 3 }, s1.EndPoint), "an overlay datagram is not consumed");
            // a late or forged answer with an unknown transaction id changes nothing
            byte[] forged = StunMessage.BuildBindingSuccess(new byte[12], new IPEndPoint(IPAddress.Parse("1.2.3.4"), 5), true);
            Check.True(client.HandleDatagram(forged, s1.EndPoint), "STUN-shaped: consumed");
            Check.Equal("203.0.113.9:47820", client.Result.Mapped[0].ToString(), "result unchanged");
        }

        private static void StunClientTimeout()
        {
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, 3);
            FakeStunServer s1 = new FakeStunServer(net, new IPEndPoint(IPAddress.Parse("198.51.100.1"), 19302), true);
            FakeStunServer s2 = new FakeStunServer(net, new IPEndPoint(IPAddress.Parse("198.51.100.2"), 3478), true);
            s2.Silent = true;
            ITransport me = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 47820));
            StunClient client = new StunClient(clock);
            me.Received += delegate(byte[] d, IPEndPoint from) { client.HandleDatagram(d, from); };
            me.Start();
            client.Begin(me, new IPEndPoint[] { s1.EndPoint, s2.EndPoint });
            long start = clock.NowMs;
            while (client.Result.State != StunState.Done && clock.NowMs - start < 5000)
            {
                clock.Advance(1);
                net.Tick();
                client.Tick();
            }
            Check.Equal((long)Proto.StunTimeoutMs, clock.NowMs - start, "gives up after 2 s");
            StunResult r = client.Result;
            Check.Equal(1, r.Answers, "one answer");
            Check.NotNull(r.Mapped[0], "server 1 answered");
            Check.IsNull(r.Mapped[1], "server 2 did not");
            Check.Equal(4, s2.Requests, "the silent server was asked at 0, 500, 1000 and 1500 ms");
            Check.Equal(1, s1.Requests, "the server that answered was asked once");
            // no servers at all: done at once
            StunClient none = new StunClient(clock);
            none.Begin(me, new IPEndPoint[0]);
            Check.Equal(StunState.Done, none.Result.State, "no servers = done");
            Check.Equal(0, none.Result.Answers, "no answers");
        }

        // ------------------------------------------------------------------ connection advice

        private static StunResult Stun(params string[] mapped)
        {
            StunResult r = new StunResult();
            r.State = StunState.Done;
            r.Mapped = new IPEndPoint[mapped.Length];
            for (int i = 0; i < mapped.Length; i++)
            {
                if (mapped[i] == null) continue;
                r.Mapped[i] = EndPointText.FromWire(mapped[i]);
                r.Answers++;
            }
            return r;
        }

        private static PortMapResult Map(bool ok, string outside)
        {
            PortMapResult m = new PortMapResult();
            m.Mapped = ok;
            m.ExternalPort = ok ? 47820 : 0;
            m.ExternalAddress = outside == null ? null : IPAddress.Parse(outside);
            if (!ok) m.Problem = "The router does not offer automatic port opening (UPnP is off or missing).";
            return m;
        }

        private static void NoAddresses(ConnectionReport r, string what)
        {
            string all = r.Headline + " " + string.Join(" ", r.Details);
            for (int i = 0; i + 3 < all.Length; i++)
            {
                // a dotted quad would need digit '.' digit
                if (all[i] == '.' && i > 0 && char.IsDigit(all[i - 1]) && char.IsDigit(all[i + 1]))
                {
                    Check.Fail(what + ": the text seems to contain an address: " + all);
                }
            }
            Check.True(r.Details.Length >= 2, what + ": has details");
        }

        private static void AdviceTable()
        {
            IPAddress[] home = { IPAddress.Parse("192.168.1.20") };
            ConnectionReport r;

            r = ConnectionAdvice.Build(Stun("203.0.113.5:47820", "203.0.113.5:47820"), Map(false, null), new IPAddress[] { IPAddress.Parse("203.0.113.5") }, 47820);
            Check.Equal(NatKind.Open, r.Nat, "public address on this PC");
            Check.Equal(HostAbility.Yes, r.CanHost, "open: yes");
            Check.Equal(ConnectionAdvice.HeadlineYes, r.Headline, "open headline");
            Check.Equal("203.0.113.5:47820", r.PublicEndPoint.ToString(), "open endpoint");
            NoAddresses(r, "open");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:61000", "203.0.113.5:61000"), Map(true, "203.0.113.5"), home, 47820);
            Check.Equal(NatKind.Easy, r.Nat, "mapped: nat as measured");
            Check.Equal(HostAbility.Yes, r.CanHost, "mapped: yes");
            Check.True(r.UpnpMapped, "mapped flag");
            Check.Equal("203.0.113.5:47820", r.PublicEndPoint.ToString(), "mapped: STUN address with the mapped port");
            Check.Equal("192.168.1.20:47820", r.LanEndPoints[0].ToString(), "home endpoint for the invite");
            Check.Equal(47820, r.LocalPort, "local port");
            NoAddresses(r, "mapped");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:1111", "203.0.113.5:2222"), Map(true, "203.0.113.5"), home, 47820);
            Check.Equal(NatKind.Difficult, r.Nat, "mapped on a difficult router: still measured as difficult");
            Check.Equal(HostAbility.Yes, r.CanHost, "but the mapping makes hosting possible");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:47820", "203.0.113.5:47820"), Map(false, null), home, 47820);
            Check.Equal(NatKind.Easy, r.Nat, "same endpoint twice");
            Check.Equal(HostAbility.Unlikely, r.CanHost, "easy, but the port was not opened: nothing is promised");
            Check.Equal(ConnectionAdvice.HeadlineClosed, r.Headline, "closed headline");
            Check.False(r.UpnpMapped, "not mapped");
            Check.Equal("203.0.113.5:47820", r.PublicEndPoint.ToString(), "easy endpoint");
            NoAddresses(r, "easy");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:47821", "203.0.113.5:47821"), Map(false, null), home, 47821);
            Check.Equal("Your router did not open the port. Forward UDP port 47821 to this PC, or let a friend host.", r.Headline, "47820 was taken on this PC: the port that is really used");
            Check.True(string.Join(" ", r.Details).IndexOf("47820", StringComparison.Ordinal) < 0, "in the details too");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:50001", "203.0.113.5:50002"), Map(false, null), home, 47820);
            Check.Equal(NatKind.Difficult, r.Nat, "different ports");
            Check.Equal(HostAbility.Unlikely, r.CanHost, "difficult: unlikely");
            Check.Equal(ConnectionAdvice.HeadlineUnlikely, r.Headline, "unlikely headline");
            Check.Equal("203.0.113.5:47820", r.PublicEndPoint.ToString(), "difficult: friends need the forwarded port, not one that belongs to a test server");
            NoAddresses(r, "difficult");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:50001", "203.0.113.5:50001"), Map(false, "100.72.1.9"), home, 47820);
            Check.Equal(NatKind.Easy, r.Nat, "carrier NAT: nat as measured");
            Check.Equal(HostAbility.HomeNetworkOnly, r.CanHost, "router's outside address is carrier-grade: home network only");
            Check.Equal(ConnectionAdvice.HeadlineHomeOnly, r.Headline, "home-only headline");
            Check.IsNull(r.PublicEndPoint, "no public endpoint to hand out");
            NoAddresses(r, "carrier nat (router)");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:50001", "203.0.113.5:50001"), Map(false, null), new IPAddress[] { IPAddress.Parse("100.100.3.4") }, 47820);
            Check.Equal(HostAbility.HomeNetworkOnly, r.CanHost, "this PC's own address is carrier-grade: home network only");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:50001", "203.0.113.5:50001"), Map(true, "100.72.1.9"), home, 47820);
            Check.Equal(HostAbility.HomeNetworkOnly, r.CanHost, "a mapping on a router that is itself behind carrier NAT does not help");
            Check.False(r.UpnpMapped, "not reported as a working mapping");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:50001", "203.0.113.5:50001"), Map(true, "192.168.0.2"), home, 47820);
            Check.Equal(HostAbility.Unlikely, r.CanHost, "a mapping on the inner one of two routers does not count");
            Check.Equal(ConnectionAdvice.HeadlineUnlikely, r.Headline, "double router: difficult (this router did open the port)");
            Check.Contains(string.Join(" ", r.Details), "the other router", "double router: the other one needs the rule");
            Check.False(r.UpnpMapped, "double router: not a working mapping");
            NoAddresses(r, "double router");

            r = ConnectionAdvice.Build(Stun(null, null), Map(false, null), home, 47820);
            Check.Equal(NatKind.NoAnswer, r.Nat, "nobody answered");
            Check.Equal(HostAbility.HomeNetworkOnly, r.CanHost, "no answer: home network only");
            Check.IsNull(r.PublicEndPoint, "no endpoint");
            NoAddresses(r, "no answer");

            r = ConnectionAdvice.Build(Stun(), null, home, 47820);
            Check.Equal(NatKind.NoAnswer, r.Nat, "no servers could be looked up");
            Check.Equal(HostAbility.HomeNetworkOnly, r.CanHost, "still home network only");

            r = ConnectionAdvice.Build(Stun(null, null), Map(true, "203.0.113.5"), home, 47820);
            Check.Equal(HostAbility.Yes, r.CanHost, "mapping made and the router told us its address: yes even without STUN");
            Check.Equal("203.0.113.5:47820", r.PublicEndPoint.ToString(), "router's address with the mapped port");

            r = ConnectionAdvice.Build(Stun(null, null), Map(true, null), home, 47820);
            Check.Equal(HostAbility.HomeNetworkOnly, r.CanHost, "the port is open, but nobody knows the address: no friend outside can be told where to go");
            Check.Equal(ConnectionAdvice.HeadlineHomeOnly, r.Headline, "and the headline says so");
            Check.IsNull(r.PublicEndPoint, "no endpoint");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:47820", null), Map(false, null), home, 47820);
            Check.Equal(NatKind.Unknown, r.Nat, "one answer cannot classify the router");
            Check.Equal(HostAbility.Unlikely, r.CanHost, "one answer, port not opened: nothing is promised");
            Check.Equal(ConnectionAdvice.HeadlineClosed, r.Headline, "closed headline");

            r = ConnectionAdvice.Build(Stun("203.0.113.5:50001", "203.0.113.5:50001"), Map(false, null), home, 47820);
            bool saysInvite = false;
            for (int i = 0; i < r.Details.Length; i++) if (r.Details[i].IndexOf("Copy invite", StringComparison.Ordinal) >= 0) saysInvite = true;
            Check.True(saysInvite, "a port outside 47820-47835 is explained (no room code, use the invite)");
            Check.Equal(4, r.Details.Length, "the longest list: the window shows no more than four lines");
        }

        // ------------------------------------------------------------------ fake router

        private static void FakeNatKinds()
        {
            FakeClock clock = new FakeClock();
            ImpairedNetwork net = new ImpairedNetwork(clock, 5);
            IPAddress pub = IPAddress.Parse("203.0.113.1");
            ITransport server1 = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("198.51.100.1"), 3478));
            ITransport server2 = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("198.51.100.2"), 3478));
            List<IPEndPoint> seen1 = new List<IPEndPoint>();
            List<IPEndPoint> seen2 = new List<IPEndPoint>();
            server1.Received += delegate(byte[] d, IPEndPoint from) { seen1.Add(from); };
            server2.Received += delegate(byte[] d, IPEndPoint from) { seen2.Add(from); };
            server1.Start();
            server2.Start();
            byte[] msg = { 7 };

            // port-restricted cone: one outside port, port number kept, only contacted endpoints may answer
            FakeNatRouter cone = new FakeNatRouter(net, pub, FakeNatKind.PortRestricted, false);
            ITransport pc = cone.CreateClient(new IPEndPoint(IPAddress.Parse("192.168.1.10"), 47820));
            int got = 0;
            IPEndPoint gotFrom = null;
            pc.Received += delegate(byte[] d, IPEndPoint from) { got++; gotFrom = from; };
            pc.Start();
            pc.Send(msg, 0, 1, server1.LocalEndPoint);
            pc.Send(msg, 0, 1, server2.LocalEndPoint);
            net.Tick();
            Check.Equal("203.0.113.1:47820", seen1[0].ToString(), "the router keeps the port number and shows its own address");
            Check.True(seen1[0].Equals(seen2[0]), "cone: both servers see the same endpoint");
            server1.Send(msg, 0, 1, seen1[0]);
            net.Tick();
            Check.Equal(1, got, "an endpoint that was contacted may answer");
            Check.True(gotFrom.Equals(server1.LocalEndPoint), "the PC sees the real source");
            ITransport stranger = net.CreateEndpoint(new IPEndPoint(IPAddress.Parse("198.51.100.77"), 9));
            stranger.Start();
            stranger.Send(msg, 0, 1, seen1[0]);
            net.Tick();
            Check.Equal(1, got, "port-restricted: a stranger is filtered");

            // symmetric: a new port per destination
            FakeNatRouter sym = new FakeNatRouter(net, IPAddress.Parse("203.0.113.2"), FakeNatKind.Symmetric, false);
            ITransport pc2 = sym.CreateClient(new IPEndPoint(IPAddress.Parse("192.168.2.10"), 47820));
            int got2 = 0;
            pc2.Received += delegate(byte[] d, IPEndPoint from) { got2++; };
            pc2.Start();
            seen1.Clear();
            seen2.Clear();
            pc2.Send(msg, 0, 1, server1.LocalEndPoint);
            pc2.Send(msg, 0, 1, server2.LocalEndPoint);
            net.Tick();
            Check.True(seen1[0].Address.Equals(seen2[0].Address), "symmetric: same address");
            Check.True(seen1[0].Port != seen2[0].Port, "symmetric: a different port for each destination");
            server2.Send(msg, 0, 1, seen1[0]);
            net.Tick();
            Check.Equal(0, got2, "symmetric: only the destination of that mapping may answer");
            server1.Send(msg, 0, 1, seen1[0]);
            net.Tick();
            Check.Equal(1, got2, "the right server gets through");

            // same home network: direct, by private address
            ITransport pcB = cone.CreateClient(new IPEndPoint(IPAddress.Parse("192.168.1.11"), 47820));
            int gotB = 0;
            IPEndPoint fromB = null;
            pcB.Received += delegate(byte[] d, IPEndPoint from) { gotB++; fromB = from; };
            pcB.Start();
            pc.Send(msg, 0, 1, pcB.LocalEndPoint);
            net.Tick();
            Check.Equal(1, gotB, "two PCs behind one router reach each other directly");
            Check.Equal("192.168.1.10:47820", fromB.ToString(), "with the private address as source");
            // somebody else's private address is unreachable
            pc.Send(msg, 0, 1, pc2.LocalEndPoint);
            net.Tick();
            Check.Equal(1, got2, "another home's private address cannot be reached");
            // no hairpin: the router's own outside address does not loop back
            pcB.Send(msg, 0, 1, server1.LocalEndPoint);
            net.Tick();
            int before = got;
            pcB.Send(msg, 0, 1, new IPEndPoint(pub, 47820));
            net.Tick();
            Check.Equal(before, got, "this router does not hairpin");

            // a forwarded port lets strangers in
            FakeNatRouter fwd = new FakeNatRouter(net, IPAddress.Parse("203.0.113.3"), FakeNatKind.PortRestricted, false);
            ITransport hostPc = fwd.CreateClient(new IPEndPoint(IPAddress.Parse("192.168.3.10"), 47820));
            int gotHost = 0;
            hostPc.Received += delegate(byte[] d, IPEndPoint from) { gotHost++; };
            hostPc.Start();
            fwd.Forward(47820, hostPc);
            stranger.Send(msg, 0, 1, new IPEndPoint(IPAddress.Parse("203.0.113.3"), 47820));
            net.Tick();
            Check.Equal(1, gotHost, "forwarded port: anyone can reach the PC");
        }
    }
}
