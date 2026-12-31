using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// Players who choose Online Race long before the others. The game waits only half a minute for an address, so
    /// after 20 seconds it gets one and searches by itself for three minutes. Until the start it must not meet
    /// anybody; at the start everybody must find it, although it stopped announcing itself long ago; and once it
    /// has left, or is about to give up, it must not count as ready.
    /// </summary>
    internal static class EarlyTests
    {
        public static void Register(TestRunner r)
        {
            r.Add("early: nothing crosses before the start, and then the others are told", QuietUntilTheStart);
            r.Add("early: a player who leaves Online Race is not ready", LeavingIsNoticed);
            r.Add("early: the next visit is held like the first", NextVisitIsHeld);
            r.Add("early: a player who backs out while waiting for the address", BacksOutWhileWaiting);
            r.Add("early: ready only while the game can still wait", ReadyWhileItCanWait);
            r.Add("early: a game started again in the lobby is held", RestartedGameIsHeld);
            r.Add("early: leaving during a session", LeavingASession);
            r.Add("early: games find each other at the start and not before", FindEachOther);
        }

        /// <summary>A game that has asked for its address and was let through because nobody pressed START RACE.</summary>
        private static Rig EarlyRig(int me, int mask, BarrierMode mode)
        {
            Rig rig = new Rig(me, mask, mode);
            rig.Port.AttachGame();
            rig.Port.GameSends(Frames.DhcpDiscover(me, 100));
            rig.Advance(Proto.BarrierMaxHoldMs);
            rig.Port.GameSends(Frames.DhcpRequest(me, 101));
            Check.Equal(2L, rig.Port.DeliveredCount, "the game has its address");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "it is searching, which counts as ready");
            return rig;
        }

        private static void Announce(Rig rig)
        {
            for (int round = 0; round < 3; round++)
            {
                for (int kind = 0; kind < 3; kind++) rig.Port.GameSends(Frames.Notify(rig.Me, kind, true));
                rig.Port.GameSends(Frames.Search(rig.Me));
            }
        }

        private static void Leave(Rig rig, bool goodbye, bool release, uint xid)
        {
            for (int k = 0; goodbye && k < 9; k++) rig.Port.GameSends(Frames.Notify(rig.Me, k % 3, false));
            if (release) rig.Port.GameSends(Frames.DhcpRelease(rig.Me, xid));
        }

        private static void CheckOsd(Rig rig, int count, string when)
        {
            Check.Equal(count, rig.Port.OsdTexts.Count, when + ": lines on the game's screen");
            for (int i = 0; i < count; i++)
            {
                string t = rig.Port.OsdTexts[i];
                Check.True(t.Length > 0 && t.Length <= DolphinPort.MaxOsdChars && DolphinPort.CleanOsdText(t) == t, "fits on the screen: " + t);
            }
        }

        private static void QuietUntilTheStart()
        {
            int mask = SlotTable.MaskOf(0, 2, 5);
            Rig rig = EarlyRig(2, mask, BarrierMode.HoldDhcp);
            CheckOsd(rig, 1, "let through early");
            Announce(rig);
            rig.Port.GameSends(Frames.GameData(2, 0, 30, 1));
            Check.Equal(0, rig.Carrier.Count, "nothing leaves this PC before the start");
            Check.Equal(13L, rig.Switch.GetStats().DroppedByReason[(int)DropReason.Held], "all of it held");
            rig.Advance(30000);
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "still ready");
            Check.Equal(0, rig.Carrier.Count, "still quiet");

            rig.Switch.Release();
            Check.Equal(3, rig.Carrier.Count, "at the start the others hear each of its announcements once");
            HashSet<string> told = new HashSet<string>();
            for (int i = 0; i < rig.Carrier.Count; i++)
            {
                RecordingCarrier.Sent sent = rig.Carrier.Sends[i];
                Check.Equal(mask & ~(1 << 2), sent.Mask, "to everybody else");
                Check.True(sent.Duplicate, "twice, against loss");
                told.Add(Bytes.ToHex(sent.Frame));
            }
            for (int kind = 0; kind < 3; kind++) Check.True(told.Contains(Bytes.ToHex(Frames.Notify(2, kind, true))), "announcement " + kind + " unchanged");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "searching");
            Check.Equal(2L, rig.Port.DeliveredCount, "nothing more to answer");

            rig.Advance(3000);
            Check.True(rig.Carrier.Count >= 6 && rig.Carrier.Count % 3 == 0, "said again, in case it was lost: " + rig.Carrier.Count);
            rig.Advance(60000);
            int all = rig.Carrier.Count;
            Check.True(all <= 21, "but not for ever: " + all);
            rig.Advance(20000);
            Check.Equal(all, rig.Carrier.Count, "it has stopped");

            rig.Port.GameSends(Frames.GameData(2, 0, 30, 1));
            Check.Equal(all + 1, rig.Carrier.Count, "its own frames flow");
            rig.CheckAccounting("early");

            // A game that was held all the time has announced nothing yet: there is nothing to repeat.
            Rig held = new Rig(2, mask, BarrierMode.HoldDhcp);
            held.Port.AttachGame();
            held.Port.GameSends(Frames.DhcpDiscover(2, 100));
            held.Advance(5000);
            held.Switch.Release();
            held.Port.GameSends(Frames.DhcpRequest(2, 101));
            held.Advance(9500);
            Check.Equal(0, held.Carrier.Count, "quiet until the game speaks");
            Announce(held);
            Check.Equal(12, held.Carrier.Count, "its announcements go out as it makes them");
            held.Advance(30000);
            Check.Equal(12, held.Carrier.Count, "and are not repeated");
            CheckOsd(held, 0, "an ordinary start");

            // Mode "frames" gives the address at once and holds the search: the same silence, the same cure.
            Rig frames = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldFrames);
            frames.Port.AttachGame();
            frames.Port.GameSends(Frames.DhcpDiscover(1, 7));
            Announce(frames);
            frames.Advance(40000);
            Check.Equal(0, frames.Carrier.Count, "held");
            frames.Switch.Release();
            Check.Equal(3, frames.Carrier.Count, "announced at the start");
            frames.CheckAccounting("frames mode");
        }

        private static void LeavingIsNoticed()
        {
            for (int how = 0; how < 3; how++)
            {
                string way = how == 0 ? "goodbye and release" : how == 1 ? "release only" : "goodbye only";
                Rig rig = EarlyRig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
                Announce(rig);
                Leave(rig, how != 1, how != 2, 102);
                Check.Equal(GameStage.Booted, rig.Switch.Stage, way + ": back in the menus, not ready");
                Check.True(rig.Switch.Barrier.IsHolding && !rig.Switch.Barrier.Expired && !rig.Switch.Barrier.Answered, way + ": the hold is set again");
                Check.Equal(-1L, rig.Switch.Barrier.AskedAtMs, way + ": nothing asked");
                Check.Equal(2L, rig.Port.DeliveredCount, way + ": no answer to that");

                // The start comes while the player is in the menus: their old announcements must not go out.
                rig.Switch.Release();
                rig.Advance(5000);
                Check.Equal(0, rig.Carrier.Count, way + ": nobody is told of a game that has left");
                Check.Equal(GameStage.Booted, rig.Switch.Stage, way + ": still not there");
                rig.Port.GameSends(Frames.DhcpDiscover(1, 103));
                Check.Equal(3L, rig.Port.DeliveredCount, way + ": after the start a new visit is answered at once");
                Check.Equal(GameStage.Searching, rig.Switch.Stage, way + ": searching");
                rig.CheckAccounting(way);
            }

            // Waiting for the address and leaving again.
            Rig waiting = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            waiting.Port.AttachGame();
            waiting.Port.GameSends(Frames.DhcpDiscover(1, 1));
            Check.Equal(GameStage.AskedForAddress, waiting.Switch.Stage, "waiting");
            waiting.Port.GameSends(Frames.DhcpRelease(1, 2));
            Check.Equal(GameStage.Booted, waiting.Switch.Stage, "gone");
            waiting.Advance(30000);
            Check.Equal(0L, waiting.Port.DeliveredCount, "the old question is not answered");
            Check.Equal(0, waiting.CountWarnings(SwitchWarningKind.BarrierExpired), "and nothing ran out");

            // What does not mean leaving.
            Rig stays = EarlyRig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            stays.Port.GameSends(Frames.Notify(1, 0, true));
            stays.Port.GameSends(Frames.Search(1));
            stays.Port.GameSends(Frames.DhcpRelease(0, 102));                       // another console's
            stays.Port.GameSends(Frames.Notify(0, 0, false));                       // sent with another console's address
            byte[] cut = Frames.DhcpRelease(1, 102);
            stays.Port.GameSends(Frames.Truncate(cut, cut.Length - 200));
            stays.Carrier.PeerSends(0, Frames.Notify(0, 0, false));                 // another player leaves
            Check.Equal(GameStage.Searching, stays.Switch.Stage, "still searching");
            stays.CheckAccounting("not leaving");
        }

        private static void NextVisitIsHeld()
        {
            // The goodbye was missed (the game was reset): a new request, with a new number, is a new visit.
            Rig rig = EarlyRig(3, SlotTable.MaskOf(0, 3), BarrierMode.HoldDhcp);
            Announce(rig);
            rig.Advance(12000);
            long asked = rig.Clock.NowMs;
            rig.Port.GameSends(Frames.DhcpDiscover(3, 500));
            Check.Equal(2L, rig.Port.DeliveredCount, "held");
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting like the first time");
            Check.True(rig.Switch.Barrier.IsHolding && !rig.Switch.Barrier.Expired && !rig.Switch.Barrier.Answered, "a fresh hold");
            Check.Equal(asked, rig.Switch.Barrier.AskedAtMs, "asked now");
            rig.Port.GameSends(Frames.DhcpDiscover(3, 500));
            rig.Advance(Proto.BarrierMaxHoldMs - 1);
            Check.Equal(2L, rig.Port.DeliveredCount, "with the full time");
            rig.Advance(1);
            Check.Equal(3L, rig.Port.DeliveredCount, "then answered early again");
            Check.True(rig.Switch.Barrier.Expired && !rig.Switch.Barrier.IsHolding, "ran out again");
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "ready again");
            rig.Switch.Release();
            Check.Equal(0, rig.Carrier.Count, "the announcements of the first visit are forgotten");
            rig.CheckAccounting("next visit");

            // A repeat of the question that was just answered is not a new visit: the answer was lost.
            Rig lost = new Rig(3, SlotTable.MaskOf(0, 3), BarrierMode.HoldDhcp);
            lost.Port.AttachGame();
            lost.Port.GameSends(Frames.DhcpDiscover(3, 100));
            lost.Advance(Proto.BarrierMaxHoldMs);
            Check.Equal(1L, lost.Port.DeliveredCount, "answered");
            lost.Port.GameSends(Frames.DhcpDiscover(3, 100));
            Check.Equal(2L, lost.Port.DeliveredCount, "and answered again at once");
            Check.Equal(GameStage.Searching, lost.Switch.Stage, "searching");
            // Much later even the same number is a new visit (a game that was reset counts from the start again).
            lost.Advance(60000);
            lost.Port.GameSends(Frames.DhcpDiscover(3, 100));
            Check.Equal(2L, lost.Port.DeliveredCount, "held");
            Check.Equal(GameStage.AskedForAddress, lost.Switch.Stage, "waiting");
            lost.Switch.Release();
            Check.Equal(3L, lost.Port.DeliveredCount, "answered at the start");
        }

        /// <summary>
        /// A game without an address leaves Online Race without a word. When its address is offered later, nobody takes
        /// it: the real game answers an offer within 31 ms (81 offers in lab/run and bypass/run), or not at all.
        /// </summary>
        private static void BacksOutWhileWaiting()
        {
            for (int start = 0; start < 2; start++)
            {
                // The offer is made because the time ran out, or because the host has pressed START RACE.
                string way = start == 0 ? "in the lobby" : "at the start";
                Rig rig = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
                rig.Port.AttachGame();
                rig.Port.GameSends(Frames.DhcpDiscover(1, 10));
                rig.Advance(10000);                                             // B at some time in here
                if (start == 1) rig.Switch.Release();
                rig.Advance(start == 1 ? 3500 : 13500);
                Check.Equal(1L, rig.Port.DeliveredCount, way + ": the address was offered");
                Check.Equal(GameStage.Booted, rig.Switch.Stage, way + ": nobody took it, so this player is not there");
                rig.Advance(150000);
                Check.Equal(GameStage.Booted, rig.Switch.Stage, way + ": and stays away");
                Check.Equal(0, rig.CountWarnings(SwitchWarningKind.BarrierExpired), way + ": no advice about a search that never began");
                CheckOsd(rig, 0, way);

                rig.Port.GameSends(Frames.DhcpDiscover(1, 13));
                Check.Equal(start == 0 ? 1L : 2L, rig.Port.DeliveredCount, way + ": coming back is held in the lobby only");
                if (start == 0)
                {
                    Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "ready again");
                    rig.Advance(Proto.BarrierMaxHoldMs - 1);
                    Check.Equal(1L, rig.Port.DeliveredCount, "for the full time");
                    rig.Advance(1);
                    Check.Equal(2L, rig.Port.DeliveredCount, "offered again");
                    Check.Equal(0, rig.CountWarnings(SwitchWarningKind.BarrierExpired), "nothing to say yet");
                }
                rig.Port.GameSends(Frames.DhcpRequest(1, 14));
                rig.Port.GameSends(Frames.DhcpRequest(1, 14));                  // the answer was lost once
                Check.Equal(4L, rig.Port.DeliveredCount, way + ": taken this time");
                rig.Advance(60000);
                Check.Equal(GameStage.Searching, rig.Switch.Stage, way + ": searching");
                Check.Equal(start == 0 ? 1 : 0, rig.CountWarnings(SwitchWarningKind.BarrierExpired), way + ": told once if it was early");
                CheckOsd(rig, start == 0 ? 1 : 0, way + ", searching");
                rig.CheckAccounting(way);
            }

            // Back in before the first request was answered: a new number, so a new visit with the full time.
            Rig again = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            again.Port.AttachGame();
            again.Port.GameSends(Frames.DhcpDiscover(1, 10));
            again.Advance(18000);
            again.Port.GameSends(Frames.DhcpDiscover(1, 11));
            Check.Equal(again.Clock.NowMs, again.Switch.Barrier.AskedAtMs, "asked now");
            again.Advance(4000);
            again.Port.GameSends(Frames.DhcpDiscover(1, 11));                   // the same question once more
            Check.Equal(0L, again.Port.DeliveredCount, "still held");
            again.Advance(Proto.BarrierMaxHoldMs - 4001);
            Check.Equal(0L, again.Port.DeliveredCount, "for the full time");
            again.Advance(1);
            Check.Equal(1L, again.Port.DeliveredCount, "and then offered");
            again.CheckAccounting("back in while held");

            // An emulator that was paused takes the offer when it goes on: answered at once, and ready from then on.
            Rig paused = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            paused.Port.AttachGame();
            paused.Port.GameSends(Frames.DhcpDiscover(1, 10));
            paused.Advance(Proto.BarrierMaxHoldMs + 40000);
            Check.Equal(GameStage.Booted, paused.Switch.Stage, "paused: not there");
            paused.Port.GameSends(Frames.DhcpRequest(1, 11));
            Check.Equal(2L, paused.Port.DeliveredCount, "it goes on and gets its address at once");
            Check.Equal(GameStage.Searching, paused.Switch.Stage, "ready");
            paused.Advance(120000);
            Check.Equal(GameStage.Searching, paused.Switch.Stage, "for as long as any other");
            Check.Equal(1, paused.CountWarnings(SwitchWarningKind.BarrierExpired), "told when its search began");

            // Mode "frames" offers the address at once.
            Rig frames = new Rig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldFrames);
            frames.Port.AttachGame();
            frames.Port.GameSends(Frames.DhcpDiscover(1, 7));
            frames.Advance(3500);
            Check.Equal(GameStage.Booted, frames.Switch.Stage, "nobody took it");
            frames.Port.GameSends(Frames.DhcpDiscover(1, 8));
            frames.Port.GameSends(Frames.DhcpRequest(1, 9));
            frames.Advance(3500);
            Check.Equal(GameStage.AskedForAddress, frames.Switch.Stage, "taken: ready");
        }

        private static void ReadyWhileItCanWait()
        {
            // The game's own search ends about 190 s after it got its address. Others need 20 s and more to link.
            Rig rig = EarlyRig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            Announce(rig);
            rig.Advance(120000);
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "two minutes later it is still ready");
            CheckOsd(rig, 1, "one line so far");
            rig.Advance(20000);
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "too late to start with this search");
            CheckOsd(rig, 2, "the player is told what to do");
            rig.Advance(40000);
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "still not ready");
            CheckOsd(rig, 2, "told once");
            Leave(rig, true, true, 102);
            rig.Port.GameSends(Frames.DhcpDiscover(0, 103));
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "Online Race chosen again: ready");
            rig.CheckAccounting("ready again");

            // After the start: searching as long as the game does, then not any more, even if no goodbye was seen.
            Rig alone = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            alone.Port.AttachGame();
            alone.Switch.Release();
            alone.Port.GameSends(Frames.DhcpDiscover(0, 1));
            alone.Port.GameSends(Frames.DhcpRequest(0, 2));
            alone.Advance(185000);
            Check.Equal(GameStage.Searching, alone.Switch.Stage, "searching for three minutes");
            alone.Advance(30000);
            Check.Equal(GameStage.Booted, alone.Switch.Stage, "the game has given up");
            CheckOsd(alone, 0, "nothing to say after the start");

            // Linked in time: no limit.
            Rig linked = new Rig(0, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            linked.Port.AttachGame();
            linked.Switch.Release();
            linked.Port.GameSends(Frames.DhcpDiscover(0, 1));
            linked.Port.GameSends(Frames.GameData(0, 1, 20, 1));
            linked.Carrier.PeerSends(1, Frames.GameData(1, 0, 20, 1));
            linked.Advance(300000);
            Check.Equal(GameStage.Linked, linked.Switch.Stage, "linked for as long as it takes");
        }

        private static void RestartedGameIsHeld()
        {
            Rig rig = EarlyRig(1, SlotTable.MaskOf(0, 1), BarrierMode.HoldDhcp);
            Announce(rig);
            rig.Port.LoseGame("closed");
            Check.Equal(GameStage.NotRunning, rig.Switch.Stage, "closed");
            rig.Port.AttachGame();
            Check.True(rig.Switch.Barrier.IsHolding && !rig.Switch.Barrier.Expired, "the hold is set for the new game");
            rig.Port.GameSends(Frames.DhcpDiscover(1, 900));
            Check.Equal(2L, rig.Port.DeliveredCount, "held");
            Check.Equal(GameStage.AskedForAddress, rig.Switch.Stage, "waiting");
            rig.Switch.Release();
            Check.Equal(3L, rig.Port.DeliveredCount, "answered at the start");
            Check.Equal(0, rig.Carrier.Count, "the closed game's announcements are forgotten");
            rig.CheckAccounting("restarted");
        }

        private static void LeavingASession()
        {
            Rig rig = new Rig(1, SlotTable.MaskOf(0, 1, 2), BarrierMode.HoldDhcp);
            rig.Port.AttachGame();
            rig.Switch.Release();
            rig.Port.GameSends(Frames.DhcpDiscover(1, 1));
            rig.Port.GameSends(Frames.DhcpRequest(1, 2));
            rig.Port.GameSends(Frames.GameData(1, 2, 20, 1));
            rig.Carrier.PeerSends(0, Frames.GameData(0, 1, 20, 1));
            Check.Equal(GameStage.Linked, rig.Switch.Stage, "linked");
            int sent = rig.Carrier.Count;
            rig.Port.GameSends(Frames.Notify(1, 0, false));
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "the player has left the session: the others must not wait");
            Check.Equal(sent + 1, rig.Carrier.Count, "the other games hear the goodbye");
            Leave(rig, true, true, 3);
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "left");
            rig.Port.GameSends(Frames.DhcpDiscover(1, 4));
            Check.Equal(GameStage.Searching, rig.Switch.Stage, "and back");
            rig.CheckAccounting("leaving a session");
        }

        // ------------------------------------------------------------------ several switches and games

        /// <summary>
        /// How the game finds the others (NetGameMgr): it asks for an address, searches ten seconds after it got one,
        /// announces itself three times in the first seconds and never again. An announcement or an answer to its own
        /// question makes it take a console in; packets from a console it does not know are ignored.
        /// </summary>
        private sealed class Seeker
        {
            public readonly FakePort Port = new FakePort();
            public FrameSwitch Switch;
            public int Slot;
            public long AsksAt;
            /// <summary>Consoles it knows, and known ones it has had a link packet from (bit = slot).</summary>
            public int Known, Heard;
            public bool Early;
            private long askedAt = -1, addressAt = -1;
            private int asked;
            private readonly List<KeyValuePair<long, byte[]>> planned = new List<KeyValuePair<long, byte[]>>();
            private readonly Random rnd;

            public Seeker(int slot, Random random)
            {
                Slot = slot;
                rnd = random;
                Port.KeepDelivered = false;
                Port.OnDeliver = Receive;
            }

            public bool HasAddress { get { return addressAt >= 0; } }

            public void Tick(long now)
            {
                if (askedAt < 0 && now >= AsksAt) askedAt = now;
                if (askedAt >= 0 && addressAt < 0 && asked < 3 && now >= askedAt + (asked == 0 ? 0 : asked == 1 ? 4000 : 12000))
                {
                    asked++;
                    Port.GameSends(Frames.DhcpDiscover(Slot, (uint)(1000 * (Slot + 1))));
                }
                if (addressAt < 0) return;
                for (int i = 0; i < planned.Count; i++)
                {
                    if (planned[i].Key > now) continue;
                    byte[] f = planned[i].Value;
                    planned.RemoveAt(i--);
                    Port.GameSends(f);
                }
                // Ten seconds of searching first, then a link packet to every console it knows of.
                if (now < addressAt + 20000 || now % 64 != 0) return;
                for (int to = 0; to < Proto.MaxPlayers; to++) if ((Known >> to & 1) != 0) Port.GameSends(Link(Slot, to));
            }

            private static byte[] Link(int from, int to)
            {
                byte[] data = new byte[16];
                data[0] = 1;
                return Frames.Udp(Frames.Mac(to), Frames.Mac(from), Frames.Ip(from), Frames.Ip(to), Proto.GameDataPort, Proto.GameDataPort, data);
            }

            public long Now;

            private void Receive(byte[] f)
            {
                int type;
                byte[] yiaddr;
                uint xid;
                if (Frames.ReadDhcpReply(f, out type, out yiaddr, out xid))
                {
                    if (type == 2) Port.GameSends(Frames.DhcpRequest(Slot, xid + 1));
                    if (type != 5 || addressAt >= 0) return;
                    addressAt = Now;
                    for (int round = 0; round < 3; round++)
                    {
                        long at = Now + 9600 + 1800 * round;
                        for (int kind = 0; kind < 3; kind++) Plan(at + rnd.Next(1700), Frames.Notify(Slot, kind, true));
                        Plan(at + rnd.Next(1700), Frames.Search(Slot));
                    }
                    return;
                }
                if (addressAt < 0 || Now < addressAt + 9600) return;       // its search has not begun: nobody listens
                int from = SlotAddress.SlotOfMac(f, L2Wire.EthSrc);
                if (from < 0) return;
                if (L2Wire.IsGameData(f))
                {
                    if ((Known >> from & 1) != 0) Heard |= 1 << from;
                    return;
                }
                if (!L2Wire.IsUdp(f, 1900, 1900)) return;
                string text = Encoding.ASCII.GetString(f, 42, f.Length - 42);
                if (text.StartsWith("M-SEARCH", StringComparison.Ordinal)) Plan(Now + rnd.Next(2000), Frames.SearchAnswer(Slot, from));
                else if (text.IndexOf("::upnp:rootdevice", StringComparison.Ordinal) < 0) return;
                else if (text.IndexOf("ssdp:byebye", StringComparison.Ordinal) >= 0) Known &= ~(1 << from);
                else Known |= 1 << from;
            }

            private void Plan(long at, byte[] frame) { planned.Add(new KeyValuePair<long, byte[]>(at, frame)); }
        }

        private sealed class Lan
        {
            public readonly FakeClock Clock = new FakeClock(5000);
            public readonly List<Seeker> Games = new List<Seeker>();
            public readonly Random Rnd;
            public double Loss;
            public int LagMs;
            private readonly List<object[]> onTheWay = new List<object[]>();

            public Lan(int players, int seed)
            {
                Rnd = new Random(seed);
                for (int i = 0; i < players; i++)
                {
                    Seeker g = new Seeker(i, Rnd);
                    g.Switch = (FrameSwitch)L2Factory.CreateSwitch(Clock, new MemoryLog());
                    Line line = new Line();
                    line.Lan = this;
                    line.From = i;
                    g.Switch.Attach(g.Port, line);
                    lines.Add(line);
                    SwitchOptions o = new SwitchOptions();
                    o.InputDelayFrames = 3;
                    g.Switch.SetOptions(o);
                    g.Switch.SetSlotTable(new SlotTable(i, (1 << players) - 1));
                    g.Switch.Hold();
                    g.Port.AttachGame();
                    Games.Add(g);
                }
            }

            private readonly List<Line> lines = new List<Line>();

            private sealed class Line : IFrameCarrier
            {
                public Lan Lan;
                public int From;
                public event PeerFrameHandler FrameReceived;

                public void SendFrame(int targetMask, byte[] frame, bool duplicate)
                {
                    for (int to = 0; to < Lan.Games.Count; to++)
                    {
                        if ((targetMask >> to & 1) == 0) continue;
                        // Two copies on the way, but only one is handed over, as the overlay does.
                        if (Lan.Rnd.NextDouble() < (duplicate ? Lan.Loss * Lan.Loss : Lan.Loss)) continue;
                        Lan.onTheWay.Add(new object[] { Lan.Clock.NowMs + Lan.LagMs + Lan.Rnd.Next(10), From, to, frame });
                    }
                }

                public void Arrive(int from, byte[] frame)
                {
                    PeerFrameHandler h = FrameReceived;
                    if (h != null) h(from, frame);
                }
            }

            public void Run(int ms, Action each)
            {
                for (int k = 0; k < ms; k += 2)
                {
                    Clock.Advance(2);
                    long now = Clock.NowMs;
                    for (int i = 0; i < onTheWay.Count; i++)
                    {
                        object[] o = onTheWay[i];
                        if ((long)o[0] > now) continue;
                        onTheWay.RemoveAt(i--);
                        lines[(int)o[2]].Arrive((int)o[1], (byte[])o[3]);
                    }
                    for (int i = 0; i < Games.Count; i++)
                    {
                        Games[i].Now = now;
                        Games[i].Tick(now);
                        if (now % 10 == 0) Games[i].Switch.Tick();
                    }
                    if (each != null) each();
                }
            }

            public int Crossing { get { return onTheWay.Count; } }
        }

        private static void FindEachOther()
        {
            for (int round = 0; round < 12; round++)
            {
                Random r = new Random(300 + round);
                int n = round < 4 ? 2 : r.Next(3, 9);
                Lan lan = new Lan(n, 700 + round);
                lan.LagMs = r.Next(5, 80);
                lan.Loss = round % 3 == 0 ? 0.0 : 0.15;
                StringBuilder story = new StringBuilder(string.Format(CultureInfo.InvariantCulture, "round {0}, {1} players, {2} ms, loss {3:0} %:", round, n, lan.LagMs, lan.Loss * 100));
                long begin = lan.Clock.NowMs;
                for (int i = 0; i < n; i++)
                {
                    // The start comes at 80 s. The first two always come long before; of the others only some.
                    Seeker g = lan.Games[i];
                    g.Early = i < 2 || r.Next(3) == 0;
                    g.AsksAt = begin + (g.Early ? r.Next(100, 40000) : r.Next(62000, 79000));
                    story.Append(g.Early ? " early" : " in time");
                }
                bool crossed = false;
                lan.Run(80000, delegate { crossed |= lan.Crossing != 0; });
                for (int i = 0; i < n; i++)
                {
                    Seeker g = lan.Games[i];
                    Check.Equal(0, g.Known, story + ": nobody has met anybody in the lobby, player " + i);
                    Check.True(g.Switch.Stage >= GameStage.AskedForAddress, story + ": player " + i + " is ready");
                    Check.Equal(g.Early, g.HasAddress, story + ": player " + i + " has an address only if it was early");
                }
                Check.False(crossed, story + ": nothing crossed before the start");

                // The signal reaches the players at different times.
                int[] order = new int[n];
                for (int i = 0; i < n; i++) order[i] = r.Next(0, 3000) & ~1;
                long start = lan.Clock.NowMs;
                bool[] released = new bool[n];
                lan.Run(35000, delegate
                {
                    for (int i = 0; i < n; i++)
                    {
                        if (released[i] || lan.Clock.NowMs < start + order[i]) continue;
                        released[i] = true;
                        lan.Games[i].Switch.Release();
                    }
                });
                int everybody = (1 << n) - 1;
                for (int i = 0; i < n; i++)
                {
                    Check.Equal(everybody & ~(1 << i), lan.Games[i].Known, story + ": player " + i + " knows all the others");
                    Check.Equal(everybody & ~(1 << i), lan.Games[i].Heard, story + ": player " + i + " is linked with all the others");
                    Check.True(lan.Games[i].Switch.Stage >= GameStage.Linked, story + ": player " + i + " counts as linked");
                }
            }
        }
    }
}
