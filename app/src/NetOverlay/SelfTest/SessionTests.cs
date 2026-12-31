using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>Joining, the live session, replay and tamper, rejoin, control channel over the real overlay, frames, silence, home-network search.</summary>
    internal static class SessionTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("join_and_basic_session", JoinBasic);
            t.Add("join_refusals_and_limits", JoinRefusals);
            t.Add("join_hello_repeats_absorbed_under_loss", HelloRepeats);
            t.Add("join_never_confirmed_is_forgotten", JoinNeverConfirmed);
            t.Add("join_no_answer_and_cancel", JoinNoAnswer);
            t.Add("session_replay_and_tamper_rejected", ReplayAndTamper);
            t.Add("session_rejoin_with_new_epoch", RejoinNewEpoch);
            t.Add("control_over_30_percent_loss_and_reordering", ControlLossy);
            t.Add("control_gives_up_after_10_s", ControlGiveUp);
            t.Add("frame_path_rules", FrameRules);
            t.Add("peer_silence_and_bye", SilenceAndBye);
            t.Add("ping_rtt_jitter_loss_stats", LinkNumbers);
            t.Add("lan_room_search", LanSearch);
            t.Add("connection_test_with_fakes", ConnectionTestFakes);
            t.Add("connection_test_real_stun_code_behind_fake_routers", ConnectionTestThroughNat);
            t.Add("logs_never_contain_addresses", LogsClean);
        }

        private static IPEndPoint Ep(string text)
        {
            return EndPointText.FromWire(text);
        }

        // ------------------------------------------------------------------ join

        private static void JoinBasic()
        {
            Sim sim = new Sim(1);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 15;
            sim.Net.SetDefault(imp);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode guest = sim.AddNode("ben", "198.51.100.2");
            Check.Equal(47820, host.Overlay.LocalEndPoint.Port, "default port");
            Check.Equal(-1, host.Overlay.MySlot, "no slot before a room");
            MiniRoom room = new MiniRoom(sim, host);
            Check.Equal(0, host.Overlay.MySlot, "the host is slot 0");

            long t0 = sim.Clock.NowMs;
            int slot = room.Join(guest);
            Check.Equal(1, slot, "first guest gets slot 1");
            Check.Equal(30L, sim.Clock.NowMs - t0, "joined after one round trip");
            JoinResult jr = guest.LastJoin;
            Check.Equal(2, jr.Epoch, "guest epoch from the host");
            Check.Equal(1, jr.HostEpoch, "host epoch");
            Check.Contains(jr.JoinedJson, "\"host_name\":\"host\"", "joined JSON arrives");
            Check.Equal(1, guest.Overlay.MySlot, "MySlot is set when JoinCompleted fires");
            Check.Equal(LinkPath.Direct, guest.PathTo(0), "host is a verified peer at once (public address = direct)");
            Check.True(guest.Overlay.GetLinkStats(0).Verified, "verified");
            Check.Equal(1, room.HellosSeen, "one HelloReceived");
            Check.Equal("198.51.100.2:47820", host.Overlay.GetObservedEndPoint(1).ToString(), "host observed the guest's endpoint");

            sim.Run(200);
            Check.Equal(LinkPath.Direct, host.PathTo(1), "host side verified by the guest's first datagram");
            Check.Equal(30, guest.Overlay.GetLinkStats(0).RttMs, "round trip measured (2 x 15 ms)");
            Check.Equal(30, host.Overlay.GetLinkStats(1).RttMs, "host measures it too");
            Check.Contains(string.Join(",", guest.Paths.ToArray()), "0:direct", "PathChanged raised on the guest");
            Check.Contains(string.Join(",", host.Paths.ToArray()), "1:direct", "PathChanged raised on the host");

            // control both ways, in order
            Check.True(host.Overlay.SendControl(1, "{\"t\":\"room\",\"rev\":1}"), "host -> guest");
            Check.True(host.Overlay.SendControl(1, "{\"t\":\"room\",\"rev\":2}"), "host -> guest again");
            Check.True(guest.Overlay.SendControl(0, "{\"t\":\"stats\"}"), "guest -> host");
            Check.False(guest.Overlay.SendControl(3, "{}"), "no such peer");
            Check.False(guest.Overlay.SendControl(1, "{}"), "not to myself");
            Check.False(host.Overlay.SendControl(1, new string('x', Proto.ControlMaxMessageBytes + 1)), "too big");
            sim.Run(100);
            Check.Equal(2, guest.Controls.Count, "guest got both");
            Check.Equal("{\"t\":\"room\",\"rev\":1}", guest.Controls[0].Value, "first");
            Check.Equal("{\"t\":\"room\",\"rev\":2}", guest.Controls[1].Value, "second");
            Check.Equal(0, guest.Controls[0].Key, "from slot 0");
            Check.Equal(1, host.Controls.Count, "host got one");
            Check.Equal(1, host.Controls[0].Key, "from slot 1");

            // frames, and the match number
            byte[] frame = TestBytes.Frame(0, 1, 1, 200);
            host.Overlay.SendFrame(0xFF, frame, false);
            sim.Run(20);
            Check.Equal(1, guest.Frames.Count, "frame arrives");
            Check.Equal(0, guest.Frames[0].Key, "from the host");
            Check.BytesEqual(frame, guest.Frames[0].Value, "byte for byte");
            Check.Equal(0, host.Frames.Count, "my own bit in the mask is ignored");
            host.Overlay.SetMatch(7);
            Check.Equal(7, host.Overlay.Match, "match set");
            host.Overlay.SendFrame(1 << 1, frame, false);
            sim.Run(20);
            Check.Equal(1, guest.Frames.Count, "a frame of another match is dropped");
            Check.Equal(1L, guest.Overlay.GetCounters().WrongMatch, "and counted");
            guest.Overlay.SetMatch(7);
            host.Overlay.SendFrame(1 << 1, frame, false);
            guest.Overlay.SendFrame(1 << 0, frame, true);
            sim.Run(20);
            Check.Equal(2, guest.Frames.Count, "same match: delivered");
            Check.Equal(1, host.Frames.Count, "guest -> host, sent twice, delivered once");
            Check.Equal(1L, host.Overlay.GetLinkStats(1).RepeatsDropped, "the repeat was dropped");
            Check.Equal(1L, host.Overlay.GetLinkStats(1).FramesReceived, "frames received");
            Check.Equal(1L, guest.Overlay.GetLinkStats(0).FramesSent, "frames sent counts frames, not copies");

            // 65536 matches later the low 16 bits are the same again: still one match number space
            host.Overlay.SetMatch(7 + 65536);
            host.Overlay.SendFrame(1 << 1, frame, false);
            sim.Run(20);
            Check.Equal(3, guest.Frames.Count, "only the low 16 bits of the match travel");

            OverlayCounters hc = host.Overlay.GetCounters();
            OverlayCounters gc = guest.Overlay.GetCounters();
            Check.Equal(0L, hc.FailedAuthentication + gc.FailedAuthentication, "no authentication failures");
            Check.Equal(0L, hc.BadMagicOrSize + gc.BadMagicOrSize, "no malformed datagrams");
            Check.Equal(0L, hc.UnknownSenderOrEpoch, "host knew every sender");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static byte[] RawHello(int roomBits, int version, byte[] nonce, string json, bool goodTag)
        {
            byte[] j = Encoding.UTF8.GetBytes(json);
            byte[] d = new byte[16 + j.Length + 16];
            Encoding.ASCII.GetBytes("DDOH", 0, 4, d, 0);
            Bytes.WriteU16(d, 4, version);
            Buffer.BlockCopy(nonce, 0, d, 6, 8);
            Bytes.WriteU16(d, 14, j.Length);
            Buffer.BlockCopy(j, 0, d, 16, j.Length);
            byte[] tag = OverlayCrypto.Tag(OverlayCrypto.DeriveJoinKeys(roomBits).MacKey, d, 0, 16 + j.Length);
            if (!goodTag) tag[0] ^= 1;
            Buffer.BlockCopy(tag, 0, d, 16 + j.Length, 16);
            return d;
        }

        private static string RefuseCodeOf(byte[] d)
        {
            if (d == null || d.Length < 17 || !Wire.HasMagic(d, Wire.MagicRefuse)) return null;
            return Encoding.ASCII.GetString(d, 15, d[14]);
        }

        private static void JoinRefusals()
        {
            Sim sim = new Sim(2);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode guest = sim.AddNode("ben", "198.51.100.2");
            MiniRoom room = new MiniRoom(sim, host);
            IPEndPoint hostEp = host.Overlay.LocalEndPoint;

            // wrong room bits -> badcode
            JoinTarget wrong = room.Target(hostEp);
            wrong.RoomBits = 0x123;
            guest.Overlay.BeginJoin(wrong, MiniRoom.HelloJson(guest));
            Check.True(sim.RunUntil(delegate { return guest.Joins.Count == 1; }, 1000), "answered");
            Check.Equal(JoinOutcome.Refused, guest.Joins[0].Outcome, "refused");
            Check.Equal(RefuseCode.BadCode, guest.Joins[0].RefuseCode, "badcode");
            Check.Equal(Texts.BadCode, guest.Joins[0].RefuseText, "the host's words travel too");
            Check.Equal(Proto.ProtocolVersion, guest.Joins[0].HostProtocol, "host protocol");
            Check.Equal(0, room.HellosSeen, "a wrong code never reaches the room logic");
            Check.Equal(-1, guest.Overlay.MySlot, "not in a room");

            // the room logic refuses: full
            room.RefuseCode = RefuseCode.Full;
            guest.Overlay.BeginJoin(room.Target(hostEp), MiniRoom.HelloJson(guest));
            Check.True(sim.RunUntil(delegate { return guest.Joins.Count == 2; }, 1000), "answered");
            Check.Equal(RefuseCode.Full, guest.Joins[1].RefuseCode, "full");
            Check.Equal(Texts.RefusedFull, guest.Joins[1].RefuseText, "default text for the code");
            Check.Equal(1, room.HellosSeen, "the room logic saw it once");
            room.RefuseCode = null;

            // another protocol version: REFUSE "version" without looking at the tag, at most one a second
            ITransport raw = sim.Net.CreateEndpoint(Ep("198.51.100.50:5000"));
            List<byte[]> answers = new List<byte[]>();
            raw.Received += delegate(byte[] d, IPEndPoint from) { answers.Add(d); };
            raw.Start();
            byte[] nonce = { 1, 2, 3, 4, 5, 6, 7, 8 };
            byte[] v2 = RawHello(0x999, Proto.ProtocolVersion + 1, nonce, "{\"proto\":2}", false);
            raw.Send(v2, 0, v2.Length, hostEp);
            raw.Send(v2, 0, v2.Length, hostEp);
            sim.Run(5);
            Check.Equal(1, answers.Count, "one REFUSE for two HELLOs within a second");
            Check.Equal(RefuseCode.Version, RefuseCodeOf(answers[0]), "version");
            Check.Equal(Proto.ProtocolVersion, Bytes.ReadU16(answers[0], 4), "the refusing host says its own version");
            Check.True(Bytes.Same(answers[0], 6, nonce, 0, 8), "nonce echoed");
            sim.Run(1000);
            raw.Send(v2, 0, v2.Length, hostEp);
            sim.Run(5);
            Check.Equal(2, answers.Count, "a second later it answers again");

            // five wrong codes in 10 s from one address: badcode x4, rate, then silence for 30 s
            answers.Clear();
            for (int i = 0; i < 8; i++)
            {
                byte[] n = { 9, 9, 9, 9, 9, 9, 9, (byte)i };
                byte[] bad = RawHello(0xABC, Proto.ProtocolVersion, n, "{}", false);
                raw.Send(bad, 0, bad.Length, hostEp);
                sim.Run(10);
            }
            Check.Equal(5, answers.Count, "four badcode answers and one rate answer, then nothing");
            for (int i = 0; i < 4; i++) Check.Equal(RefuseCode.BadCode, RefuseCodeOf(answers[i]), "badcode " + i);
            Check.Equal(RefuseCode.Rate, RefuseCodeOf(answers[4]), "rate");
            // even a correct HELLO from that address is ignored while the ban lasts
            byte[] good = RawHello(0xABC, Proto.ProtocolVersion, new byte[] { 8, 8, 8, 8, 8, 8, 8, 8 }, "{\"name\":\"nobody\"}", true);
            raw.Send(good, 0, good.Length, hostEp);
            sim.Run(10);
            Check.Equal(5, answers.Count, "ignored during the ban");
            Check.Equal(1, room.HellosSeen, "and not shown to the room logic");
            // other addresses are not affected
            guest.Overlay.BeginJoin(room.Target(hostEp), MiniRoom.HelloJson(guest));
            Check.True(sim.RunUntil(delegate { return guest.Joins.Count == 3; }, 1000), "another address still joins");
            Check.Equal(JoinOutcome.Joined, guest.Joins[2].Outcome, "joined");
            // after 30 s the banned address is heard again
            sim.Run(Proto.HelloBanMs);
            raw.Send(good, 0, good.Length, hostEp);
            sim.Run(10);
            Check.Equal(6, answers.Count, "ban over: answered (refused full, because nobody by that name exists)");
            Check.Equal(RefuseCode.Full, RefuseCodeOf(answers[5]), "the room logic's answer");

            // malformed HELLOs are dropped without an answer
            answers.Clear();
            byte[] cut = Bytes.Slice(good, 0, good.Length - 1);
            raw.Send(cut, 0, cut.Length, hostEp);
            byte[] tiny = Encoding.ASCII.GetBytes("DDOH1234");
            raw.Send(tiny, 0, tiny.Length, hostEp);
            sim.Run(10);
            Check.Equal(0, answers.Count, "no answer to a malformed HELLO");
            Check.True(host.Overlay.GetCounters().HellosIgnored >= 2, "counted as ignored");

            // a node that is not hosting says nothing at all
            SimNode idle = sim.AddNode("idle", "203.0.113.9");
            raw.Send(good, 0, good.Length, idle.Overlay.LocalEndPoint);
            sim.Run(10);
            Check.Equal(0, answers.Count, "not hosting: silent");
            Check.Equal(1L, idle.Overlay.GetCounters().HellosIgnored, "counted");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void HelloRepeats()
        {
            Sim sim = new Sim(3);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 40;
            imp.JitterMs = 30;
            imp.LossPercent = 30;
            imp.DuplicatePercent = 20;
            sim.Net.SetDefault(imp);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            MiniRoom room = new MiniRoom(sim, host);
            int joined = 0;
            for (int i = 0; i < 6; i++)
            {
                SimNode g = sim.AddNode("g" + i, "198.51.100." + (10 + i));
                g.Overlay.BeginJoin(room.Target(host.Overlay.LocalEndPoint), MiniRoom.HelloJson(g));
                Check.True(sim.RunUntil(delegate { return g.Joins.Count == 1; }, 11000), "g" + i + " got an answer");
                if (g.Joins[0].Outcome == JoinOutcome.Joined) joined++;
                room.SyncPeers();
            }
            Check.Equal(6, joined, "everyone joined despite 30 % loss");
            Check.Equal(6, room.HellosSeen, "HelloReceived exactly once per join attempt, however many HELLOs arrived");
            Check.True(host.Overlay.GetCounters().HellosReceived > 6, "repeats did arrive (" + host.Overlay.GetCounters().HellosReceived + ")");
            Check.Equal(7, room.MemberCount, "seven members");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void JoinNeverConfirmed()
        {
            Sim sim = new Sim(4);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode ghost = sim.AddNode("ghost", "198.51.100.60");
            MiniRoom room = new MiniRoom(sim, host);
            // A hand-made HELLO from an endpoint that never speaks again.
            ITransport raw = sim.Net.CreateEndpoint(Ep("198.51.100.61:5000"));
            List<byte[]> answers = new List<byte[]>();
            raw.Received += delegate(byte[] d, IPEndPoint from) { answers.Add(d); };
            raw.Start();
            byte[] hello = RawHello(room.RoomBits, Proto.ProtocolVersion, new byte[] { 4, 4, 4, 4, 4, 4, 4, 4 }, "{\"name\":\"ghost\"}", true);
            raw.Send(hello, 0, hello.Length, host.Overlay.LocalEndPoint);
            long t0 = sim.Clock.NowMs;
            sim.Run(10);
            Check.True(answers.Count >= 1 && Wire.HasMagic(answers[0], Wire.MagicJoined), "JOINED was sent");
            Check.NotNull(host.Overlay.GetLinkStats(1), "the guest is a peer after AcceptHello");
            Check.Equal(LinkPath.None, host.PathTo(1), "but not verified");
            // The same HELLO again gets the same JOINED bytes, and no second event.
            int before = answers.Count;
            byte[] firstJoined = null;
            for (int i = 0; i < answers.Count; i++) if (Wire.HasMagic(answers[i], Wire.MagicJoined)) { firstJoined = answers[i]; break; }
            raw.Send(hello, 0, hello.Length, host.Overlay.LocalEndPoint);
            sim.Run(10);
            byte[] secondJoined = null;
            for (int i = before; i < answers.Count; i++) if (Wire.HasMagic(answers[i], Wire.MagicJoined)) secondJoined = answers[i];
            Check.BytesEqual(firstJoined, secondJoined, "a repeated HELLO gets the same answer, byte for byte");
            Check.Equal(1, room.HellosSeen, "one event");
            // The same HELLO arriving by another route (another source endpoint): still no second member.
            ITransport raw2 = sim.Net.CreateEndpoint(Ep("198.51.100.62:5000"));
            raw2.Start();
            raw2.Send(hello, 0, hello.Length, host.Overlay.LocalEndPoint);
            sim.Run(10);
            Check.Equal(1, room.HellosSeen, "same nonce from a second route does not create a second member");

            Check.True(sim.RunUntil(delegate { return host.Lost.Count > 0; }, 6000), "the host gives up on it");
            Check.Equal("1:silent", host.Lost[0], "PeerLost(1, silent)");
            long waited = sim.Clock.NowMs - t0;
            Check.True(waited >= Proto.JoinConfirmMs && waited <= Proto.JoinConfirmMs + 20, "after 5 s (" + waited + " ms)");
            Check.IsNull(host.Overlay.GetLinkStats(1), "forgotten");
            Check.Equal(0, ghost.Joins.Count, "the real 'ghost' node never joined");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void JoinNoAnswer()
        {
            Sim sim = new Sim(5);
            SimNode guest = sim.AddNode("ben", "198.51.100.2");
            ITransport sink = sim.Net.CreateEndpoint(Ep("203.0.113.1:47820"));
            int hellos = 0;
            sink.Received += delegate(byte[] d, IPEndPoint from) { if (Wire.HasMagic(d, Wire.MagicHello)) hellos++; };
            sink.Start();
            JoinTarget target = new JoinTarget();
            target.RoomBits = 5;
            target.EndPoints = new IPEndPoint[] { Ep("203.0.113.1:47820"), Ep("203.0.113.1:47820"), Ep("192.168.1.20:47820") };
            long t0 = sim.Clock.NowMs;
            guest.Overlay.BeginJoin(target, "{}");
            Check.True(sim.RunUntil(delegate { return guest.Joins.Count == 1; }, 12000), "completes");
            Check.Equal(JoinOutcome.NoAnswer, guest.Joins[0].Outcome, "no answer");
            Check.Equal((long)Proto.JoinTimeoutMs, sim.Clock.NowMs - t0, "after exactly 10 s");
            Check.Equal(20, hellos, "HELLO every 500 ms to each different endpoint (duplicates in the target are sent once)");

            // cancel
            guest.Overlay.BeginJoin(target, "{}");
            sim.Run(700);
            guest.Overlay.CancelJoin();
            Check.Equal(2, guest.Joins.Count, "cancel completes the join");
            Check.Equal(JoinOutcome.Cancelled, guest.Joins[1].Outcome, "cancelled");
            int after = hellos;
            sim.Run(2000);
            Check.Equal(after, hellos, "no HELLO after cancelling");
            guest.Overlay.CancelJoin();
            Check.Equal(2, guest.Joins.Count, "cancelling nothing does nothing");

            // no endpoints at all: no answer on the next tick, not after 10 s
            JoinTarget empty = new JoinTarget();
            guest.Overlay.BeginJoin(empty, "{}");
            sim.Run(2);
            Check.Equal(3, guest.Joins.Count, "completes at once");
            Check.Equal(JoinOutcome.NoAnswer, guest.Joins[2].Outcome, "no answer");
            Check.Throws<ArgumentException>(delegate { guest.Overlay.BeginJoin(target, new string('x', 1025)); }, "hello JSON over 1024 bytes");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        // ------------------------------------------------------------------ replay, tamper, rejoin

        private static void ReplayAndTamper()
        {
            Sim sim = new Sim(6);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "all pairs verified");

            // Record what arrives at b from a.
            List<byte[]> captured = new List<byte[]>();
            IPAddress bAddress = b.Overlay.LocalEndPoint.Address;
            sim.Net.DatagramDelivered += delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if (to.Address.Equals(bAddress) && d.Length >= 32 && d[0] == Wire.SessionMagic && d[1] == Wire.TypeFrame && d[2] == 1) captured.Add((byte[])d.Clone());
            };
            byte[] frame = TestBytes.Frame(1, 2, 1, 300);
            a.Overlay.SendFrame(1 << 2, frame, false);
            sim.Run(5);
            Check.Equal(1, captured.Count, "captured one FRAME datagram from a to b");
            Check.Equal(1, b.Frames.Count, "b got the frame");

            ITransport attacker = sim.Net.CreateEndpoint(Ep("198.51.100.99:4000"));
            attacker.Start();
            IPEndPoint bEp = b.Overlay.LocalEndPoint;
            OverlayCounters c0 = b.Overlay.GetCounters();

            // replay, from the attacker's address and (spoofed in the test) from a's own endpoint
            attacker.Send(captured[0], 0, captured[0].Length, bEp);
            sim.Run(3);
            b.Overlay.HandleDatagram((byte[])captured[0].Clone(), a.Overlay.LocalEndPoint);
            Check.Equal(1, b.Frames.Count, "a replayed frame is not delivered again");
            Check.Equal(c0.Replayed + 2, b.Overlay.GetCounters().Replayed, "both replays counted");

            // every single-byte change is rejected
            long failedBefore = b.Overlay.GetCounters().FailedAuthentication;
            long otherBefore = Others(b.Overlay.GetCounters());
            int tried = 0;
            for (int i = 0; i < captured[0].Length; i += 3)
            {
                byte[] bad = (byte[])captured[0].Clone();
                bad[i] ^= 0x40;
                attacker.Send(bad, 0, bad.Length, bEp);
                tried++;
            }
            sim.Run(3);
            Check.Equal(1, b.Frames.Count, "no tampered frame is delivered");
            OverlayCounters c1 = b.Overlay.GetCounters();
            Check.Equal((long)tried, (c1.FailedAuthentication - failedBefore) + (Others(c1) - otherBefore),
                "every tampered datagram was counted as rejected");
            Check.True(c1.FailedAuthentication - failedBefore > tried / 2, "most as authentication failures");

            // a fresh sequence number with the old bytes: the tag covers the header, so it fails
            byte[] bumped = (byte[])captured[0].Clone();
            Bytes.WriteU64(bumped, Wire.OffSequence, Bytes.ReadU64(bumped, Wire.OffSequence) + 1000);
            long f0 = b.Overlay.GetCounters().FailedAuthentication;
            attacker.Send(bumped, 0, bumped.Length, bEp);
            sim.Run(3);
            Check.Equal(f0 + 1, b.Overlay.GetCounters().FailedAuthentication, "changing the sequence number breaks the tag");
            // ... and a failed datagram must not have moved the replay window:
            a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, 2, 300), false);
            sim.Run(5);
            Check.Equal(2, b.Frames.Count, "the real sender is not locked out by forged sequence numbers");

            // a datagram re-addressed to another member: wrong keys
            byte[] redirected = (byte[])captured[0].Clone();
            redirected[Wire.OffReceiver] = 0;
            long hostFailed = host.Overlay.GetCounters().FailedAuthentication;
            attacker.Send(redirected, 0, redirected.Length, host.Overlay.LocalEndPoint);
            sim.Run(3);
            Check.Equal(hostFailed + 1, host.Overlay.GetCounters().FailedAuthentication, "keys are bound to the receiver slot");
            Check.Equal(0, host.Frames.Count, "nothing delivered at the host");

            // unknown sender slot, slot out of range, not a member
            byte[] unknown = (byte[])captured[0].Clone();
            unknown[Wire.OffSender] = 5;
            byte[] outOfRange = (byte[])captured[0].Clone();
            outOfRange[Wire.OffSender] = 200;
            long u0 = b.Overlay.GetCounters().UnknownSenderOrEpoch;
            attacker.Send(unknown, 0, unknown.Length, bEp);
            attacker.Send(outOfRange, 0, outOfRange.Length, bEp);
            sim.Run(3);
            Check.Equal(u0 + 2, b.Overlay.GetCounters().UnknownSenderOrEpoch, "unknown senders counted");

            // an old datagram far outside the window
            for (uint i = 3; i < 140; i++) a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, i, 60), false);
            sim.Run(5);
            long r0 = b.Overlay.GetCounters().Replayed;
            attacker.Send(captured[0], 0, captured[0].Length, bEp);
            sim.Run(3);
            Check.Equal(r0 + 1, b.Overlay.GetCounters().Replayed, "older than the 128-entry window: dropped");
            Check.Equal(139, b.Frames.Count, "all real frames arrived exactly once");

            // a node that is in no room at all
            SimNode idle = sim.AddNode("idle", "203.0.113.50");
            attacker.Send(captured[0], 0, captured[0].Length, idle.Overlay.LocalEndPoint);
            sim.Run(3);
            Check.Equal(1L, idle.Overlay.GetCounters().UnknownSenderOrEpoch, "no session: dropped and counted");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static long Others(OverlayCounters c)
        {
            return c.UnknownSenderOrEpoch + c.BadMagicOrSize + c.Replayed + c.RelayRefused;
        }

        private static void RejoinNewEpoch()
        {
            Sim sim = new Sim(7);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            MiniRoom room = new MiniRoom(sim, host);
            Check.Equal(1, room.Join(a), "a is slot 1");
            Check.Equal(2, room.Join(b), "b is slot 2");
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "all pairs verified");
            int oldEpoch = a.LastJoin.Epoch;

            // Record everything a (slot 1) sends in its first life.
            List<byte[]> toHost = new List<byte[]>();
            List<byte[]> toB = new List<byte[]>();
            Action<byte[], IPEndPoint, IPEndPoint> tap = delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if (d.Length < 32 || d[0] != Wire.SessionMagic || d[2] != 1) return;
                if (d[3] == 0) toHost.Add((byte[])d.Clone());
                else if (d[3] == 2) toB.Add((byte[])d.Clone());
            };
            sim.Net.DatagramDelivered += tap;
            host.Overlay.SendControl(1, "{\"t\":\"room\",\"rev\":1}");
            a.Overlay.SendControl(0, "{\"t\":\"stats\",\"life\":1}");
            for (uint i = 1; i <= 5; i++) a.Overlay.SendFrame(0xFF, TestBytes.Frame(1, 9, i, 80), false);
            sim.Run(1500);
            sim.Net.DatagramDelivered -= tap;
            Check.True(toHost.Count > 5 && toB.Count > 5, "captured a's first life");
            Check.Equal(1UL, Bytes.ReadU64(toB[0], Wire.OffSequence) > 0 ? 1UL : 0UL, "sequence numbers start above zero");

            // a leaves; the room frees the slot.
            a.Overlay.LeaveSession();
            Check.Equal(-1, a.Overlay.MySlot, "a left");
            Check.True(sim.RunUntil(delegate { return host.Lost.Contains("1:bye") && b.Lost.Contains("1:bye"); }, 500), "BYE reaches the host and b");
            Check.Equal(1, CountOf(host.Lost, "1:bye"), "PeerLost(bye) raised once although BYE is sent three times");
            room.Forget(1);
            Check.IsNull(host.Overlay.GetLinkStats(1), "slot 1 is free");

            // a comes back: same slot, new epoch.
            int hostFramesBefore = host.Frames.Count;
            int bFramesBefore = b.Frames.Count;
            Check.Equal(1, room.Join(a), "lowest free slot again");
            int newEpoch = a.LastJoin.Epoch;
            Check.True(newEpoch > oldEpoch, "the host never reuses an epoch (" + oldEpoch + " -> " + newEpoch + ")");
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "verified again");

            // Everything from the first life is refused by the host and by b.
            ITransport attacker = sim.Net.CreateEndpoint(Ep("198.51.100.99:4000"));
            attacker.Start();
            OverlayCounters h0 = host.Overlay.GetCounters();
            OverlayCounters b0 = b.Overlay.GetCounters();
            for (int i = 0; i < toHost.Count; i++) host.Overlay.HandleDatagram((byte[])toHost[i].Clone(), a.Overlay.LocalEndPoint);
            for (int i = 0; i < toB.Count; i++) b.Overlay.HandleDatagram((byte[])toB[i].Clone(), a.Overlay.LocalEndPoint);
            OverlayCounters h1 = host.Overlay.GetCounters();
            OverlayCounters b1 = b.Overlay.GetCounters();
            Check.Equal((long)toHost.Count, h1.UnknownSenderOrEpoch - h0.UnknownSenderOrEpoch, "host: old-epoch datagrams are refused by their epoch");
            Check.Equal((long)toB.Count, b1.UnknownSenderOrEpoch - b0.UnknownSenderOrEpoch, "b: old-epoch datagrams are refused by their epoch");
            // The same bytes with the new epoch written into the header: the keys differ, the tag fails.
            for (int i = 0; i < toHost.Count; i++)
            {
                byte[] forged = (byte[])toHost[i].Clone();
                Bytes.WriteU16(forged, Wire.OffEpoch, newEpoch);
                Bytes.WriteU64(forged, Wire.OffSequence, 5000 + (ulong)i);
                host.Overlay.HandleDatagram(forged, a.Overlay.LocalEndPoint);
            }
            Check.Equal((long)toHost.Count, host.Overlay.GetCounters().FailedAuthentication - h1.FailedAuthentication,
                "old datagrams relabelled with the new epoch fail authentication (new keys)");
            Check.Equal(hostFramesBefore, host.Frames.Count, "no old frame was delivered to the host");
            Check.Equal(bFramesBefore, b.Frames.Count, "no old frame was delivered to b");
            Check.Equal(1, host.Controls.Count, "no old control message was delivered twice");

            // The new life works, with counters and the control channel starting again.
            List<ulong> firstSeqs = new List<ulong>();
            Action<byte[], IPEndPoint, IPEndPoint> tap2 = delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if (d.Length >= 32 && d[0] == Wire.SessionMagic && d[2] == 1 && d[1] == Wire.TypeFrame && d[3] == 2)
                {
                    firstSeqs.Add(Bytes.ReadU64(d, Wire.OffSequence));
                    Check.Equal(newEpoch, Bytes.ReadU16(d, Wire.OffEpoch), "header carries the new epoch");
                }
            };
            sim.Net.DatagramDelivered += tap2;
            a.Overlay.SendFrame(0xFF, TestBytes.Frame(1, 9, 100, 80), false);
            a.Overlay.SendControl(0, "{\"t\":\"stats\",\"life\":2}");
            host.Overlay.SendControl(1, "{\"t\":\"room\",\"rev\":2}");
            sim.Run(100);
            sim.Net.DatagramDelivered -= tap2;
            Check.Equal(hostFramesBefore + 1, host.Frames.Count, "new frame reaches the host");
            Check.Equal(bFramesBefore + 1, b.Frames.Count, "new frame reaches b");
            Check.Equal(2, host.Controls.Count, "new control message reaches the host");
            Check.Equal("{\"t\":\"stats\",\"life\":2}", host.Controls[1].Value, "content");
            Check.Equal("{\"t\":\"room\",\"rev\":2}", a.Controls[a.Controls.Count - 1].Value, "host -> a works on the new channel");
            Check.True(firstSeqs.Count == 1 && firstSeqs[0] < 40, "the pair counter restarted near 1 under the new keys (" + (firstSeqs.Count > 0 ? firstSeqs[0].ToString() : "-") + ")");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static int CountOf(List<string> list, string value)
        {
            int n = 0;
            for (int i = 0; i < list.Count; i++) if (list[i] == value) n++;
            return n;
        }

        // ------------------------------------------------------------------ control channel on the overlay

        private static string Message(int length, int number)
        {
            StringBuilder sb = new StringBuilder(length);
            sb.Append("{\"n\":").Append(number).Append(",\"p\":\"");
            while (sb.Length < length - 2) sb.Append((char)('a' + (sb.Length + number) % 26));
            sb.Append("\"}");
            return sb.ToString();
        }

        private static void ControlLossy()
        {
            Sim sim = new Sim(8);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode guest = sim.AddNode("ben", "198.51.100.2");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(guest);
            sim.Run(100);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 20;
            imp.JitterMs = 40;
            imp.LossPercent = 30;
            imp.DuplicatePercent = 5;
            imp.ReorderPercent = 20;
            sim.Net.SetDefault(imp);

            Random r = new Random(77);
            List<string> down = new List<string>();
            List<string> up = new List<string>();
            int ms = 0;
            sim.PerMs = delegate
            {
                ms++;
                if (ms % 250 == 0 && down.Count < 240)
                {
                    string m = Message(down.Count % 20 == 0 ? Proto.ControlMaxMessageBytes : 100 + r.Next(3000), down.Count);
                    if (host.Overlay.SendControl(1, m)) down.Add(m);
                }
                if (ms % 400 == 0 && up.Count < 150)
                {
                    string m = Message(60 + r.Next(600), 50000 + up.Count);
                    if (guest.Overlay.SendControl(0, m)) up.Add(m);
                }
            };
            sim.Run(60000);
            sim.PerMs = null;
            Check.True(sim.RunUntil(delegate { return guest.Controls.Count >= down.Count && host.Controls.Count >= up.Count; }, 30000),
                "everything arrives in the end (guest " + guest.Controls.Count + "/" + down.Count + ", host " + host.Controls.Count + "/" + up.Count + ")");
            Check.Equal(240, down.Count, "all host messages were accepted");
            Check.Equal(150, up.Count, "all guest messages were accepted");
            Check.Equal(down.Count, guest.Controls.Count, "no message twice (host -> guest)");
            Check.Equal(up.Count, host.Controls.Count, "no message twice (guest -> host)");
            for (int i = 0; i < down.Count; i++) Check.True(down[i] == guest.Controls[i].Value, "host -> guest message " + i + " whole and in order");
            for (int i = 0; i < up.Count; i++) Check.True(up[i] == host.Controls[i].Value, "guest -> host message " + i + " whole and in order");
            Check.Equal(0, host.Lost.Count + guest.Lost.Count, "nobody was declared lost");
            Check.Equal(0L, host.Overlay.GetCounters().FailedAuthentication + guest.Overlay.GetCounters().FailedAuthentication, "no authentication failures");
            int loss = guest.Overlay.GetLinkStats(0).LossPercent;
            Check.True(loss >= 15 && loss <= 45, "the guest measures roughly the 30 % loss from sequence gaps (" + loss + " %)");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void ControlGiveUp()
        {
            Sim sim = new Sim(9);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode guest = sim.AddNode("ben", "198.51.100.2");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(guest);
            sim.Run(100);
            // One-way failure: the host still hears the guest, but nothing from the host arrives.
            LinkImpairment dead = new LinkImpairment();
            dead.Blocked = true;
            sim.Net.SetLink(host.Overlay.LocalEndPoint.Address, guest.Overlay.LocalEndPoint.Address, dead);
            long t0 = sim.Clock.NowMs;
            Check.True(host.Overlay.SendControl(1, "{\"t\":\"room\"}"), "queued");
            Check.True(sim.RunUntil(delegate { return host.Lost.Count > 0; }, 12000), "the host gives up");
            Check.Equal("1:control", host.Lost[0], "PeerLost(1, control)");
            long waited = sim.Clock.NowMs - t0;
            Check.True(waited >= Proto.ControlGiveUpMs && waited <= Proto.ControlGiveUpMs + 5, "10 s after the first send (" + waited + " ms)");
            Check.False(host.Overlay.SendControl(1, "{}"), "no more control to a lost peer");
            sim.Run(5000);
            Check.Equal(1, host.Lost.Count, "reported once");
            // The guest, hearing nothing from the host for 8 s, has declared the host lost too.
            Check.Contains(string.Join(",", guest.Lost.ToArray()), "0:silent", "the guest sees the host go silent");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        // ------------------------------------------------------------------ frames

        private static void FrameRules()
        {
            Sim sim = new Sim(10);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            // Not in a room: nothing happens, nothing throws.
            host.Overlay.SendFrame(0xFF, TestBytes.Frame(0, 1, 1, 100), true);
            host.Overlay.SendFrame(0xFF, null, true);
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            // b and a cannot reach each other at all for now (not even through the host: block the pair and the relay legs stay open, so use a's view only)
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "verified");

            long sentBefore = a.Overlay.GetCounters().DatagramsSent;
            a.Overlay.SendFrame((1 << 0) | (1 << 2) | (1 << 1) | (1 << 6), TestBytes.Frame(1, 0, 1, 1300), false);
            Check.Equal(sentBefore + 2, a.Overlay.GetCounters().DatagramsSent, "one datagram per target with a path; my own slot and an absent slot are skipped");
            sim.Run(5);
            Check.Equal(1, host.Frames.Count, "1300 bytes is carried");
            Check.Equal(1300, host.Frames[0].Value.Length, "whole");
            Check.Equal(1, b.Frames.Count, "to b too");

            sentBefore = a.Overlay.GetCounters().DatagramsSent;
            a.Overlay.SendFrame(0xFF, new byte[1301], true);
            a.Overlay.SendFrame(0xFF, new byte[5000], true);
            a.Overlay.SendFrame(0xFF, new byte[13], true);
            Check.Equal(sentBefore, a.Overlay.GetCounters().DatagramsSent, "oversized (and undersized) frames are not sent");
            Check.Equal(3L, a.Overlay.FramesTooBig, "and are counted");
            Check.True(sim.Log.Contains("was dropped (the limit is 1300)"), "logged once");
            a.Overlay.SendFrame(0xFF, new byte[14], false);
            sim.Run(5);
            Check.Equal(2, host.Frames.Count, "14 bytes (header only) is the smallest frame");

            // duplicate: two datagrams, same bytes, delivered once
            List<byte[]> seen = new List<byte[]>();
            Action<byte[], IPEndPoint, IPEndPoint> tap = delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if (d[0] == Wire.SessionMagic && d[1] == Wire.TypeFrame && d[2] == 1 && d[3] == 2) seen.Add(d);
            };
            sim.Net.DatagramDelivered += tap;
            a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, 7, 90), true);
            sim.Run(5);
            sim.Net.DatagramDelivered -= tap;
            Check.Equal(2, seen.Count, "sent twice");
            Check.BytesEqual(seen[0], seen[1], "the same bytes, same sequence number");
            Check.Equal(3, b.Frames.Count, "delivered once (b had two frames before)");
            Check.Equal(16 + 90 + 16, seen[0].Length, "one frame per datagram: header + frame + tag");

            // a target with no verified path is skipped silently
            sim.Net.SetBlocked(a.Overlay.LocalEndPoint.Address, b.Overlay.LocalEndPoint.Address, true);
            sim.Net.SetBlocked(a.Overlay.LocalEndPoint.Address, host.Overlay.LocalEndPoint.Address, true);
            sim.Run(PathDeadPlus);
            Check.Equal(LinkPath.None, a.PathTo(2), "no path to b");
            sentBefore = a.Overlay.GetCounters().DatagramsSent;
            long skipped = a.Overlay.FramesSkippedNoPath;
            a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, 8, 90), true);
            Check.Equal(sentBefore, a.Overlay.GetCounters().DatagramsSent, "nothing sent to a peer without a path");
            Check.Equal(skipped + 1, a.Overlay.FramesSkippedNoPath, "counted");

            // closed overlay: still no exception
            a.Overlay.Close();
            a.Overlay.SendFrame(0xFF, TestBytes.Frame(1, 2, 9, 90), true);
            Check.False(a.Overlay.SendControl(0, "{}"), "no control when closed");
            Check.False(a.Overlay.IsOpen, "closed");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private const int PathDeadPlus = OverlayNode.PathDeadMs + 1200;

        // ------------------------------------------------------------------ silence, bye

        private static void SilenceAndBye()
        {
            Sim sim = new Sim(11);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "verified");
            sim.Run(1000);

            // a's cable is pulled.
            long t0 = sim.Clock.NowMs;
            IPAddress aAddr = a.Overlay.LocalEndPoint.Address;
            sim.Net.SetBlocked(aAddr, host.Overlay.LocalEndPoint.Address, true);
            sim.Net.SetBlocked(aAddr, b.Overlay.LocalEndPoint.Address, true);
            Check.True(sim.RunUntil(delegate { return host.PathTo(1) == LinkPath.None; }, 6000), "the host's path to a falls to none");
            long pathGone = sim.Clock.NowMs - t0;
            Check.True(pathGone >= 3000 && pathGone <= 5100, "about 4 s without a PONG (" + pathGone + " ms)");
            Check.Equal(0, host.Lost.Count, "not lost yet");
            Check.True(sim.RunUntil(delegate { return host.Lost.Count > 0; }, 6000), "then lost");
            Check.Equal("1:silent", host.Lost[0], "PeerLost(1, silent)");
            long lostAfter = sim.Clock.NowMs - t0;
            Check.True(lostAfter >= 7000 && lostAfter <= 9100, "8 s after the last datagram (" + lostAfter + " ms)");
            Check.True(sim.RunUntil(delegate { return b.Lost.Contains("1:silent") && a.Lost.Contains("0:silent") && a.Lost.Contains("2:silent"); }, 3000),
                "b loses a, and a loses both");
            sim.Run(20000);
            Check.Equal(1, CountOf(host.Lost, "1:silent"), "reported once, not every tick");
            Check.True(sim.Log.Contains("Player 2 lost connection (no data for 8 seconds)."), "plain-English log line");

            // The cable goes back in before the room forgot a: the link recovers by itself.
            sim.Net.SetBlocked(aAddr, host.Overlay.LocalEndPoint.Address, false);
            sim.Net.SetBlocked(aAddr, b.Overlay.LocalEndPoint.Address, false);
            Check.True(sim.RunUntil(room.AllPairsVerified, 40000), "paths come back when the network does");
            Check.True(sim.Log.Contains("is answering again"), "logged");

            // b leaves politely.
            b.Overlay.LeaveSession();
            Check.True(sim.RunUntil(delegate { return host.Lost.Contains("2:bye") && a.Lost.Contains("2:bye"); }, 500),
                "BYE reaches everyone (host: " + string.Join(",", host.Lost.ToArray()) + " a: " + string.Join(",", a.Lost.ToArray()) + ")");
            sim.Run(500);
            Check.Equal(1, CountOf(host.Lost, "2:bye"), "once");
            Check.Equal(LinkPath.None, host.PathTo(2), "no path to someone who left");
            Check.Equal(-1, b.Overlay.MySlot, "b has no slot");
            Check.Equal(0, b.Overlay.GetAllLinkStats().Length, "b forgot its peers");
            Check.True(b.Overlay.IsOpen, "the socket stays open after leaving");
            // The host closes: BYE to the rest.
            host.Overlay.Close();
            sim.Run(50);
            Check.True(a.Lost.Contains("0:bye"), "closing says BYE");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void LinkNumbers()
        {
            Sim sim = new Sim(12);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode guest = sim.AddNode("ben", "198.51.100.2");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(guest);
            LinkImpairment there = new LinkImpairment();
            there.DelayMs = 25;
            LinkImpairment back = new LinkImpairment();
            back.DelayMs = 35;
            IPAddress h = host.Overlay.LocalEndPoint.Address;
            IPAddress g = guest.Overlay.LocalEndPoint.Address;
            sim.Net.SetLink(h, g, there);
            sim.Net.SetLink(g, h, back);
            sim.Run(60000);
            LinkStats s = guest.Overlay.GetLinkStats(0);
            Check.True(s.RttMs >= 59 && s.RttMs <= 62, "round trip is the sum of both directions, 60 ms (" + s.RttMs + ")");
            Check.True(s.JitterMs <= 2, "steady link, no jitter (" + s.JitterMs + ")");
            Check.Equal(0, s.LossPercent, "no loss");
            Check.True(sim.Clock.NowMs - s.LastHeardMs <= 1100, "heard within the last ping interval");
            Check.True(s.Verified, "verified");

            // jitter shows up
            there.JitterMs = 40;
            sim.Net.SetLink(h, g, there);
            sim.Run(20000);
            s = guest.Overlay.GetLinkStats(0);
            Check.True(s.JitterMs >= 4, "jitter is measured (" + s.JitterMs + ")");
            Check.True(s.RttMs >= 65 && s.RttMs <= 95, "round trip grows by about half the jitter (" + s.RttMs + ")");

            // loss shows up on the side that is missing datagrams, within five seconds
            there.JitterMs = 0;
            there.LossPercent = 40;
            sim.Net.SetLink(h, g, there);
            int n = 0;
            sim.PerMs = delegate
            {
                // traffic, so there is something to lose
                if (++n % 20 == 0) host.Overlay.SendFrame(1 << 1, TestBytes.Frame(0, 1, (uint)n, 60), false);
            };
            sim.Run(8000);
            s = guest.Overlay.GetLinkStats(0);
            Check.True(s.LossPercent >= 30 && s.LossPercent <= 50, "40 % loss from the host is measured by the guest (" + s.LossPercent + ")");
            Check.Equal(0, host.Overlay.GetLinkStats(1).LossPercent, "the other direction is clean");
            there.LossPercent = 0;
            sim.Net.SetLink(h, g, there);
            sim.Run(7000);
            Check.Equal(0, guest.Overlay.GetLinkStats(0).LossPercent, "and it clears when the loss stops");
            sim.PerMs = null;
            Check.Equal(2, guest.Overlay.GetAllLinkStats().Length == 1 ? 2 : 0, "GetAllLinkStats lists the one peer");
            Check.IsNull(guest.Overlay.GetLinkStats(5), "no such peer");
            Check.IsNull(guest.Overlay.GetLinkStats(-1), "bad slot");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        // ------------------------------------------------------------------ home-network search

        private static void LanSearch()
        {
            Sim sim = new Sim(13);
            SimNode host = sim.AddNode("host", "192.168.1.20");
            SimNode other = sim.AddNode("other", "192.168.1.21");       // open overlay, not hosting
            SimNode seeker = sim.AddNode("seeker", "192.168.1.30");
            SimNode far = sim.AddNode("far", "192.168.2.30");            // another home network
            MiniRoom room = new MiniRoom(sim, host);
            string announce = "{\"name\":\"Ann\",\"players\":1,\"max\":8,\"phase\":\"lobby\",\"bits\":2748,\"port\":47820,\"proto\":1}";

            seeker.Overlay.BeginLanSearch();
            sim.Run(Proto.LanSearchMs + 10);
            Check.Equal(0, seeker.LanRooms.Count, "a host with no announcement does not answer");

            host.Overlay.SetLanAnnouncement(announce);
            seeker.Overlay.BeginLanSearch();
            far.Overlay.BeginLanSearch();
            host.Overlay.BeginLanSearch();
            sim.Run(20);
            Check.Equal(1, seeker.LanRooms.Count, "found");
            Check.Equal(announce, seeker.LanRooms[0].Json, "the announcement JSON");
            Check.Equal("192.168.1.20:47820", seeker.LanRooms[0].From.ToString(), "where to join");
            Check.Equal(0, far.LanRooms.Count, "another home network hears nothing");
            Check.Equal(0, host.LanRooms.Count, "a host does not find itself");
            Check.Equal(0, other.LanRooms.Count, "someone who did not ask gets nothing");

            // the found room can be joined with exactly what the answer gave
            JsonObject o = Json.ParseObject(seeker.LanRooms[0].Json);
            JoinTarget t = new JoinTarget();
            t.RoomBits = o.GetInt("bits", -1);
            t.EndPoints = new IPEndPoint[] { new IPEndPoint(seeker.LanRooms[0].From.Address, o.GetInt("port", 0)) };
            seeker.Overlay.BeginJoin(t, MiniRoom.HelloJson(seeker));
            Check.True(sim.RunUntil(delegate { return seeker.Joins.Count == 1; }, 1000), "join answered");
            Check.Equal(JoinOutcome.Joined, seeker.Joins[0].Outcome, "joined the room found on the home network");
            Check.Equal(LinkPath.Lan, seeker.PathTo(0), "a home-network address is path 'lan'");

            // answers after the 1500 ms window are ignored
            sim.Run(Proto.LanSearchMs);
            ITransport raw = sim.Net.CreateEndpoint(Ep("192.168.1.99:47825"));
            int answers = 0;
            raw.Received += delegate(byte[] d, IPEndPoint from) { if (Wire.HasMagic(d, Wire.MagicLanAnswer)) answers++; };
            raw.Start();
            // at most five answers a second in total
            for (int i = 0; i < 12; i++)
            {
                byte[] q = new byte[14];
                Encoding.ASCII.GetBytes("DDOQ", 0, 4, q, 0);
                Bytes.WriteU16(q, 4, Proto.ProtocolVersion);
                q[13] = (byte)i;
                raw.Send(q, 0, q.Length, host.Overlay.LocalEndPoint);
            }
            sim.Run(20);
            Check.Equal(5, answers, "five answers a second, no more");
            sim.Run(1000);
            byte[] wrongVersion = new byte[14];
            Encoding.ASCII.GetBytes("DDOQ", 0, 4, wrongVersion, 0);
            Bytes.WriteU16(wrongVersion, 4, Proto.ProtocolVersion + 1);
            raw.Send(wrongVersion, 0, wrongVersion.Length, host.Overlay.LocalEndPoint);
            sim.Run(20);
            Check.Equal(5, answers, "a query of another protocol version is not answered");

            // a question from an internet address gets silence (the answer carries the room bits and the host's name)
            sim.Run(1000);
            ITransport stranger = sim.Net.CreateEndpoint(Ep("198.51.100.99:47825"));
            int strangerAnswers = 0;
            stranger.Received += delegate(byte[] d, IPEndPoint from) { strangerAnswers++; };
            stranger.Start();
            long ignoredBefore = host.Overlay.GetCounters().HellosIgnored;
            byte[] fromOutside = new byte[14];
            Encoding.ASCII.GetBytes("DDOQ", 0, 4, fromOutside, 0);
            Bytes.WriteU16(fromOutside, 4, Proto.ProtocolVersion);
            fromOutside[13] = 99;
            stranger.Send(fromOutside, 0, fromOutside.Length, host.Overlay.LocalEndPoint);
            sim.Run(20);
            Check.Equal(0, strangerAnswers, "a home-network question from the internet gets no answer");
            Check.Equal(ignoredBefore + 1, host.Overlay.GetCounters().HellosIgnored, "and is counted");

            // a forged answer with the wrong nonce is ignored; null announcement stops answering
            SimNode second = sim.AddNode("second", "192.168.1.40");
            second.Overlay.BeginLanSearch();
            byte[] forged = new byte[16 + 2];
            Encoding.ASCII.GetBytes("DDOA", 0, 4, forged, 0);
            Bytes.WriteU16(forged, 4, Proto.ProtocolVersion);
            Bytes.WriteU16(forged, 14, 2);
            forged[16] = (byte)'{';
            forged[17] = (byte)'}';
            raw.Send(forged, 0, forged.Length, second.Overlay.LocalEndPoint);
            sim.Run(20);
            Check.Equal(1, second.LanRooms.Count, "only the real room, not the forged answer");
            host.Overlay.SetLanAnnouncement(null);
            sim.Run(Proto.LanSearchMs);
            second.Overlay.BeginLanSearch();
            sim.Run(Proto.LanSearchMs);
            Check.Equal(1, second.LanRooms.Count, "no answer after the announcement was removed");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        // ------------------------------------------------------------------ connection test

        private static bool WaitFor(Sim sim, Func<bool> done)
        {
            // The connection test has a worker thread (name lookup, router), so real time is needed too.
            DateTime limit = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < limit)
            {
                sim.Run(25);
                if (done()) return true;
                System.Threading.Thread.Sleep(1);
            }
            return false;
        }

        private static void ConnectionTestFakes()
        {
            Sim sim = new Sim(14);
            FakeStun stun = new FakeStun(Ep("203.0.113.5:47820"), Ep("203.0.113.5:47820"));
            FakePortMapper mapper = new FakePortMapper(true, IPAddress.Parse("203.0.113.5"));
            SimNode n = sim.AddNode("host", new TestEnvironment(sim.Net, IPAddress.Parse("192.168.1.20"), stun, mapper));
            Check.IsNull(n.Overlay.LastConnectionReport, "no report before the first test");
            n.Overlay.BeginConnectionTest();
            n.Overlay.BeginConnectionTest();      // one at a time: the second call is ignored
            Check.True(WaitFor(sim, delegate { return n.Reports.Count > 0; }), "the test completes");
            sim.Run(50);
            Check.Equal(1, n.Reports.Count, "one result for one test");
            ConnectionReport r = n.Reports[0];
            Check.Equal(HostAbility.Yes, r.CanHost, "mapped: can host");
            Check.True(r.UpnpMapped, "UPnP mapped");
            Check.Equal(NatKind.Easy, r.Nat, "nat kind");
            Check.Equal("203.0.113.5:47820", r.PublicEndPoint.ToString(), "public endpoint");
            Check.Equal("192.168.1.20:47820", r.LanEndPoints[0].ToString(), "home endpoint");
            Check.Equal(ConnectionAdvice.HeadlineYes, r.Headline, "headline");
            Check.True(ReferenceEquals(r, n.Overlay.LastConnectionReport), "LastConnectionReport");
            Check.Equal(1, mapper.MapCalls, "one mapping attempt");
            Check.Equal(1, stun.BeginCalls, "one STUN run");
            Check.Equal(47820, mapper.MappedPorts[0], "the overlay's own port was mapped");
            Check.True(RoomCode.CanEncode(r.PublicEndPoint), "a room code can be made from it");

            n.Overlay.ReleasePortMapping();
            DateTime limit = DateTime.UtcNow.AddSeconds(5);
            while (mapper.UnmapCalls == 0 && DateTime.UtcNow < limit) System.Threading.Thread.Sleep(1);
            Check.Equal(1, mapper.UnmapCalls, "the mapping is removed");
            Check.Equal(0, mapper.MappedPorts.Length, "nothing left mapped");
            n.Overlay.ReleasePortMapping();
            System.Threading.Thread.Sleep(20);
            Check.Equal(1, mapper.UnmapCalls, "releasing twice does nothing more");

            // Close() removes a mapping too.
            n.Overlay.BeginConnectionTest();
            Check.True(WaitFor(sim, delegate { return n.Reports.Count > 1; }), "second test completes");
            n.Overlay.Close();
            Check.Equal(2, mapper.UnmapCalls, "Close removes the mapping before returning");

            // No STUN, no mapper at all.
            SimNode bare = sim.AddNode("bare", "192.168.1.21");
            bare.Overlay.BeginConnectionTest();
            Check.True(WaitFor(sim, delegate { return bare.Reports.Count > 0; }), "completes without STUN or a mapper");
            Check.Equal(HostAbility.HomeNetworkOnly, bare.Reports[0].CanHost, "nothing answered: home network only");
            Check.Equal(NatKind.NoAnswer, bare.Reports[0].Nat, "no answer");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void ConnectionTestThroughNat()
        {
            Sim sim = new Sim(15);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 10;
            sim.Net.SetDefault(imp);
            FakeStunServer s1 = new FakeStunServer(sim.Net, Ep("198.51.100.1:19302"), true);
            FakeStunServer s2 = new FakeStunServer(sim.Net, Ep("198.51.100.2:3478"), true);
            IPEndPoint[] servers = { s1.EndPoint, s2.EndPoint };

            FakeNatRouter cone = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.PortRestricted, false);
            SimNode easy = sim.AddNode("easy", cone.CreateEnvironment(IPAddress.Parse("192.168.1.20"), new StunClient(sim.Clock), new FakePortMapper(false, null), servers));
            FakeNatRouter symmetric = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.11"), FakeNatKind.Symmetric, false);
            SimNode hard = sim.AddNode("hard", symmetric.CreateEnvironment(IPAddress.Parse("192.168.2.20"), new StunClient(sim.Clock), new FakePortMapper(false, null), servers));
            // a PC whose provider gives no answer at all
            TestEnvironment deadEnv = new TestEnvironment(sim.Net, IPAddress.Parse("192.168.3.20"), new StunClient(sim.Clock), null);
            SimNode dead = sim.AddNode("dead", deadEnv);

            easy.Overlay.BeginConnectionTest();
            hard.Overlay.BeginConnectionTest();
            dead.Overlay.BeginConnectionTest();
            Check.True(WaitFor(sim, delegate { return easy.Reports.Count > 0 && hard.Reports.Count > 0 && dead.Reports.Count > 0; }), "all three complete");

            ConnectionReport e = easy.Reports[0];
            Check.Equal(NatKind.Easy, e.Nat, "cone router: both servers saw the same endpoint");
            Check.Equal(HostAbility.Unlikely, e.CanHost, "but it did not open the port, so nothing is promised (HostingTests: a friend does not get in)");
            Check.Equal(ConnectionAdvice.HeadlineClosed, e.Headline, "headline says so");
            Check.Equal("203.0.113.10:47820", e.PublicEndPoint.ToString(), "the router's address and the kept port");
            Check.False(e.UpnpMapped, "no mapping");

            ConnectionReport h = hard.Reports[0];
            Check.Equal(NatKind.Difficult, h.Nat, "symmetric router: different ports");
            Check.Equal(HostAbility.Unlikely, h.CanHost, "unlikely");
            Check.Equal(ConnectionAdvice.HeadlineUnlikely, h.Headline, "headline says to forward the port");
            Check.Equal("203.0.113.11:47820", h.PublicEndPoint.ToString(), "and that port is the one friends are sent to");

            ConnectionReport d = dead.Reports[0];
            Check.Equal(NatKind.NoAnswer, d.Nat, "placeholder servers never answer");
            Check.Equal(HostAbility.HomeNetworkOnly, d.CanHost, "home network only");
            Check.True(s1.Requests >= 2 && s2.Requests >= 2, "the real STUN code talked to the in-memory servers");
            Check.Equal(0L, easy.Overlay.GetCounters().BadMagicOrSize, "STUN answers on the overlay socket are not counted as garbage");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        // ------------------------------------------------------------------ logs

        private static void LogsClean()
        {
            Sim sim = new Sim(16);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "192.168.7.3");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            sim.RunUntil(room.AllPairsVerified, 3000);
            host.Overlay.SetLanAnnouncement("{\"name\":\"Ann\"}");
            a.Overlay.SendFrame(0xFF, new byte[2000], false);
            sim.Net.SetBlocked(a.Overlay.LocalEndPoint.Address, b.Overlay.LocalEndPoint.Address, true);
            sim.Run(20000);
            b.Overlay.LeaveSession();
            sim.Run(200);
            sim.CloseAll();
            string[] lines = sim.Log.Snapshot();
            Check.True(lines.Length > 10, "the overlay does log (" + lines.Length + " lines)");
            string[] secrets = { "203.0.113", "198.51.100", "192.168.7", "47820", Bytes.ToHex(room.Secret), "ABC", "2748" };
            bool sawOnline = false;
            for (int i = 0; i < lines.Length; i++)
            {
                for (int k = 0; k < secrets.Length; k++)
                {
                    Check.True(lines[i].IndexOf(secrets[k], StringComparison.Ordinal) < 0, "log line contains '" + secrets[k] + "': " + lines[i]);
                }
                if (lines[i].StartsWith("online|overlay|", StringComparison.Ordinal))
                {
                    sawOnline = true;
                    Check.True(lines[i].EndsWith(".", StringComparison.Ordinal), "sentence ends with a full stop: " + lines[i]);
                    Check.True(lines[i].IndexOf("host\"", StringComparison.Ordinal) < 0, "no names: " + lines[i]);
                }
            }
            Check.True(sawOnline, "online channel used");
            Check.True(sim.Log.Contains("Player 2 and Player 3 are connected directly"), "pair line as in CONTRACTS.md section 12");
        }
    }
}
