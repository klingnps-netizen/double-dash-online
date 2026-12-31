using System;
using System.Collections.Generic;
using System.IO;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>One frame switch with an in-memory game on one side and a recording overlay on the other.</summary>
    internal sealed class Rig
    {
        public readonly FakeClock Clock = new FakeClock(5000);
        public readonly MemoryLog Log = new MemoryLog();
        public readonly FakePort Port = new FakePort();
        public readonly RecordingCarrier Carrier = new RecordingCarrier();
        public readonly FrameSwitch Switch;
        public readonly List<GameStage> Stages = new List<GameStage>();
        public readonly List<SwitchWarning> Warnings = new List<SwitchWarning>();
        public readonly int Me;

        public Rig(int me, int memberMask, BarrierMode mode)
        {
            Me = me;
            Switch = (FrameSwitch)L2Factory.CreateSwitch(Clock, Log);
            Switch.StageChanged += delegate(GameStage s) { Stages.Add(s); };
            Switch.Warning += delegate(SwitchWarning w) { Warnings.Add(w); };
            Switch.Attach(Port, Carrier);
            SwitchOptions options = new SwitchOptions();
            options.Barrier = mode;
            Switch.SetOptions(options);
            if (memberMask != 0) Switch.SetSlotTable(new SlotTable(me, memberMask));
            Switch.Hold();
        }

        /// <summary>Moves the clock in 1 ms steps, ticking after each.</summary>
        public void Advance(int ms)
        {
            for (int i = 0; i < ms; i++)
            {
                Clock.Advance(1);
                Switch.Tick();
            }
        }

        public int CountWarnings(SwitchWarningKind kind)
        {
            int n = 0;
            for (int i = 0; i < Warnings.Count; i++)
            {
                if (Warnings[i].Kind == kind) n++;
            }
            return n;
        }

        /// <summary>The three identities every frame must satisfy.</summary>
        public void CheckAccounting(string when)
        {
            SwitchTests.CheckAccounting(Switch, when);
        }

        public int ReplyType(byte[] frame)
        {
            int type;
            byte[] yiaddr;
            uint xid;
            if (!Frames.ReadDhcpReply(frame, out type, out yiaddr, out xid)) return -1;
            return type;
        }
    }

    internal static class SwitchTests
    {
        public static void Register(TestRunner r)
        {
            r.Add("barrier.states", BarrierStates);
            r.Add("switch.no_room_holds_everything", NoRoomHoldsEverything);
            r.Add("switch.address_held_until_release", AddressHeldUntilRelease);
            r.Add("switch.barrier_expires_after_20s", BarrierExpires);
            r.Add("switch.frames_mode", FramesMode);
            r.Add("switch.off_mode", OffMode);
            r.Add("switch.gateway_arp_answered_locally", GatewayArpLocal);
            r.Add("switch.forward_rules_and_duplicates", ForwardRulesAndDuplicates);
            r.Add("switch.linked_then_racing", LinkedThenRacing);
            r.Add("switch.warnings_once_per_session", WarningsOncePerSession);
            r.Add("switch.game_comes_and_goes", GameComesAndGoes);
            r.Add("switch.hold_again", HoldAgain);
            r.Add("switch.mode_change_answers_pending", ModeChangeAnswersPending);
            r.Add("switch.slot_table_changes", SlotTableChanges);
            r.Add("switch.handlers_that_throw", HandlersThatThrow);
            r.Add("switch.port_lines_and_log_hygiene", PortLinesAndLogHygiene);
            r.Add("switch.capture_file", CaptureFile);
            r.Add("switch.stats", Stats);
        }

        internal static void CheckAccounting(FrameSwitch sw, string when)
        {
            SwitchStats s = sw.GetStats();
            SwitchCounters c = sw.GetCounters();
            Check.Equal(c.FromGameTotal, s.FromGameForwarded + s.FromGameDropped + c.DhcpRequests + s.GatewayArpAnswers,
                when + ": every frame from the game is forwarded, dropped, or answered locally");
            Check.Equal(c.FromPeerTotal, s.FromPeerDelivered + s.FromPeerDropped,
                when + ": every frame from a peer is delivered or dropped");
            long byReason = 0;
            for (int i = 0; i < s.DroppedByReason.Length; i++) byReason += s.DroppedByReason[i];
            Check.Equal(s.FromGameDropped + s.FromPeerDropped, byReason, when + ": every drop has a reason");
            Check.Equal(s.DroppedByReason[(int)DropReason.TooBig], s.TooBig, when + ": TooBig counter");
        }

        // ------------------------------------------------------------------ the barrier on its own

        private static void BarrierStates()
        {
            StartBarrier b = new StartBarrier();
            List<BarrierChange> changes = new List<BarrierChange>();
            b.Changed = delegate(BarrierChange c) { changes.Add(c); };
            bool expired;
            byte[] request1 = new byte[] { 1 };
            byte[] request2 = new byte[] { 2 };

            Check.Equal(BarrierMode.HoldDhcp, b.Mode, "default mode");
            Check.False(b.IsHolding, "not holding until Hold()");
            Check.Equal(-1L, b.AskedAtMs, "nothing asked");

            b.Hold();
            Check.True(b.IsHolding && b.HoldsDhcp && b.HoldsGameFrames && !b.HoldsPeerFrames, "dhcp mode holds answers and game frames");
            Check.False(b.OnRequest(request1, 100, out expired), "request is remembered");
            Check.False(expired, "not expired");
            Check.Equal(100L, b.AskedAtMs, "asked at");
            Check.False(b.Answered, "not answered");
            Check.IsNull(b.TakeDue(200, out expired), "nothing due while holding");
            Check.False(b.OnRequest(request2, 300, out expired), "a repeat is remembered too");
            Check.Equal(100L, b.AskedAtMs, "asked-at stays at the first request");

            b.Release();
            Check.False(b.IsHolding, "released");
            byte[] due = b.TakeDue(400, out expired);
            Check.True(object.ReferenceEquals(request2, due), "the latest request comes due on release");
            Check.True(b.Answered && !expired && !b.Expired, "answered by release");
            Check.IsNull(b.TakeDue(401, out expired), "only once");
            Check.True(b.OnRequest(request1, 500, out expired), "after release: answer at once");

            // Expiry through TakeDue.
            b.Hold();
            Check.Equal(-1L, b.AskedAtMs, "a new hold starts clean");
            Check.False(b.Answered, "a new hold is unanswered");
            Check.False(b.OnRequest(request1, 1000, out expired), "held");
            Check.IsNull(b.TakeDue(1000 + Proto.BarrierMaxHoldMs - 1, out expired), "one millisecond early");
            due = b.TakeDue(1000 + Proto.BarrierMaxHoldMs, out expired);
            Check.NotNull(due, "due at the limit");
            Check.True(expired && b.Expired && !b.IsHolding && b.Answered, "expired, not holding, answered");

            // Expiry found by a request.
            b.Hold();
            Check.False(b.Expired, "Hold() clears expired");
            Check.False(b.OnRequest(request1, 50000, out expired), "held");
            Check.True(b.OnRequest(request2, 50000 + Proto.BarrierMaxHoldMs, out expired), "a request after the limit is answered");
            Check.True(expired && b.Expired && !b.IsHolding, "and marks the hold expired");
            Check.IsNull(b.TakeDue(90000, out expired), "nothing left over");

            // Hold() with an unanswered request keeps it.
            b.Hold();
            b.OnRequest(request1, 100000, out expired);
            b.Hold();
            Check.True(b.HasPendingRequest, "request kept across a second Hold()");
            Check.Equal(100000L, b.AskedAtMs, "asked-at kept");
            b.ForgetGame();
            Check.False(b.HasPendingRequest, "forgotten with the game");
            Check.Equal(-1L, b.AskedAtMs, "asked-at reset");
            Check.True(b.IsHolding, "the hold itself stays");

            // Mode "frames".
            b.Mode = BarrierMode.HoldFrames;
            Check.True(b.IsHolding && !b.HoldsDhcp && b.HoldsGameFrames && b.HoldsPeerFrames, "frames mode holds frames both ways, not answers");
            Check.True(b.OnRequest(request1, 200000, out expired), "frames mode answers at once");
            Check.IsNull(b.TakeDue(200000 + 10 * Proto.BarrierMaxHoldMs, out expired), "frames mode never expires");
            Check.False(expired || b.Expired, "no expiry");
            Check.True(b.IsHolding, "still holding");

            // Mode "off".
            b.Mode = BarrierMode.Off;
            Check.True(!b.HoldsDhcp && !b.HoldsGameFrames && !b.HoldsPeerFrames, "off holds nothing");

            // A mode change releases a remembered request.
            b.Mode = BarrierMode.HoldDhcp;
            b.Hold();
            b.OnRequest(request2, 300000, out expired);
            b.Mode = BarrierMode.Off;
            Check.True(object.ReferenceEquals(request2, b.TakeDue(300001, out expired)), "due after the mode stopped holding answers");

            Check.True(changes.Contains(BarrierChange.Held) && changes.Contains(BarrierChange.Released) && changes.Contains(BarrierChange.ModeChanged),
                "owner was told about every kind of change");
        }

        // ------------------------------------------------------------------ the switch

        private static void NoRoomHoldsEverything()
        {
            Rig rig = new Rig(0, 0, BarrierMode.HoldDhcp);
            Check.Equal(GameStage.NotRunning, rig.Switch.Stage, "no game yet");
            Check.IsNull(rig.Switch.SlotTable, "no table");
            rig.Port.AttachGame();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "game attached");

            rig.Port.GameSends(Frames.DhcpDiscover(0, 1));
            rig.Port.GameSends(Frames.ArpRequest(0, Frames.GatewayIp));
            rig.Port.GameSends(Frames.GameData(0, 1, 30, 1));
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 30, 1));
            rig.Switch.Release();
            rig.Advance(30000);

            Check.Equal(0L, rig.Port.DeliveredCount, "nothing is given to the game without a room (no DHCP answer either)");
            Check.Equal(0, rig.Carrier.Count, "nothing is sent without a room");
            SwitchStats s = rig.Switch.GetStats();
            Check.Equal(3L, s.FromGameDropped, "three frames from the game dropped");
            Check.Equal(1L, s.FromPeerDropped, "one frame from a peer dropped");
            Check.Equal(4L, s.DroppedByReason[(int)DropReason.Held], "all as Held");
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "still just booted");
            rig.CheckAccounting("no room");
        }

        private static void AddressHeldUntilRelease()
        {
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            Check.Equal(GameStage.NotRunning, rig.Switch.Stage, "before the game");
            Check.True(rig.Switch.Barrier.IsHolding, "holding");
            rig.Port.AttachGame();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "booted");

            long asked = rig.Clock.NowMs;
            rig.Port.GameSends(Frames.DhcpDiscover(0, 0xAAAA0001));
            Check.Equal(0L, rig.Port.DeliveredCount, "the answer is held");
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting");
            Check.Equal(asked, rig.Switch.Barrier.AskedAtMs, "asked at");
            Check.False(rig.Switch.Barrier.Answered, "not answered");
            Check.Equal(0L, rig.Switch.WaitingMs, "waiting 0 ms");
            rig.Advance(3200);
            Check.Equal(3200L, rig.Switch.WaitingMs, "waiting 3200 ms");

            // While holding in mode dhcp: the game's other frames are dropped, peers' frames are delivered.
            rig.Port.GameSends(Frames.GameData(0, 1, 30, 1));
            Check.Equal(0, rig.Carrier.Count, "game frame held");
            Check.Equal(1L, rig.Switch.GetStats().DroppedByReason[(int)DropReason.Held], "counted as Held");
            rig.Carrier.PeerSends(1, Frames.ArpRequest(1, Frames.Ip(0)));
            Check.Equal(1L, rig.Port.DeliveredCount, "a peer's frame is delivered while holding");
            rig.Port.ClearDelivered();

            // The game repeats its DISCOVER with the same number (all 26 repeats in the lab's recordings do); one answer is enough.
            rig.Port.GameSends(Frames.DhcpDiscover(0, 0xAAAA0001));
            Check.Equal(0, rig.Port.Delivered.Count, "still held");
            Check.Equal(asked, rig.Switch.Barrier.AskedAtMs, "asked-at unchanged by the repeat");

            rig.Switch.Release();
            Check.Equal(1, rig.Port.Delivered.Count, "exactly one answer on release");
            int type;
            byte[] yiaddr;
            uint xid;
            Check.True(Frames.ReadDhcpReply(rig.Port.Delivered[0], out type, out yiaddr, out xid), "answer parses");
            Check.Equal(2, type, "OFFER");
            Check.Equal(0xAAAA0001u, xid, "for this request");
            Check.BytesEqual(Frames.Ip(0), yiaddr, "slot 0's address");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching");
            Check.True(rig.Switch.Barrier.Answered && !rig.Switch.Barrier.IsHolding && !rig.Switch.Barrier.Expired, "barrier state after release");
            Check.Equal(0L, rig.Switch.WaitingMs, "no longer waiting");

            rig.Port.GameSends(Frames.DhcpRequest(0, 0xAAAA0003));
            Check.Equal(2, rig.Port.Delivered.Count, "REQUEST answered at once");
            Check.Equal(5, rig.ReplyType(rig.Port.Delivered[1]), "ACK");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "still searching");

            rig.Port.GameSends(Frames.GameData(0, 1, 30, 1));
            Check.Equal(1, rig.Carrier.Count, "frames flow after release");

            SwitchStats s = rig.Switch.GetStats();
            Check.Equal(2L, s.DhcpAnswers, "two answers");
            Check.Equal(3L, rig.Switch.GetCounters().DhcpRequests, "three requests");
            Check.Equal(0, rig.CountWarnings(SwitchWarningKind.BarrierExpired), "no expiry warning");
            rig.CheckAccounting("after release");

            GameStage[] expected = { GameStage.Booted, GameStage.AskedForAddress, GameStage.Searching };
            Check.Equal(expected.Length, rig.Stages.Count, "number of stage events");
            for (int i = 0; i < expected.Length; i++) Check.Equal(expected[i], rig.Stages[i], "stage event " + i);
        }

        private static void BarrierExpires()
        {
            Rig rig = new Rig(3, SlotTable.MaskOf(0, 3), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(3, 11));
            rig.Advance(Proto.BarrierMaxHoldMs - 1);
            Check.Equal(0L, rig.Port.DeliveredCount, "held for 19.999 s");
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting");
            rig.Advance(1);
            Check.Equal(1L, rig.Port.DeliveredCount, "answered at 20 s so the game never self-assigns");
            Check.Equal(2, rig.ReplyType(rig.Port.Delivered[0]), "OFFER");
            Check.True(rig.Switch.Barrier.Expired, "Expired");
            Check.False(rig.Switch.Barrier.IsHolding, "no longer holding");
            Check.True(rig.Switch.Barrier.Answered, "Answered");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching");
            Check.Equal(0, rig.CountWarnings(SwitchWarningKind.BarrierExpired), "nothing to tell until the game has taken it");
            rig.Port.GameSends(Frames.DhcpRequest(3, 12));
            Check.Equal(2L, rig.Port.DeliveredCount, "REQUEST answered at once after expiry");
            Check.Equal(5, rig.ReplyType(rig.Port.Delivered[1]), "ACK");
            Check.Equal(1, rig.CountWarnings(SwitchWarningKind.BarrierExpired), "one warning");
            rig.Advance(5000);
            Check.Equal(1, rig.CountWarnings(SwitchWarningKind.BarrierExpired), "still one warning");
            rig.Port.GameSends(Frames.GameData(3, 0, 20, 1));
            Check.Equal(0, rig.Carrier.Count, "only the address was let through: the game's frames wait for the start");

            // The start finds nothing left to answer; a new Hold() clears the flag.
            rig.Switch.Release();
            Check.Equal(2L, rig.Port.DeliveredCount, "nothing more to answer");
            Check.True(rig.Switch.Barrier.Expired, "it did run out");
            rig.Port.GameSends(Frames.GameData(3, 0, 20, 1));
            Check.Equal(1, rig.Carrier.Count, "frames flow after the start");
            rig.Switch.Hold();
            Check.False(rig.Switch.Barrier.Expired, "Hold() clears Expired");

            // No ticks at all: the expiry is still found when the game asks again.
            Rig quiet = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            quiet.Port.AttachGame();
            quiet.Port.GameSends(Frames.DhcpDiscover(1, 21));
            quiet.Clock.Advance(Proto.BarrierMaxHoldMs + 500);
            quiet.Port.GameSends(Frames.DhcpDiscover(1, 21));
            Check.Equal(1L, quiet.Port.DeliveredCount, "answered on the frame path");
            Check.True(quiet.Switch.Barrier.Expired, "expired");
            quiet.Port.GameSends(Frames.DhcpRequest(1, 22));
            Check.Equal(1, quiet.CountWarnings(SwitchWarningKind.BarrierExpired), "warned");
            Check.Equal(GameStage.Searching, quiet.Switch.Stage, "searching");
            quiet.CheckAccounting("quiet expiry");
            rig.CheckAccounting("expiry");
        }

        private static void FramesMode()
        {
            Rig rig = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldFrames);
            rig.Port.AttachGame();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "booted");
            rig.Port.GameSends(Frames.DhcpDiscover(1, 5));
            Check.Equal(1, rig.Port.Delivered.Count, "frames mode answers the address at once");
            Check.Equal(2, rig.ReplyType(rig.Port.Delivered[0]), "OFFER");
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting once answered");
            rig.Port.GameSends(Frames.DhcpRequest(1, 6));
            Check.Equal(2, rig.Port.Delivered.Count, "ACK at once");
            Check.True(rig.Switch.Barrier.Answered && rig.Switch.Barrier.IsHolding, "answered, still holding");

            rig.Port.GameSends(Frames.Ssdp(1, 1900, 150));
            rig.Port.GameSends(Frames.GameData(1, 0, 20, 1));
            Check.Equal(0, rig.Carrier.Count, "nothing forwarded while holding");
            rig.Carrier.PeerSends(0, Frames.Ssdp(0, 1900, 150));
            Check.Equal(2, rig.Port.Delivered.Count, "nothing delivered from peers while holding");
            SwitchStats s = rig.Switch.GetStats();
            Check.Equal(3L, s.DroppedByReason[(int)DropReason.Held], "three frames held");

            rig.Advance(3 * Proto.BarrierMaxHoldMs);
            Check.True(rig.Switch.Barrier.IsHolding && !rig.Switch.Barrier.Expired, "frames mode has no expiry");
            Check.Equal(0, rig.Warnings.Count, "no warnings");
            Check.True(rig.Switch.WaitingMs >= 3 * Proto.BarrierMaxHoldMs, "waiting time keeps counting");

            rig.Switch.Release();
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching after release");
            rig.Port.GameSends(Frames.Ssdp(1, 1900, 150));
            Check.Equal(1, rig.Carrier.Count, "forwarded after release");
            rig.Carrier.PeerSends(0, Frames.Ssdp(0, 1900, 150));
            Check.Equal(3, rig.Port.Delivered.Count, "delivered after release");
            rig.CheckAccounting("frames mode");
        }

        private static void OffMode()
        {
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
            rig.Port.AttachGame();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "booted");
            // Nothing is held, even before the game has an address.
            rig.Carrier.PeerSends(1, Frames.Ssdp(1, 1900, 150));
            Check.Equal(1L, rig.Port.DeliveredCount, "peer frame delivered");
            rig.Port.GameSends(Frames.DhcpDiscover(0, 5));
            Check.Equal(2L, rig.Port.DeliveredCount, "address answered at once");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching straight away");
            rig.Port.GameSends(Frames.Ssdp(0, 1900, 150));
            Check.Equal(1, rig.Carrier.Count, "forwarded at once");
            rig.Advance(2 * Proto.BarrierMaxHoldMs);
            Check.Equal(0, rig.Warnings.Count, "no expiry in off mode");
            rig.CheckAccounting("off mode");
        }

        private static void GatewayArpLocal()
        {
            Rig rig = new Rig(2, SlotTable.MaskOf(0, 2), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            // Even while the barrier holds (CONTRACTS.md 8.5 has no barrier condition for this answer).
            rig.Port.GameSends(Frames.ArpRequest(2, Frames.GatewayIp));
            Check.Equal(1, rig.Port.Delivered.Count, "answered to the game");
            byte[] reply = rig.Port.Delivered[0];
            Check.Equal(60, reply.Length, "padded to 60");
            Check.BytesEqual(Frames.GatewayMac, Bytes.Slice(reply, 6, 6), "from the gateway address");
            Check.BytesEqual(Frames.Mac(2), Bytes.Slice(reply, 0, 6), "to the game");
            Check.Equal(2, Frames.U16(reply, 20), "ARP reply");
            Check.Equal(0, rig.Carrier.Count, "nothing crossed the overlay");
            Check.Equal(1L, rig.Switch.GetStats().GatewayArpAnswers, "counted");

            rig.Switch.Release();
            rig.Port.GameSends(Frames.ArpRequest(2, Frames.GatewayIp));
            Check.Equal(2, rig.Port.Delivered.Count, "answered again");
            Check.Equal(0, rig.Carrier.Count, "still nothing crossed");

            // A peer asking for the gateway, or pretending to be it, gets nowhere.
            rig.Carrier.PeerSends(0, Frames.ArpRequest(0, Frames.GatewayIp));
            byte[] fake = L2Factory.CreateDhcpAnswerer().BuildGatewayArpReply(Frames.ArpRequest(2, Frames.GatewayIp));
            rig.Carrier.PeerSends(0, fake);
            Check.Equal(2, rig.Port.Delivered.Count, "nothing delivered");
            SwitchStats s = rig.Switch.GetStats();
            Check.Equal(1L, s.DroppedByReason[(int)DropReason.LocalOnly], "request for the gateway from a peer");
            Check.Equal(1L, s.DroppedByReason[(int)DropReason.WrongSourceMac], "gateway address from a peer");
            rig.CheckAccounting("gateway ARP");
        }

        private static void ForwardRulesAndDuplicates()
        {
            int members = SlotTable.MaskOf(0, 1, 4, 7);
            Rig rig = new Rig(4, members, BarrierMode.Off);
            rig.Port.AttachGame();
            int others = SlotTable.MaskOf(0, 1, 7);

            byte[] data = Frames.GameData(4, 7, 40, 1);
            rig.Port.GameSends(data);
            Check.Equal(1 << 7, rig.Carrier.Last.Mask, "unicast goes to the owner of the address");
            Check.True(rig.Carrier.Last.Duplicate, "unicast duplicate follows dup_send (on)");
            Check.True(object.ReferenceEquals(data, rig.Carrier.Last.Frame), "byte for byte");

            SwitchOptions noDup = new SwitchOptions();
            noDup.Barrier = BarrierMode.Off;
            noDup.Filter.DuplicateUnicast = false;
            rig.Switch.SetOptions(noDup);
            rig.Port.GameSends(Frames.GameData(4, 0, 40, 1));
            Check.Equal(1 << 0, rig.Carrier.Last.Mask, "unicast to the host");
            Check.False(rig.Carrier.Last.Duplicate, "unicast duplicate follows dup_send (off)");

            rig.Port.GameSends(Frames.ArpRequest(4, Frames.Ip(1)));
            Check.Equal(others, rig.Carrier.Last.Mask, "broadcast goes to all other members");
            Check.True(rig.Carrier.Last.Duplicate, "broadcast is always sent twice");
            rig.Port.GameSends(Frames.Ssdp(4, 1900, 200));
            Check.Equal(others, rig.Carrier.Last.Mask, "multicast goes to all other members");
            Check.True(rig.Carrier.Last.Duplicate, "multicast is always sent twice");
            rig.Port.GameSends(Frames.UdpBroadcast(4, Frames.SubnetBroadcastIp, 26512, 26512, 20));
            Check.True(rig.Carrier.Last.Duplicate, "IP broadcast is always sent twice");

            // The clamped SYN is what gets carried.
            byte[] syn = Frames.TcpSyn(4, 1, 40000, 1460, false);
            rig.Port.GameSends(syn);
            Check.False(object.ReferenceEquals(syn, rig.Carrier.Last.Frame), "rewritten frame carried");
            Check.Equal(1200, Frames.U16(rig.Carrier.Last.Frame, 56), "MSS clamped on the way out");
            byte[] peerSyn = Frames.TcpSyn(1, 4, 40000, 1460, true);
            rig.Carrier.PeerSends(1, peerSyn);
            Check.Equal(1200, Frames.U16(rig.Port.LastDelivered, 57), "MSS clamped on the way in");
            Check.True(Frames.TransportChecksumOk(rig.Port.LastDelivered), "checksum valid on the way in");

            // Strict ports arrive through SetOptions.
            SwitchOptions strict = new SwitchOptions();
            strict.Barrier = BarrierMode.Off;
            strict.Filter.StrictPorts = true;
            rig.Switch.SetOptions(strict);
            int before = rig.Carrier.Count;
            rig.Port.GameSends(Frames.UdpUnicast(4, 1, 5000, 5001, 10));
            Check.Equal(before, rig.Carrier.Count, "strict ports drop an unknown port");
            Check.Equal(1L, rig.Switch.GetStats().DroppedByReason[(int)DropReason.Port], "counted as Port");
            rig.Switch.SetOptions(null);
            Check.Equal(BarrierMode.HoldDhcp, rig.Switch.Barrier.Mode, "null options mean defaults");
            rig.CheckAccounting("forward rules");
        }

        private static void LinkedThenRacing()
        {
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(0, 1));
            rig.Switch.Release();
            rig.Port.GameSends(Frames.DhcpRequest(0, 2));
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching");

            // Discovery traffic alone is not a link.
            rig.Port.GameSends(Frames.Ssdp(0, 1900, 150));
            rig.Carrier.PeerSends(1, Frames.Ssdp(1, 1900, 150));
            rig.Carrier.PeerSends(1, Frames.TcpData(1, 0, 40000, 1900, 100));
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "discovery is not a link");

            rig.Port.GameSends(Frames.GameData(0, 1, 30, 1));
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "sent only");
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 30, 1));
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "sent and received game data");

            // "N systems connected, press START": 60 packets a second (first byte 1), but nobody has pressed START.
            for (int ms = 0; ms < 5000; ms++)
            {
                if (ms % 50 == 0) for (int k = 0; k < 3; k++) rig.Port.GameSends(Frames.GameData(0, 1, 36, 1));
                rig.Advance(1);
            }
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "the link screen is not racing");
            Check.Equal(60, rig.Switch.GetStats().GameDataPerSecond, "rate 60");

            // Menus and races (first byte 3), 10 a second for 5 s: linked, not racing.
            for (int ms = 0; ms < 5000; ms++)
            {
                if (ms % 100 == 0) rig.Port.GameSends(Frames.GameData(0, 1, 30, 3));
                rig.Advance(1);
            }
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "10 a second is not racing");
            Check.Equal(10, rig.Switch.GetStats().GameDataPerSecond, "rate 10");

            // 20 a second: racing after three full seconds.
            int racingAfterMs = -1;
            for (int ms = 0; ms < 6000; ms++)
            {
                if (ms % 50 == 0) rig.Port.GameSends(Frames.GameData(0, 1, 30, 3));
                rig.Advance(1);
                if (racingAfterMs < 0 && rig.Switch.Stage == GameStage.Racing) racingAfterMs = ms;
            }
            Check.Equal(GameStage.Racing, rig.Switch.Stage, "20 a second is racing");
            Check.True(racingAfterMs >= 2900 && racingAfterMs <= 4100, "racing after about 3 s (was " + racingAfterMs + " ms)");
            Check.Equal(20, rig.Switch.GetStats().GameDataPerSecond, "rate 20");

            // Silence: back to linked after three seconds under 5.
            int linkedAfterMs = -1;
            for (int ms = 0; ms < 6000; ms++)
            {
                rig.Advance(1);
                if (linkedAfterMs < 0 && rig.Switch.Stage == GameStage.Linked) linkedAfterMs = ms;
            }
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "back to linked");
            Check.True(linkedAfterMs >= 2900 && linkedAfterMs <= 4100, "after about 3 s (was " + linkedAfterMs + " ms)");
            Check.Equal(0, rig.Switch.GetStats().GameDataPerSecond, "rate 0");

            // The player leaves Online Race and comes back: a new address request, searching again.
            long answersBefore = rig.Switch.GetStats().DhcpAnswers;
            rig.Port.GameSends(Frames.DhcpDiscover(0, 9));
            Check.Equal(answersBefore + 1, rig.Switch.GetStats().DhcpAnswers, "answered at once");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching again");
            rig.Port.GameSends(Frames.GameData(0, 1, 30, 1));
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 30, 1));
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "linked again");

            // Back to the lobby.
            rig.Switch.Hold();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "Hold() falls back to booted");
            rig.Port.LoseGame("disconnect");
            Check.Equal(GameStage.NotRunning, rig.Switch.Stage, "game closed");

            GameStage[] expected = {
                GameStage.Booted, GameStage.AskedForAddress, GameStage.Searching, GameStage.Linked, GameStage.Racing,
                GameStage.Linked, GameStage.Searching, GameStage.Linked, GameStage.Booted, GameStage.NotRunning };
            Check.Equal(expected.Length, rig.Stages.Count, "number of stage events");
            for (int i = 0; i < expected.Length; i++) Check.Equal(expected[i], rig.Stages[i], "stage event " + i);
            rig.CheckAccounting("linked then racing");
        }

        private static void WarningsOncePerSession()
        {
            SlotTable table = new SlotTable(0, SlotTable.MaskOf(0, 1));
            Rig rig = new Rig(0, table.MemberMask, BarrierMode.Off);
            rig.Port.AttachGame();

            rig.Port.GameSends(Frames.GameData(0, 1, 1400, 1));
            rig.Port.GameSends(Frames.GameData(0, 1, 1400, 2));
            Check.Equal(1, rig.CountWarnings(SwitchWarningKind.FrameTooBig), "too big: once");
            Check.Equal(Texts.FrameTooBig, rig.Warnings[0].Text, "too big: the shared text");
            Check.Equal(2L, rig.Switch.GetStats().TooBig, "both counted");
            Check.True(rig.Switch.GetStats().LargestFrameFromGame >= 1442, "largest frame recorded");

            rig.Port.GameSends(Frames.GameData(5, 1, 20, 1));
            rig.Port.GameSends(Frames.GameData(5, 1, 20, 2));
            Check.Equal(1, rig.CountWarnings(SwitchWarningKind.WrongGameAddress), "wrong adapter address: once");

            byte[] selfAssigned = Frames.Udp(Frames.SsdpMac, Frames.Mac(0), new byte[] { 169, 254, 20, 30 }, Frames.SsdpIp, 1900, 1900, new byte[150]);
            rig.Port.GameSends(selfAssigned);
            rig.Port.GameSends(selfAssigned);
            Check.Equal(1, rig.CountWarnings(SwitchWarningKind.GameSelfAssigned), "self-assigned: once");

            // An ordinary wrong-source drop is not a self-assignment.
            int warnings = rig.Warnings.Count;
            rig.Port.GameSends(Frames.Udp(Frames.Mac(1), Frames.Mac(0), Frames.Ip(1), Frames.Ip(1), 26512, 26512, new byte[10]));
            Check.Equal(warnings, rig.Warnings.Count, "no warning for a plain wrong source IP");

            // A new room: each can be given once more. The ARP probe for a 169.254 address is the earliest sign.
            rig.Switch.SetSlotTable(null);
            rig.Switch.SetSlotTable(table);
            rig.Port.GameSends(Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(0), Frames.Mac(0), Frames.ZeroIp, Frames.ZeroMac, new byte[] { 169, 254, 20, 30 }));
            Check.Equal(2, rig.CountWarnings(SwitchWarningKind.GameSelfAssigned), "self-assigned again in a new room (from the ARP probe)");
            rig.Port.GameSends(Frames.GameData(0, 1, 1400, 3));
            Check.Equal(2, rig.CountWarnings(SwitchWarningKind.FrameTooBig), "too big again in a new room");

            // A restarted game may be told again about its address.
            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.GameData(5, 1, 20, 3));
            Check.Equal(2, rig.CountWarnings(SwitchWarningKind.WrongGameAddress), "wrong address again after the game restarted");

            for (int i = 0; i < rig.Warnings.Count; i++)
            {
                string text = rig.Warnings[i].Text;
                Check.True(!string.IsNullOrEmpty(text), "warning has text");
                Check.False(text.Contains("10.77") || text.Contains("169.254") || text.Contains("00:09") || text.Contains("127.0"), "no addresses in: " + text);
            }

            // Too-big frames from a peer are dropped and counted, without a warning to the player.
            int tooBigWarnings = rig.CountWarnings(SwitchWarningKind.FrameTooBig);
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 1400, 1));
            Check.Equal(tooBigWarnings, rig.CountWarnings(SwitchWarningKind.FrameTooBig), "no warning for a peer's oversized frame");
            rig.CheckAccounting("warnings");
        }

        private static void GameComesAndGoes()
        {
            Rig rig = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            // No game: a peer's frame has nobody to go to.
            rig.Carrier.PeerSends(0, Frames.Ssdp(0, 1900, 150));
            SwitchStats s = rig.Switch.GetStats();
            Check.Equal(1L, s.FromPeerDropped, "dropped without a game");
            Check.Equal(1L, s.DroppedByReason[(int)DropReason.Held], "as Held");

            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(1, 1));
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting");
            rig.Port.LoseGame("silent");
            Check.Equal(GameStage.NotRunning, rig.Switch.Stage, "game gone");
            Check.Equal(-1L, rig.Switch.Barrier.AskedAtMs, "its request is forgotten");
            Check.Equal(0L, rig.Switch.WaitingMs, "not waiting");

            rig.Port.AttachGame();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "a new game starts at booted");
            rig.Switch.Release();
            Check.Equal(0L, rig.Port.DeliveredCount, "no stale answer for the old game");
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "released but the new game has not asked");
            rig.Port.GameSends(Frames.DhcpDiscover(1, 2));
            Check.Equal(1L, rig.Port.DeliveredCount, "the new game is answered at once");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching");

            // Missed events are caught by Tick().
            rig.Port.DetachSilently();
            rig.Advance(1);
            Check.Equal(GameStage.NotRunning, rig.Switch.Stage, "Tick notices the game has gone");
            rig.Port.AttachSilently();
            rig.Advance(1);
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "Tick notices the game is back");

            // Attach() to a port that already has a game.
            FakePort busy = new FakePort();
            busy.AttachSilently();
            FrameSwitch late = (FrameSwitch)L2Factory.CreateSwitch(rig.Clock, rig.Log);
            late.Attach(busy, new RecordingCarrier());
            Check.Equal(GameStage.Booted, late.Stage, "a switch attached late sees the game");
            late.Dispose();
            late.Dispose();
            busy.GameSends(Frames.DhcpDiscover(0, 1));
            Check.Equal(0L, late.GetCounters().FromGameTotal, "a disposed switch no longer listens");
            rig.CheckAccounting("game comes and goes");
        }

        private static void HoldAgain()
        {
            // 1. Hold() while the game is waiting for an answer that was never given: it stays waiting.
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            long asked = rig.Clock.NowMs;
            rig.Port.GameSends(Frames.DhcpDiscover(0, 1));
            rig.Advance(4000);
            rig.Switch.Hold();
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "still waiting: its request was never answered");
            Check.Equal(asked, rig.Switch.Barrier.AskedAtMs, "asked-at kept, so the 20 s limit still protects the game");
            Check.Equal(4000L, rig.Switch.WaitingMs, "waiting time carries on");
            rig.Switch.Release();
            Check.Equal(1L, rig.Port.DeliveredCount, "answered on release");
            rig.Port.GameSends(Frames.DhcpRequest(0, 2));
            rig.Port.GameSends(Frames.GameData(0, 1, 20, 1));
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 20, 1));
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "linked");

            // 2. Back to the lobby: Hold() on a linked game.
            int sentBefore = rig.Carrier.Count;
            rig.Switch.Hold();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "booted after Hold()");
            Check.True(rig.Switch.Barrier.IsHolding && !rig.Switch.Barrier.Answered, "holding, unanswered");
            Check.Equal(-1L, rig.Switch.Barrier.AskedAtMs, "asked-at reset");
            rig.Port.GameSends(Frames.GameData(0, 1, 20, 2));
            Check.Equal(sentBefore, rig.Carrier.Count, "the game's frames are held again");
            long deliveredBefore = rig.Port.DeliveredCount;
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 20, 2));
            Check.Equal(deliveredBefore + 1, rig.Port.DeliveredCount, "mode dhcp still delivers peers' frames");
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "no link while holding");

            // 3. The player chooses Online Race again: a fresh request, held, then released.
            rig.Port.GameSends(Frames.DhcpDiscover(0, 3));
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting again");
            rig.Switch.Release();
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching again");

            // 4. A game that kept its address and simply carries on after a release is seen as linked.
            rig.Switch.Hold();
            rig.Switch.Release();
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "released, nothing asked in this hold");
            rig.Port.GameSends(Frames.GameData(0, 1, 20, 3));
            rig.Carrier.PeerSends(1, Frames.GameData(1, 0, 20, 3));
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "game data both ways means linked");
            rig.CheckAccounting("hold again");
        }

        private static void ModeChangeAnswersPending()
        {
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(0, 1));
            Check.Equal(0L, rig.Port.DeliveredCount, "held");
            SwitchOptions off = new SwitchOptions();
            off.Barrier = BarrierMode.Off;
            rig.Switch.SetOptions(off);
            Check.Equal(1L, rig.Port.DeliveredCount, "answered when the room switched the barrier off");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching");

            // Through the barrier object directly.
            Rig second = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            second.Port.AttachGame();
            second.Port.GameSends(Frames.DhcpDiscover(0, 1));
            second.Switch.Barrier.Mode = BarrierMode.HoldFrames;
            Check.Equal(1L, second.Port.DeliveredCount, "answered when the mode became 'frames'");
            Check.Equal(GameStage.AskedForAddress, second.Switch.Stage, "waiting (frames mode, answered)");
            second.Switch.Barrier.Release();
            Check.Equal(GameStage.Searching, second.Switch.Stage, "Release() on the barrier object works like the switch's");
            second.Switch.Barrier.Hold();
            Check.Equal(GameStage.Booted, second.Switch.Stage, "Hold() on the barrier object too");

            // Same options again: nothing happens.
            Rig third = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            third.Port.AttachGame();
            third.Port.GameSends(Frames.DhcpDiscover(0, 1));
            third.Switch.SetOptions(new SwitchOptions());
            third.Switch.SetOptions(new SwitchOptions());
            Check.Equal(0L, third.Port.DeliveredCount, "repeating the same settings does not release anything");
            Check.Equal(GameStage.AskedForAddress, third.Switch.Stage, "still waiting");
        }

        private static void SlotTableChanges()
        {
            Rig rig = new Rig(2, SlotTable.MaskOf(0, 2, 5), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            rig.Switch.Release();
            rig.Port.GameSends(Frames.DhcpDiscover(2, 1));
            rig.Port.GameSends(Frames.GameData(2, 5, 20, 1));
            Check.Equal(1 << 5, rig.Carrier.Last.Mask, "to slot 5");

            // Every snapshot brings a new table object; nothing about the game changes.
            rig.Switch.SetSlotTable(new SlotTable(2, SlotTable.MaskOf(0, 2, 5)));
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "same membership: stage unchanged");

            // Slot 5 left.
            rig.Switch.SetSlotTable(new SlotTable(2, SlotTable.MaskOf(0, 2)));
            int before = rig.Carrier.Count;
            rig.Port.GameSends(Frames.GameData(2, 5, 20, 2));
            Check.Equal(before, rig.Carrier.Count, "a member who left gets nothing");
            Check.Equal(1L, rig.Switch.GetStats().DroppedByReason[(int)DropReason.WrongDestination], "counted");
            rig.Carrier.PeerSends(5, Frames.GameData(5, 2, 20, 2));
            Check.Equal(1L, rig.Switch.GetStats().DroppedByReason[(int)DropReason.WrongSourceMac], "and nothing is taken from them");
            rig.Port.GameSends(Frames.ArpRequest(2, Frames.Ip(0)));
            Check.Equal(1 << 0, rig.Carrier.Last.Mask, "broadcast now reaches only slot 0");

            // Leaving the room while waiting forgets the request.
            Rig waiting = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            waiting.Port.AttachGame();
            waiting.Port.GameSends(Frames.DhcpDiscover(1, 1));
            waiting.Switch.SetSlotTable(null);
            Check.Equal(GameStage.Booted, waiting.Switch.Stage, "out of the room");
            waiting.Switch.Release();
            waiting.Advance(30000);
            Check.Equal(0L, waiting.Port.DeliveredCount, "no answer outside a room");
            Check.Equal(0, waiting.Warnings.Count, "and no expiry warning");

            // A different seat in the next room: the answer is for the new seat.
            waiting.Switch.SetSlotTable(new SlotTable(6, SlotTable.MaskOf(0, 6)));
            waiting.Switch.Hold();
            waiting.Port.GameSends(Frames.DhcpDiscover(6, 2));
            waiting.Switch.Release();
            int type;
            byte[] yiaddr;
            uint xid;
            Check.True(Frames.ReadDhcpReply(waiting.Port.LastDelivered, out type, out yiaddr, out xid), "answer");
            Check.BytesEqual(Frames.Ip(6), yiaddr, "address of the new seat");
            // A request from the wrong console for this seat is not answered.
            long delivered = waiting.Port.DeliveredCount;
            waiting.Port.GameSends(Frames.DhcpDiscover(1, 3));
            Check.Equal(delivered, waiting.Port.DeliveredCount, "the old seat's console is not answered");
            rig.CheckAccounting("slot table changes");
            waiting.CheckAccounting("seat changes");
        }

        private static void HandlersThatThrow()
        {
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
            int calls = 0;
            rig.Switch.StageChanged += delegate(GameStage s)
            {
                calls++;
                throw new InvalidOperationException("handler bug");
            };
            rig.Switch.Warning += delegate(SwitchWarning w) { throw new InvalidOperationException("handler bug"); };

            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(0, 1));
            rig.Port.GameSends(Frames.GameData(0, 1, 1400, 1));
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "the switch carries on");
            Check.True(calls >= 2, "handler was called");
            Check.True(rig.Switch.GetCounters().HandlerFaults >= 3, "faults counted");
            Check.True(rig.Stages.Count >= 2, "earlier handlers still got their events");

            // A handler that calls back into the switch.
            Rig reentrant = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            List<GameStage> seen = new List<GameStage>();
            reentrant.Switch.StageChanged += delegate(GameStage s)
            {
                seen.Add(s);
                reentrant.Switch.GetStats();
                if (s == GameStage.AskedForAddress) reentrant.Switch.Release();
            };
            reentrant.Port.AttachGame();
            reentrant.Port.GameSends(Frames.DhcpDiscover(0, 1));
            Check.Equal(GameStage.Searching, reentrant.Switch.Stage, "released from inside the handler");
            GameStage[] expected = { GameStage.Booted, GameStage.AskedForAddress, GameStage.Searching };
            Check.Equal(expected.Length, seen.Count, "events from a re-entrant handler");
            for (int i = 0; i < expected.Length; i++) Check.Equal(expected[i], seen[i], "in order, event " + i);

            // An overlay that throws.
            rig.Carrier.Throw = true;
            long droppedBefore = rig.Switch.GetStats().FromGameDropped;
            rig.Port.GameSends(Frames.GameData(0, 1, 20, 1));
            Check.Equal(droppedBefore + 1, rig.Switch.GetStats().FromGameDropped, "a failed send is a counted drop, not a crash");
            rig.Carrier.Throw = false;
            rig.Port.GameSends(Frames.GameData(0, 1, 20, 1));
            Check.Equal(1, rig.Carrier.Count, "and the next frame goes out");
            rig.CheckAccounting("handlers that throw");
        }

        private static void PortLinesAndLogHygiene()
        {
            Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(0, 1));
            for (int i = 0; i < 5; i++) rig.Port.GameSends(Frames.GameData(0, 1, 20, i));
            rig.Port.GameSends(Frames.Ssdp(0, 1900, 150));
            rig.Port.GameSends(Frames.UdpUnicast(0, 1, 5000, 5001, 10));
            rig.Port.GameSends(Frames.TcpData(0, 1, 40000, 1900, 10));
            rig.Port.GameSends(new byte[5]);
            rig.Port.GameSends(new byte[5]);
            rig.Port.GameSends(Frames.GameData(0, 4, 20, 1));
            rig.Carrier.PeerSends(1, Frames.DhcpDiscover(1, 1));
            rig.Port.GameSends(Frames.Udp(Frames.SsdpMac, Frames.Mac(0), new byte[] { 169, 254, 1, 2 }, Frames.SsdpIp, 1900, 1900, new byte[150]));

            string[] lines = rig.Log.Snapshot();
            int udpGame = 0;
            int unknownPort = 0;
            int tooShort = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("New game port seen: UDP 26512 to 26512.")) udpGame++;
                if (lines[i].Contains("New game port seen: UDP 5000 to 5001") && lines[i].Contains("strict")) unknownPort++;
                if (lines[i].Contains("Dropped a frame from the game: too short")) tooShort++;
            }
            Check.Equal(1, udpGame, "a port pair is logged once, not per frame");
            Check.Equal(1, unknownPort, "an unlisted port pair is pointed out");
            Check.Equal(1, tooShort, "the first drop of a kind is logged once");
            Check.True(rig.Log.Contains("New game port seen: UDP 1900 to 1900."), "discovery port logged");
            Check.True(rig.Log.Contains("New game port seen: TCP 40000 to 1900."), "TCP port logged");
            Check.True(rig.Log.Contains("Dropped a frame from another player"), "peer drop logged");
            Check.True(rig.Log.Contains("online|l2|Player 1's game: Looking for the others."), "stage in online.log wording");

            // The summary at the end of the room, with counts.
            rig.Switch.SetSlotTable(null);
            Check.True(rig.Log.Contains("Dropped 2 frames: too short."), "summary line with a count");
            Check.True(rig.Log.Contains("Frames from the game:"), "totals line");

            // Strict ports: no port lines.
            Rig strict = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
            SwitchOptions o = new SwitchOptions();
            o.Barrier = BarrierMode.Off;
            o.Filter.StrictPorts = true;
            strict.Switch.SetOptions(o);
            strict.Port.AttachGame();
            strict.Port.GameSends(Frames.GameData(0, 1, 20, 1));
            Check.False(strict.Log.Contains("New game port seen"), "no port lines in strict mode");

            // The cap: thousands of different ports do not flood the log.
            Rig flood = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
            flood.Port.AttachGame();
            for (int p = 0; p < 3000; p++) flood.Port.GameSends(Frames.TcpData(0, 1, 20000 + p, 1900, 4));
            for (int p = 0; p < 3000; p++) flood.Port.GameSends(Frames.UdpUnicast(0, 1, 20000 + p, 7, 4));
            int portLines = 0;
            string[] floodLines = flood.Log.Snapshot();
            for (int i = 0; i < floodLines.Length; i++)
            {
                if (floodLines[i].Contains("New game port seen")) portLines++;
            }
            Check.Equal(128, portLines, "port lines are capped: 64 listed and 64 unlisted");

            // Nothing that looks like an address in any log line.
            List<string> all = new List<string>();
            all.AddRange(lines);
            all.AddRange(rig.Log.Snapshot());
            all.AddRange(floodLines);
            for (int i = 0; i < all.Count; i++)
            {
                string line = all[i];
                Check.False(line.Contains("10.77.") || line.Contains("169.254") || line.Contains("127.0.") || line.Contains("00:09:bf") || line.Contains("239.255"),
                    "no address in log line: " + line);
            }
        }

        private static void CaptureFile()
        {
            string path = Path.Combine(Path.GetTempPath(), "ddo-l2-selftest-" + Guid.NewGuid().ToString("N") + ".pcap");
            try
            {
                Rig rig = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
                rig.Port.AttachGame();
                rig.Switch.SetCaptureFile(path);
                List<byte[]> expected = new List<byte[]>();
                byte[] a = Frames.DhcpDiscover(0, 1);
                byte[] b = Frames.GameData(0, 1, 100, 1);
                byte[] c = new byte[] { 1, 2, 3 };                       // dropped: still captured (before filtering)
                byte[] d = Frames.GameData(1, 0, 60, 2);
                byte[] e = Frames.DhcpDiscover(1, 2);                    // dropped from a peer: still captured
                rig.Port.GameSends(a); expected.Add(a);
                rig.Port.GameSends(b); expected.Add(b);
                rig.Clock.Advance(1500);
                rig.Port.GameSends(c); expected.Add(c);
                rig.Carrier.PeerSends(1, d); expected.Add(d);
                rig.Carrier.PeerSends(1, e); expected.Add(e);
                rig.Advance(1200);
                // After a Tick the data is on disk even though the capture is still running.
                Check.True(new FileInfo(path).Length > 24, "flushed while running");
                rig.Switch.SetCaptureFile(null);
                rig.Port.GameSends(Frames.GameData(0, 1, 10, 3));       // after the capture stopped

                byte[] file = File.ReadAllBytes(path);
                byte[] header = { 0xD4, 0xC3, 0xB2, 0xA1, 2, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0, 0, 1, 0, 0, 0 };
                Check.BytesEqual(header, Bytes.Slice(file, 0, 24), "pcap global header (little-endian, v2.4, Ethernet)");
                int o = 24;
                uint firstSeconds = 0;
                for (int i = 0; i < expected.Count; i++)
                {
                    Check.True(o + 16 <= file.Length, "record " + i + " header present");
                    uint seconds = BitConverter.ToUInt32(file, o);
                    uint micros = BitConverter.ToUInt32(file, o + 4);
                    uint included = BitConverter.ToUInt32(file, o + 8);
                    uint original = BitConverter.ToUInt32(file, o + 12);
                    if (i == 0) firstSeconds = seconds;
                    Check.True(micros < 1000000, "microseconds in range");
                    Check.True(seconds >= firstSeconds, "time does not go back");
                    Check.Equal((uint)expected[i].Length, included, "record " + i + " captured length");
                    Check.Equal((uint)expected[i].Length, original, "record " + i + " original length");
                    Check.BytesEqual(expected[i], Bytes.Slice(file, o + 16, (int)included), "record " + i + " bytes");
                    o += 16 + (int)included;
                }
                Check.Equal(file.Length, o, "nothing after the last record");
                // 2027-01-01 from the fake clock.
                Check.True(firstSeconds > 1798000000u && firstSeconds < 1799000000u, "timestamp comes from the clock (was " + firstSeconds + ")");

                // A path that cannot be created: no exception, capture simply off.
                rig.Switch.SetCaptureFile(Path.Combine(path, "no", "such", "folder.pcap"));
                rig.Port.GameSends(Frames.GameData(0, 1, 10, 4));
                Check.True(rig.Log.Contains("Could not start the frame capture"), "failure is logged");
                rig.Switch.SetCaptureFile(null);
                rig.Switch.SetCaptureFile("");

                // The size limit.
                string small = path + ".small";
                PcapWriter writer = new PcapWriter(small, 24 + 2 * (16 + 100));
                writer.Write(rig.Clock.UtcNow, new byte[100]);
                writer.Write(rig.Clock.UtcNow, new byte[100]);
                Check.False(writer.Full, "two frames fit");
                writer.Write(rig.Clock.UtcNow, new byte[100]);
                Check.True(writer.Full && !writer.IsOpen, "the third closes the file");
                writer.Write(rig.Clock.UtcNow, new byte[100]);
                writer.Flush();
                writer.Dispose();
                Check.Equal(2L, writer.FramesWritten, "two frames written");
                Check.Equal((long)(24 + 2 * 116), new FileInfo(small).Length, "file size at the limit");
                File.Delete(small);

                // Dispose closes a running capture.
                Rig disposed = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.Off);
                disposed.Switch.SetCaptureFile(small);
                disposed.Port.AttachGame();
                disposed.Port.GameSends(a);
                disposed.Switch.Dispose();
                Check.Equal((long)(24 + 16 + a.Length), new FileInfo(small).Length, "closed and complete after Dispose");
                File.Delete(small);
            }
            finally
            {
                try { File.Delete(path); } catch (Exception) { }
                try { File.Delete(path + ".small"); } catch (Exception) { }
            }
        }

        private static void Stats()
        {
            Rig rig = new Rig(2, SlotTable.MaskOf(0, 2, 3), BarrierMode.Off);
            SwitchStats s = rig.Switch.GetStats();
            for (int i = 0; i < 8; i++) Check.Equal(-1L, s.LastFrameFromSlotMs[i], "no frames yet from slot " + i);
            Check.Equal(16, s.DroppedByReason.Length, "reason array size");

            rig.Port.AttachGame();
            rig.Clock.Advance(100);
            long t1 = rig.Clock.NowMs;
            rig.Port.GameSends(Frames.GameData(2, 3, 200, 1));
            rig.Clock.Advance(100);
            long t2 = rig.Clock.NowMs;
            rig.Carrier.PeerSends(3, Frames.GameData(3, 2, 50, 1));
            rig.Clock.Advance(100);
            rig.Carrier.PeerSends(0, Frames.GameData(0, 3, 50, 1));      // not for me: dropped, does not count as heard

            s = rig.Switch.GetStats();
            Check.Equal(t1, s.LastFrameFromSlotMs[2], "my own game");
            Check.Equal(t2, s.LastFrameFromSlotMs[3], "slot 3");
            Check.Equal(-1L, s.LastFrameFromSlotMs[0], "slot 0 sent nothing acceptable");
            Check.Equal(242, s.LargestFrameFromGame, "largest frame");
            Check.Equal(1L, s.FromGameForwarded, "forwarded");
            Check.Equal(1L, s.FromPeerDelivered, "delivered");
            Check.Equal(1L, s.FromPeerDropped, "dropped");

            // The returned object is a copy.
            s.DroppedByReason[5] = 999;
            s.LastFrameFromSlotMs[2] = 12345;
            SwitchStats again = rig.Switch.GetStats();
            Check.Equal(1L, again.DroppedByReason[5], "stats are a copy");
            Check.Equal(t1, again.LastFrameFromSlotMs[2], "stats are a copy");

            // A long gap between ticks does not confuse the rate.
            for (int i = 0; i < 30; i++) rig.Port.GameSends(Frames.GameData(2, 3, 20, i));
            rig.Clock.Advance(1000);
            rig.Switch.Tick();
            rig.Clock.Advance(1);
            rig.Switch.Tick();
            rig.Clock.Advance(60000);
            rig.Switch.Tick();
            Check.Equal(0, rig.Switch.GetStats().GameDataPerSecond, "silence after a long gap");
            rig.CheckAccounting("stats");
        }
    }
}
