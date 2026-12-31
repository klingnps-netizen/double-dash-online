using System;
using System.Collections.Generic;
using System.IO;
using System.Net;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>The full mesh, the host relay, and hole punching through fake routers.</summary>
    internal static class MeshTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("mesh_8_nodes_10_minutes_exact_accounting", EightNodeMesh);
            t.Add("relay_pair_forced_through_host", RelayPair);
            t.Add("set_lobby_decides_when_a_relayed_pair_punches_again", SetLobbyRulesTheRetry);
            t.Add("round_trip_figure_ignores_a_slow_first_answer", RttWarmUp);
            t.Add("relay_refuses_strangers_and_spoofed_sources", RelayRefusals);
            t.Add("punch_two_port_restricted_routers_go_direct", PunchSucceeds);
            t.Add("punch_symmetric_router_falls_back_to_host", PunchFails);
            t.Add("punch_symmetric_with_full_cone_learns_endpoint", PunchLearned);
            t.Add("punch_same_home_network", SameHome);
            t.Add("host_behind_router_needs_forwarded_port", HostBehindRouter);
        }

        private static IPEndPoint Ep(string text)
        {
            return EndPointText.FromWire(text);
        }

        /// <summary>A growing set of numbers.</summary>
        private sealed class BitSet
        {
            private ulong[] words = new ulong[64];

            /// <summary>Returns true if the number was already in the set.</summary>
            public bool TestAndSet(ulong index)
            {
                int word = (int)(index >> 6);
                if (word >= words.Length)
                {
                    ulong[] bigger = new ulong[Math.Max(words.Length * 2, word + 1)];
                    Buffer.BlockCopy(words, 0, bigger, 0, words.Length * 8);
                    words = bigger;
                }
                ulong bit = 1UL << (int)(index & 63);
                bool had = (words[word] & bit) != 0;
                words[word] |= bit;
                return had;
            }
        }

        private static int MeshFrameSize(uint counter)
        {
            if (counter % 97 == 0) return Proto.MaxGameFrameBytes;
            return 40 + (int)((counter * 37) % 900);
        }

        // ------------------------------------------------------------------ 8 nodes, 10 minutes

        private static void EightNodeMesh()
        {
            const int N = 8;
            const int Minutes = 10;
            const int FramePeriodMs = 16;
            Sim sim = new Sim(2026);
            string[] addressText = { "203.0.113.1", "198.51.100.2", "198.51.100.3", "192.0.2.4", "192.0.2.5", "203.0.113.6", "198.51.100.7", "192.0.2.8" };
            IPAddress[] address = new IPAddress[N];
            for (int i = 0; i < N; i++) address[i] = IPAddress.Parse(addressText[i]);

            // Every direction of every pair gets its own delay, jitter, 2 % loss, duplication and reordering.
            Random r = new Random(99);
            int[,] delay = new int[N, N];
            int[,] jitter = new int[N, N];
            for (int a = 0; a < N; a++)
            {
                for (int b = 0; b < N; b++)
                {
                    if (a == b) continue;
                    LinkImpairment imp = new LinkImpairment();
                    imp.DelayMs = delay[a, b] = 5 + r.Next(36);
                    imp.JitterMs = jitter[a, b] = r.Next(9);
                    imp.LossPercent = 2;
                    imp.DuplicatePercent = 1;
                    imp.ReorderPercent = 2;
                    sim.Net.SetLink(address[a], address[b], imp);
                }
            }
            // One pair can never connect directly: it has to go through the host for the whole run.
            const int BlockedA = 3;
            const int BlockedB = 5;
            sim.Net.SetBlocked(address[BlockedA], address[BlockedB], true);

            // What really arrived, from the network's own point of view.
            BitSet[,] seenSeq = new BitSet[N, N];
            long[,] uniqueFrames = new long[N, N];
            long[] repeats = new long[N];
            long relayLegs = 0;
            long tapped = 0;
            long strange = 0;
            for (int a = 0; a < N; a++) for (int b = 0; b < N; b++) seenSeq[a, b] = new BitSet();
            sim.Net.DatagramDelivered += delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                tapped++;
                if (d.Length < 32 || d[0] != Wire.SessionMagic) return;
                int s = d[Wire.OffSender];
                int rcv = d[Wire.OffReceiver];
                if (s >= N || rcv >= N || s == rcv) { strange++; return; }
                if (!to.Address.Equals(address[rcv]))
                {
                    if (to.Address.Equals(address[0])) relayLegs++;     // on its way through the host
                    else strange++;
                    return;
                }
                if (seenSeq[s, rcv].TestAndSet(Bytes.ReadU64(d, Wire.OffSequence))) { repeats[rcv]++; return; }
                if (d[Wire.OffType] == Wire.TypeFrame) uniqueFrames[s, rcv]++;
            };

            SimNode[] node = new SimNode[N];
            for (int i = 0; i < N; i++) node[i] = sim.AddNode("n" + i, addressText[i]);
            MiniRoom room = new MiniRoom(sim, node[0]);
            for (int i = 1; i < N; i++) Check.Equal(i, room.Join(node[i]), "slot of n" + i);
            Check.True(sim.RunUntil(room.AllPairsVerified, 20000), "all 56 links verified");
            sim.Run(3000);      // let the last join-time datagrams drain

            // What the application saw.
            long[,] handled = new long[N, N];
            BitSet[,] handledCounters = new BitSet[N, N];
            long badContent = 0;
            long doubleDelivery = 0;
            for (int a = 0; a < N; a++) for (int b = 0; b < N; b++) handledCounters[a, b] = new BitSet();
            for (int i = 0; i < N; i++)
            {
                int me = i;
                node[i].FrameSink = delegate(int slot, byte[] f)
                {
                    if (slot < 0 || slot >= N || f.Length < 20 || f[14] != slot) { badContent++; return; }
                    uint counter = Bytes.ReadU32(f, 16);
                    if (f.Length != MeshFrameSize(counter)) { badContent++; return; }
                    for (int k = 0; k < f.Length; k++)
                    {
                        if (k >= 14 && k < 20) continue;
                        if (f[k] != (byte)(k * 31 + counter)) { badContent++; return; }
                    }
                    if (handledCounters[slot, me].TestAndSet(counter)) doubleDelivery++;
                    handled[slot, me]++;
                };
            }

            // Baselines after the join phase.
            OverlayCounters[] before = new OverlayCounters[N];
            long[] repeatsBefore = new long[N];
            long[,] uniqueBefore = new long[N, N];
            long[,] sentStatBefore = new long[N, N];
            long[,] recvStatBefore = new long[N, N];
            for (int i = 0; i < N; i++)
            {
                before[i] = node[i].Overlay.GetCounters();
                repeatsBefore[i] = repeats[i];
                for (int k = 0; k < N; k++)
                {
                    if (k == i) continue;
                    uniqueBefore[i, k] = uniqueFrames[i, k];
                    LinkStats s = node[i].Overlay.GetLinkStats(k);
                    sentStatBefore[i, k] = s.FramesSent;
                    recvStatBefore[i, k] = s.FramesReceived;
                }
                node[i].Paths.Clear();
            }
            long relayLegsBefore = relayLegs;
            long relayedBefore = before[0].RelayedForOthers;

            // Ten minutes of racing: every node sends a frame to everyone every 16 ms; room messages every second.
            long[] framesSent = new long[N];
            uint[] counterOf = new uint[N];
            int ms = 0;
            int seconds = 0;
            sim.PerMs = delegate
            {
                ms++;
                for (int i = 0; i < N; i++)
                {
                    if (ms % FramePeriodMs != (i * 2) % FramePeriodMs) continue;
                    uint c = ++counterOf[i];
                    node[i].Overlay.SendFrame(0xFF, TestBytes.Frame(i, 0, c, MeshFrameSize(c)), i == 2);
                    framesSent[i]++;
                }
                if (ms % 1000 == 0)
                {
                    seconds++;
                    for (int i = 1; i < N; i++)
                    {
                        Check.True(node[0].Overlay.SendControl(i, "{\"t\":\"room\",\"rev\":" + seconds + ",\"pad\":\"" + new string('p', 300 + i) + "\"}"), "host control queued");
                        Check.True(node[i].Overlay.SendControl(0, "{\"t\":\"stats\",\"n\":" + seconds + ",\"from\":" + i + "}"), "guest control queued");
                    }
                }
            };
            sim.Run(Minutes * 60 * 1000);
            sim.PerMs = null;
            sim.Run(5000);      // everything in the air lands, the last control messages are acknowledged

            // ---- nobody was lost, no link ever had no path ----
            int fellBack = 0;
            for (int i = 0; i < N; i++)
            {
                Check.Equal(0, node[i].Lost.Count, "n" + i + " lost nobody");
                for (int k = 0; k < node[i].Paths.Count; k++)
                {
                    Check.False(node[i].Paths[k].EndsWith(":none", StringComparison.Ordinal), "n" + i + " never had a link without a path (" + node[i].Paths[k] + ")");
                }
                for (int k = 0; k < N; k++)
                {
                    if (k == i) continue;
                    LinkPath path = node[i].PathTo(k);
                    bool blockedPair = (i == BlockedA && k == BlockedB) || (i == BlockedB && k == BlockedA);
                    if (blockedPair) Check.Equal(LinkPath.ViaHost, path, "the blocked pair goes through the host");
                    else if (path != LinkPath.Direct) fellBack++;
                    Check.True(path != LinkPath.None, "n" + i + " has a path to n" + k);
                }
            }

            // ---- exact accounting, per ordered pair ----
            long totalSent = 0;
            long totalReceived = 0;
            for (int a = 0; a < N; a++)
            {
                for (int b = 0; b < N; b++)
                {
                    if (a == b) continue;
                    string pair = "n" + a + "->n" + b;
                    LinkStats sa = node[a].Overlay.GetLinkStats(b);
                    LinkStats sb = node[b].Overlay.GetLinkStats(a);
                    long sent = sa.FramesSent - sentStatBefore[a, b];
                    long received = sb.FramesReceived - recvStatBefore[b, a];
                    long arrived = uniqueFrames[a, b] - uniqueBefore[a, b];
                    Check.Equal(framesSent[a], sent, pair + ": every frame handed to SendFrame was sent (a path existed all the time)");
                    Check.Equal(arrived, received, pair + ": FramesReceived = different FRAME datagrams the network delivered");
                    Check.Equal(arrived, handled[a, b], pair + ": every one of them reached the application exactly once");
                    Check.True(received <= sent, pair + ": no frame from nowhere");
                    double ratio = (double)received / sent;
                    bool blockedPair = (a == BlockedA && b == BlockedB) || (a == BlockedB && b == BlockedA);
                    if (a == 2)
                    {
                        // n2 sends every frame twice: a frame is lost only when both copies are
                        Check.True(ratio > 0.998 && ratio <= 1.0, pair + ": sending twice hides nearly all loss, delivered " + ratio.ToString("0.0000"));
                    }
                    else
                    {
                        Check.True(ratio > (blockedPair ? 0.93 : 0.96) && ratio < 0.995, pair + ": about 2 % lost per hop, delivered " + ratio.ToString("0.0000"));
                    }
                    totalSent += sent;
                    totalReceived += received;

                    // round trip = the two (or four) one-way delays, plus some of the jitter
                    int floor;
                    int ceiling;
                    if (blockedPair)
                    {
                        floor = delay[a, 0] + delay[0, b] + delay[b, 0] + delay[0, a];
                        ceiling = floor + jitter[a, 0] + jitter[0, b] + jitter[b, 0] + jitter[0, a];
                    }
                    else
                    {
                        floor = delay[a, b] + delay[b, a];
                        ceiling = floor + jitter[a, b] + jitter[b, a];
                    }
                    if (blockedPair || sa.Path == LinkPath.Direct)
                    {
                        Check.True(sa.RttMs >= floor - 1 && sa.RttMs <= ceiling + 30, pair + ": round trip " + sa.RttMs + " ms should be near " + floor + ".." + ceiling);
                    }
                    Check.True(sa.LossPercent <= 20, pair + ": loss figure stays sane (" + sa.LossPercent + ")");
                    Check.True(sa.JitterMs <= 40, pair + ": jitter figure stays sane (" + sa.JitterMs + ")");
                }
            }
            Check.Equal(0L, badContent, "every delivered frame had exactly the bytes that were sent");
            Check.Equal(0L, doubleDelivery, "no frame was delivered twice");
            Check.Equal((long)N * (N - 1) * (Minutes * 60 * 1000 / FramePeriodMs), totalSent, "frames sent in total");

            // ---- counters ----
            long sumSent = 0;
            long sumReceived = 0;
            long sumReplayed = 0;
            for (int i = 0; i < N; i++)
            {
                OverlayCounters c = node[i].Overlay.GetCounters();
                sumReplayed += c.Replayed - before[i].Replayed;
                sumSent += c.DatagramsSent;
                sumReceived += c.DatagramsReceived;
                Check.Equal(0L, c.FailedAuthentication, "n" + i + ": no authentication failures");
                Check.Equal(0L, c.BadMagicOrSize, "n" + i + ": no malformed datagrams");
                Check.Equal(0L, c.WrongMatch, "n" + i + ": no wrong match");
                Check.Equal(0L, c.RelayRefused, "n" + i + ": nothing refused for relaying");
                Check.Equal(before[i].UnknownSenderOrEpoch, c.UnknownSenderOrEpoch, "n" + i + ": no unknown senders during the race");
                Check.Equal(repeats[i] - repeatsBefore[i], c.Replayed - before[i].Replayed,
                    "n" + i + ": Replayed = datagrams the network delivered a second time (duplicates, probe copies)");
                Check.Equal(0L, node[i].Overlay.MalformedPayloads, "n" + i + ": no malformed payloads");
                Check.Equal(0L, node[i].Overlay.FramesTooBig, "n" + i + ": no oversized frames");
                if (i != 0) Check.Equal(0L, c.RelayedForOthers, "n" + i + ": only the host relays");
            }
            OverlayCounters hostCounters = node[0].Overlay.GetCounters();
            Check.Equal(relayLegs - relayLegsBefore, hostCounters.RelayedForOthers - relayedBefore, "the host forwarded every datagram that reached it for somebody else");
            Check.True(hostCounters.RelayedForOthers - relayedBefore > 2L * (Minutes * 60 * 1000 / FramePeriodMs) * 9 / 10, "the blocked pair's frames really went through the host");
            Check.Equal(0L, strange, "no datagram turned up at a place it was not addressed to");
            Check.True(sumReplayed > 200000, "duplicates did arrive and were dropped (" + sumReplayed + "; n2 alone sends 262500 frames twice to 7 peers)");
            Check.Equal(sim.Net.SentCount, sumSent, "the overlays' sent counters add up to what the network took");
            Check.Equal(sim.Net.DeliveredCount, sumReceived, "the overlays' received counters add up to what the network delivered");
            Check.Equal(sim.Net.DeliveredCount, tapped, "the tap saw every delivery");
            Check.Equal(sim.Net.SentCount + sim.Net.DuplicatedCount, sim.Net.DeliveredCount + sim.Net.LostCount + sim.Net.PendingCount,
                "network: every datagram is delivered, lost or still pending");
            double lostShare = (double)sim.Net.LostCount / sim.Net.SentCount;
            Check.True(lostShare > 0.015 && lostShare < 0.035, "the network lost about 2 % (" + lostShare.ToString("0.0000") + "; the blocked pair's direct probes count as lost too)");

            // ---- the control channel kept working under the game traffic ----
            for (int i = 1; i < N; i++)
            {
                Check.Equal(seconds, node[i].Controls.Count, "n" + i + " got every room message");
                for (int k = 0; k < seconds; k++)
                {
                    Check.True(node[i].Controls[k].Value.StartsWith("{\"t\":\"room\",\"rev\":" + (k + 1) + ",", StringComparison.Ordinal), "n" + i + " room message " + (k + 1) + " in order");
                }
            }
            int[] nextFrom = new int[N];
            Check.Equal(seconds * (N - 1), node[0].Controls.Count, "the host got every stats message");
            for (int k = 0; k < node[0].Controls.Count; k++)
            {
                int from = node[0].Controls[k].Key;
                nextFrom[from]++;
                Check.Equal("{\"t\":\"stats\",\"n\":" + nextFrom[from] + ",\"from\":" + from + "}", node[0].Controls[k].Value, "stats from n" + from + " in order");
            }
            sim.CheckNoHandlerFaults();
            Console.WriteLine("     mesh: " + totalSent + " frames sent, " + totalReceived + " delivered ("
                + ((double)totalReceived * 100 / totalSent).ToString("0.00") + " %), " + sim.Net.SentCount + " datagrams, "
                + (hostCounters.RelayedForOthers - relayedBefore) + " relayed by the host, " + sumReplayed + " repeats dropped, " + fellBack + " link ends not direct at the end besides the blocked pair");
            sim.CloseAll();
        }

        // ------------------------------------------------------------------ relay

        /// <summary>
        /// IOverlay.SetLobby (CONTRACTS.md 6.4): once the app has said "a match is on", a pair that
        /// works through the host never punches again, however quiet the game is (a long menu must
        /// not start a punch that changes the path mid-match); "in the lobby" punches again at the
        /// next retry even though frames are still flowing; LeaveSession forgets the answer.
        /// </summary>
        private static void SetLobbyRulesTheRetry()
        {
            Sim sim = new Sim(22);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 10;
            sim.Net.SetDefault(imp);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            IPAddress aAddr = a.Overlay.LocalEndPoint.Address;
            IPAddress bAddr = b.Overlay.LocalEndPoint.Address;
            MiniRoom room = new MiniRoom(sim, host);
            sim.Net.SetBlocked(aAddr, bAddr, true);
            room.Join(a);
            room.Join(b);
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.ViaHost && b.PathTo(1) == LinkPath.ViaHost; }, 9000), "the pair works through the host");

            long direct = 0;
            Action<byte[], IPEndPoint, IPEndPoint> tap = delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if ((from.Address.Equals(aAddr) && to.Address.Equals(bAddr)) || (from.Address.Equals(bAddr) && to.Address.Equals(aAddr))) direct++;
            };
            sim.Net.DatagramDelivered += tap;

            // A match is on, and the game is silent (a menu): no punch, for more than two retry periods.
            a.Overlay.SetLobby(false);
            b.Overlay.SetLobby(false);
            host.Overlay.SetLobby(false);
            sim.Net.SetBlocked(aAddr, bAddr, false);
            sim.Run(2 * Proto.PunchRetryMs + 5000);
            Check.Equal(LinkPath.ViaHost, a.PathTo(2), "still through the host: a quiet game is still a match");
            Check.Equal(0L, direct, "not one direct probe during the match");

            // Back in the lobby, with frames still flowing (somebody's game has not noticed yet): punch at the next retry.
            a.Overlay.SetLobby(true);
            b.Overlay.SetLobby(true);
            host.Overlay.SetLobby(true);
            int ms = 0;
            uint n = 5000;
            sim.PerMs = delegate
            {
                if (++ms % 50 != 0) return;
                a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, ++n, 80), false);
                b.Overlay.SendFrame(1 << 1, TestBytes.Frame(2, 1, n, 80), false);
            };
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.Direct && b.PathTo(1) == LinkPath.Direct; }, Proto.PunchRetryMs + 8000),
                "in the lobby the pair connects directly although frames are flowing");
            sim.PerMs = null;
            Check.True(direct > 0, "direct probes were sent");
            sim.Net.DatagramDelivered -= tap;
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        /// <summary>
        /// Found with two real copies of the app on one PC: the first answer on a new link took 45 ms
        /// (first use of the cipher code), and one-eighth smoothing at one ping a second kept "32 ms"
        /// on a link that really takes under 1 ms - enough to turn the lobby's verdict amber.
        /// </summary>
        private static void RttWarmUp()
        {
            PeerLink p = new PeerLink();
            OverlayNode.UpdateRtt(p, 45);
            Check.Equal(45, (int)Math.Round(p.Rtt), "the first answer is all there is");
            OverlayNode.UpdateRtt(p, 1);
            Check.Equal(1, (int)Math.Round(p.Rtt), "a quicker early answer replaces a slow first one");
            for (int i = 0; i < 10; i++) OverlayNode.UpdateRtt(p, 1);
            Check.Equal(1, (int)Math.Round(p.Rtt), "steady");

            // After the warm-up a single quick answer does not drag the figure down at once...
            PeerLink q = new PeerLink();
            for (int i = 0; i < 20; i++) OverlayNode.UpdateRtt(q, 40);
            OverlayNode.UpdateRtt(q, 2);
            Check.True(q.Rtt > 34 && q.Rtt < 36, "smoothed by one eighth after the warm-up (" + q.Rtt + ")");
            // ...and a link that really is slow is not flattered by one lucky early answer for long.
            PeerLink r = new PeerLink();
            OverlayNode.UpdateRtt(r, 60);
            OverlayNode.UpdateRtt(r, 5);
            for (int i = 0; i < 40; i++) OverlayNode.UpdateRtt(r, 60);
            Check.True(r.Rtt > 58, "a slow link reads slow (" + r.Rtt + ")");
            // Early answers slower than the best so far still count (no figure is thrown away upwards).
            PeerLink s = new PeerLink();
            OverlayNode.UpdateRtt(s, 10);
            OverlayNode.UpdateRtt(s, 30);
            Check.True(s.Rtt > 12 && s.Rtt < 13, "a slower early answer is smoothed in (" + s.Rtt + ")");
        }

        private static void RelayPair()
        {
            Sim sim = new Sim(21);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 10;
            sim.Net.SetDefault(imp);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            IPAddress hostAddr = host.Overlay.LocalEndPoint.Address;
            IPAddress aAddr = a.Overlay.LocalEndPoint.Address;
            IPAddress bAddr = b.Overlay.LocalEndPoint.Address;
            MiniRoom room = new MiniRoom(sim, host);
            sim.Net.SetBlocked(aAddr, bAddr, true);
            room.Join(a);
            room.Join(b);
            long t0 = sim.Clock.NowMs;

            // 5 s of punching, then the host.
            sim.Run(4900);
            Check.Equal(LinkPath.None, a.PathTo(2), "still punching after 4.9 s");
            Check.Equal(0L, host.Overlay.GetCounters().RelayedForOthers, "nothing goes through the host during the first punch");
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.ViaHost && b.PathTo(1) == LinkPath.ViaHost; }, 3000), "both ends switch to the host");
            long took = sim.Clock.NowMs - t0;
            Check.True(took >= 5000 && took <= 5200, "about 5 s after the punch began (" + took + " ms)");
            Check.Equal(40, a.Overlay.GetLinkStats(2).RttMs, "round trip through the host = four hops of 10 ms");
            Check.False(string.Join(",", a.Paths.ToArray()).Contains("2:direct"), "never direct");
            Check.True(sim.Log.Contains("Player 2 and Player 3 are connected through the host"), "logged in plain English");

            // Frames go through the host unchanged and unread.
            Dictionary<ulong, byte[]> atHost = new Dictionary<ulong, byte[]>();
            Dictionary<ulong, byte[]> atB = new Dictionary<ulong, byte[]>();
            long directDatagrams = 0;
            Action<byte[], IPEndPoint, IPEndPoint> tap = delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if ((from.Address.Equals(aAddr) && to.Address.Equals(bAddr)) || (from.Address.Equals(bAddr) && to.Address.Equals(aAddr))) directDatagrams++;
                if (d.Length < 32 || d[0] != Wire.SessionMagic || d[1] != Wire.TypeFrame || d[2] != 1 || d[3] != 2) return;
                ulong seq = Bytes.ReadU64(d, Wire.OffSequence);
                if (to.Address.Equals(hostAddr)) atHost[seq] = d;
                else if (to.Address.Equals(bAddr)) atB[seq] = d;
            };
            sim.Net.DatagramDelivered += tap;
            long relayedBefore = host.Overlay.GetCounters().RelayedForOthers;
            List<byte[]> sent = new List<byte[]>();
            for (uint i = 1; i <= 50; i++)
            {
                byte[] f = TestBytes.Frame(1, 2, i, 100 + (int)i * 20);
                sent.Add(f);
                a.Overlay.SendFrame(1 << 2, f, false);
                sim.Run(5);
            }
            sim.Run(100);
            Check.Equal(50, b.Frames.Count, "all 50 frames arrive through the host");
            for (int i = 0; i < 50; i++) Check.BytesEqual(sent[i], b.Frames[i].Value, "frame " + i);
            Check.Equal(50, atHost.Count, "the host received 50 datagrams for somebody else");
            Check.Equal(50, atB.Count, "and b received 50");
            foreach (KeyValuePair<ulong, byte[]> pair in atHost)
            {
                Check.BytesEqual(pair.Value, atB[pair.Key], "the host forwards the datagram byte for byte (it cannot and does not decrypt it)");
            }
            Check.Equal(0, host.Frames.Count, "the host's own game never sees a relayed frame");
            Check.Equal(0L, host.Overlay.GetCounters().FailedAuthentication, "the host does not try to open them");
            Check.True(host.Overlay.GetCounters().RelayedForOthers - relayedBefore >= 50, "counted as relayed");
            Check.Equal(0L, a.Overlay.GetCounters().RelayedForOthers, "guests never relay");

            // While a game is running the pair does not try to punch again, even when the direct path would work now.
            sim.Net.SetBlocked(aAddr, bAddr, false);
            directDatagrams = 0;
            int ms = 0;
            uint n = 1000;
            sim.PerMs = delegate
            {
                if (++ms % 50 != 0) return;
                a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, ++n, 80), false);
                b.Overlay.SendFrame(1 << 1, TestBytes.Frame(2, 1, n, 80), false);
            };
            sim.Run(65000);
            Check.Equal(LinkPath.ViaHost, a.PathTo(2), "still through the host during the game");
            Check.Equal(0L, directDatagrams, "not one probe was sent directly while frames were flowing");
            // The game ends: within the retry period the pair finds the direct path.
            sim.PerMs = null;
            long idleFrom = sim.Clock.NowMs;
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.Direct && b.PathTo(1) == LinkPath.Direct; }, 65000), "back in the lobby the pair connects directly");
            long idleTook = sim.Clock.NowMs - idleFrom;
            Check.True(idleTook >= OverlayNode.IdleForRetryMs, "not before 10 s without frames (" + idleTook + " ms)");
            sim.Run(3000);
            Check.Equal(20, a.Overlay.GetLinkStats(2).RttMs, "direct round trip");
            Check.True(sim.Log.Contains("Player 2 and Player 3 are connected directly"), "logged");

            // The direct path dies in the middle of a game: the pair falls back to the host without ever having no path.
            a.Paths.Clear();
            b.Paths.Clear();
            int framesAtB = b.Frames.Count;
            ms = 0;
            sim.PerMs = delegate
            {
                if (++ms % 20 == 0) a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, ++n, 80), false);
            };
            sim.Run(2000);
            Check.True(b.Frames.Count >= framesAtB + 99, "direct frames arrive (" + (b.Frames.Count - framesAtB) + " of 100, the last may still be in the air)");
            sim.Net.SetBlocked(aAddr, bAddr, true);
            long blockedAt = sim.Clock.NowMs;
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.ViaHost; }, 8000), "a falls back to the host");
            long fellAfter = sim.Clock.NowMs - blockedAt;
            Check.True(fellAfter >= 3000 && fellAfter <= 5100, "after about 4 s without an answer (" + fellAfter + " ms)");
            Check.Equal("2:host", string.Join(",", a.Paths.ToArray()), "direct -> host with no gap in between");
            Check.True(sim.RunUntil(delegate { return b.PathTo(1) == LinkPath.ViaHost; }, 3000), "b too");
            Check.Equal("1:host", string.Join(",", b.Paths.ToArray()), "b: direct -> host with no gap");
            int afterSwitch = b.Frames.Count;
            sim.Run(2000);
            Check.True(b.Frames.Count >= afterSwitch + 95, "frames arrive again through the host (" + (b.Frames.Count - afterSwitch) + " in 2 s)");
            sim.PerMs = null;
            Check.Equal(0, a.Lost.Count + b.Lost.Count + host.Lost.Count, "nobody was declared lost");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void RelayRefusals()
        {
            Sim sim = new Sim(22);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            SimNode a = sim.AddNode("a", "198.51.100.2");
            SimNode b = sim.AddNode("b", "198.51.100.3");
            IPAddress hostAddr = host.Overlay.LocalEndPoint.Address;
            IPAddress aAddr = a.Overlay.LocalEndPoint.Address;
            IPAddress bAddr = b.Overlay.LocalEndPoint.Address;
            IPEndPoint aEp = a.Overlay.LocalEndPoint;
            IPEndPoint hostEp = host.Overlay.LocalEndPoint;
            MiniRoom room = new MiniRoom(sim, host);
            sim.Net.SetBlocked(aAddr, bAddr, true);
            room.Join(a);
            room.Join(b);
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.ViaHost && b.PathTo(1) == LinkPath.ViaHost; }, 8000), "through the host");

            byte[] captured = null;
            long toB = 0;
            sim.Net.DatagramDelivered += delegate(byte[] d, IPEndPoint from, IPEndPoint to)
            {
                if (to.Address.Equals(bAddr) && d.Length >= 32 && d[0] == Wire.SessionMagic && d[2] == 1 && d[1] == Wire.TypeFrame) toB++;
                if (captured == null && to.Address.Equals(hostAddr) && d.Length >= 32 && d[0] == Wire.SessionMagic && d[1] == Wire.TypeFrame && d[2] == 1 && d[3] == 2) captured = (byte[])d.Clone();
            };
            a.Overlay.SendFrame(1 << 2, TestBytes.Frame(1, 2, 1, 200), false);
            sim.Run(10);
            Check.NotNull(captured, "captured a datagram on its way through the host");
            Check.Equal(1L, toB, "it reached b once");
            Check.Equal(1, b.Frames.Count, "b got the frame");

            ITransport attacker = sim.Net.CreateEndpoint(Ep("198.51.100.99:4000"));
            attacker.Start();
            OverlayCounters c0 = host.Overlay.GetCounters();

            // 1. the right bytes from the wrong place
            attacker.Send(captured, 0, captured.Length, hostEp);
            sim.Run(5);
            OverlayCounters c1 = host.Overlay.GetCounters();
            Check.Equal(c0.RelayRefused + 1, c1.RelayRefused, "a datagram that does not come from the sender's own endpoint is not relayed");
            Check.Equal(c0.RelayedForOthers, c1.RelayedForOthers, "not forwarded");
            Check.Equal(1L, toB, "nothing reached b");

            // 2. header games, from a's real endpoint
            byte[][] bad =
            {
                Rewrite(captured, 6, 2),       // sender is not a member
                Rewrite(captured, 1, 6),       // receiver is not a member
                Rewrite(captured, 1, 1),       // to itself
                Rewrite(captured, 1, 200),     // receiver out of range
                Rewrite(captured, 200, 2),     // sender out of range
                Rewrite(captured, 2, 1)        // claims to be b, comes from a
            };
            for (int i = 0; i < bad.Length; i++) host.Overlay.HandleDatagram(bad[i], aEp);
            OverlayCounters c2 = host.Overlay.GetCounters();
            Check.Equal(c1.RelayRefused + bad.Length, c2.RelayRefused, "every one of them refused");
            Check.Equal(c1.RelayedForOthers, c2.RelayedForOthers, "none forwarded");

            // 3. too long for a datagram of ours
            host.Overlay.HandleDatagram(new byte[Proto.MaxDatagramBytes + 1], aEp);
            Check.Equal(c2.BadMagicOrSize + 1, host.Overlay.GetCounters().BadMagicOrSize, "oversized datagram dropped");

            // 4. a replay from a's real endpoint is forwarded (the host cannot tell) and dropped by b
            long bReplayed = b.Overlay.GetCounters().Replayed;
            host.Overlay.HandleDatagram((byte[])captured.Clone(), aEp);
            sim.Run(5);
            Check.Equal(c2.RelayedForOthers + 1, host.Overlay.GetCounters().RelayedForOthers, "forwarded");
            Check.Equal(bReplayed + 1, b.Overlay.GetCounters().Replayed, "b drops the replay: the protection is end to end");
            Check.Equal(1, b.Frames.Count, "no second delivery");

            // 5. a guest does not relay
            long aSent = a.Overlay.GetCounters().DatagramsSent;
            long aUnknown = a.Overlay.GetCounters().UnknownSenderOrEpoch;
            a.Overlay.HandleDatagram(Rewrite(captured, 0, 2), hostEp);
            Check.Equal(aUnknown + 1, a.Overlay.GetCounters().UnknownSenderOrEpoch, "a guest drops what is not for it");
            Check.Equal(aSent, a.Overlay.GetCounters().DatagramsSent, "and sends nothing on");

            // 6. once a has left the room, nothing is relayed in its name
            a.Overlay.LeaveSession();
            sim.Run(200);
            room.Forget(1);
            OverlayCounters c3 = host.Overlay.GetCounters();
            host.Overlay.HandleDatagram((byte[])captured.Clone(), aEp);
            Check.Equal(c3.RelayRefused + 1, host.Overlay.GetCounters().RelayRefused, "a former member is a stranger");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static byte[] Rewrite(byte[] datagram, int sender, int receiver)
        {
            byte[] d = (byte[])datagram.Clone();
            d[Wire.OffSender] = (byte)sender;
            d[Wire.OffReceiver] = (byte)receiver;
            return d;
        }

        // ------------------------------------------------------------------ fake routers

        internal sealed class CapturingEnvironment : INetworkEnvironment
        {
            private readonly INetworkEnvironment inner;
            public ITransport Transport;

            public CapturingEnvironment(INetworkEnvironment inner)
            {
                this.inner = inner;
            }

            public ITransport OpenTransport(string bindAddress, int preferredPort, int portCount)
            {
                Transport = inner.OpenTransport(bindAddress, preferredPort, portCount);
                return Transport;
            }

            public IPEndPoint[] ResolveStunServers() { return inner.ResolveStunServers(); }
            public IPAddress[] GetLanAddresses() { return inner.GetLanAddresses(); }
            public IPAddress[] GetBroadcastAddresses() { return inner.GetBroadcastAddresses(); }
            public IStun CreateStun() { return inner.CreateStun(); }
            public IPortMapper PortMapper { get { return inner.PortMapper; } }
        }

        private static Sim NatSim(int seed)
        {
            Sim sim = new Sim(seed);
            LinkImpairment imp = new LinkImpairment();
            imp.DelayMs = 10;
            sim.Net.SetDefault(imp);
            return sim;
        }

        private static SimNode Behind(Sim sim, string name, FakeNatRouter router, string privateAddress)
        {
            return sim.AddNode(name, router.CreateEnvironment(IPAddress.Parse(privateAddress), null, null, null));
        }

        private static void ExchangeFrames(Sim sim, SimNode a, int slotA, SimNode b, int slotB)
        {
            int beforeA = a.Frames.Count;
            int beforeB = b.Frames.Count;
            for (uint i = 1; i <= 20; i++)
            {
                a.Overlay.SendFrame(1 << slotB, TestBytes.Frame(slotA, slotB, i, 120), false);
                b.Overlay.SendFrame(1 << slotA, TestBytes.Frame(slotB, slotA, i, 120), false);
                sim.Run(10);
            }
            sim.Run(100);
            Check.Equal(beforeB + 20, b.Frames.Count, a.Name + " -> " + b.Name + " frames");
            Check.Equal(beforeA + 20, a.Frames.Count, b.Name + " -> " + a.Name + " frames");
        }

        private static void PunchSucceeds()
        {
            Sim sim = NatSim(31);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            FakeNatRouter ra = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.PortRestricted, false);
            FakeNatRouter rb = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.20"), FakeNatKind.PortRestricted, false);
            SimNode a = Behind(sim, "a", ra, "192.168.1.20");
            SimNode b = Behind(sim, "b", rb, "192.168.2.20");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            long t0 = sim.Clock.NowMs;
            Check.Equal("203.0.113.10:47820", host.Overlay.GetObservedEndPoint(1).ToString(), "the host sees a's router, not a");
            Check.Equal("203.0.113.20:47820", host.Overlay.GetObservedEndPoint(2).ToString(), "the host sees b's router");
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.Direct && b.PathTo(1) == LinkPath.Direct; }, 5000),
                "two port-restricted routers: sending at the same moment opens both");
            long took = sim.Clock.NowMs - t0;
            Check.True(took <= 500, "within the first few probes (" + took + " ms)");
            sim.Run(3000);
            Check.Equal(20, a.Overlay.GetLinkStats(2).RttMs, "direct round trip");
            ExchangeFrames(sim, a, 1, b, 2);
            Check.Equal(0L, host.Overlay.GetCounters().RelayedForOthers, "nothing went through the host");
            Check.Equal(LinkPath.Direct, a.PathTo(0), "guest to host is direct");
            Check.False(string.Join(",", a.Paths.ToArray()).Contains("2:host"), "never through the host");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void PunchFails()
        {
            Sim sim = NatSim(32);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            FakeNatRouter ra = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.Symmetric, false);
            FakeNatRouter rb = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.20"), FakeNatKind.PortRestricted, false);
            SimNode a = Behind(sim, "a", ra, "192.168.1.20");
            SimNode b = Behind(sim, "b", rb, "192.168.2.20");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            long t0 = sim.Clock.NowMs;
            Check.True(host.Overlay.GetObservedEndPoint(1).Port != 47820, "a symmetric router gives the host its own port number");
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.ViaHost && b.PathTo(1) == LinkPath.ViaHost; }, 9000),
                "symmetric against port-restricted cannot punch: the pair ends up on the host");
            long took = sim.Clock.NowMs - t0;
            Check.True(took >= 5000 && took <= 5300, "after the 5 s punch (" + took + " ms)");
            ExchangeFrames(sim, a, 1, b, 2);
            Check.True(host.Overlay.GetCounters().RelayedForOthers >= 40, "the frames went through the host");
            // The pair keeps retrying every 30 s in the lobby and keeps failing; the link stays up all the time.
            a.Paths.Clear();
            b.Paths.Clear();
            int mappingsBefore = ra.MappingCount;
            sim.Run(100000);
            Check.Equal(LinkPath.ViaHost, a.PathTo(2), "still through the host");
            Check.Equal(0, a.Paths.Count + b.Paths.Count, "retries do not disturb the working path");
            Check.True(ra.MappingCount <= mappingsBefore + 1, "retries do not pile up router mappings (" + ra.MappingCount + ")");
            Check.Equal(40, a.Overlay.GetLinkStats(2).RttMs, "round trip through the host");
            Check.Equal(0, a.Lost.Count + b.Lost.Count + host.Lost.Count, "nobody lost");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void PunchLearned()
        {
            Sim sim = NatSim(33);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            FakeNatRouter ra = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.Symmetric, false);
            FakeNatRouter rb = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.20"), FakeNatKind.FullCone, false);
            SimNode a = Behind(sim, "a", ra, "192.168.1.20");
            SimNode b = Behind(sim, "b", rb, "192.168.2.20");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(b);
            IPEndPoint toldToB = host.Overlay.GetObservedEndPoint(1);
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.Direct && b.PathTo(1) == LinkPath.Direct; }, 5000),
                "symmetric against full cone works: b learns where a really sends from");
            IPEndPoint learned = b.Overlay.GetObservedEndPoint(1);
            Check.NotNull(learned, "b has a direct endpoint for a");
            Check.True(learned.Address.Equals(toldToB.Address), "same router");
            Check.True(learned.Port != toldToB.Port, "but not the port the host told b about: it was learned from an authenticated datagram");
            ExchangeFrames(sim, a, 1, b, 2);
            Check.Equal(0L, host.Overlay.GetCounters().RelayedForOthers, "nothing went through the host");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void SameHome()
        {
            // 1. Two PCs behind one router that cannot loop back: they find each other by their home addresses.
            Sim sim = NatSim(34);
            SimNode host = sim.AddNode("host", "203.0.113.1");
            FakeNatRouter ra = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.PortRestricted, false);
            SimNode a = Behind(sim, "a", ra, "192.168.1.20");
            SimNode c = Behind(sim, "c", ra, "192.168.1.21");
            MiniRoom room = new MiniRoom(sim, host);
            room.Join(a);
            room.Join(c);
            Check.True(host.Overlay.GetObservedEndPoint(1).Address.Equals(host.Overlay.GetObservedEndPoint(2).Address), "the host sees both at the same address");
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.Lan && c.PathTo(1) == LinkPath.Lan; }, 3000), "same home: path 'lan'");
            ExchangeFrames(sim, a, 1, c, 2);
            Check.Equal(0L, host.Overlay.GetCounters().RelayedForOthers, "not through the host");
            Check.True(sim.Log.Contains("Player 2 and Player 3 are connected on the home network"), "logged");
            sim.CloseAll();

            // 2. The same, but the room does not hand out home addresses: only the host is left.
            sim = NatSim(35);
            host = sim.AddNode("host", "203.0.113.1");
            ra = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.PortRestricted, false);
            a = Behind(sim, "a", ra, "192.168.1.20");
            c = Behind(sim, "c", ra, "192.168.1.21");
            room = new MiniRoom(sim, host);
            room.ShareLanEndPoints = false;
            room.Join(a);
            room.Join(c);
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.ViaHost && c.PathTo(1) == LinkPath.ViaHost; }, 9000),
                "no home address and no loop-back on the router: through the host");
            ExchangeFrames(sim, a, 1, c, 2);
            sim.CloseAll();

            // 3. A router that does loop back: direct through the router's outside address.
            sim = NatSim(36);
            host = sim.AddNode("host", "203.0.113.1");
            ra = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.10"), FakeNatKind.PortRestricted, true);
            a = Behind(sim, "a", ra, "192.168.1.20");
            c = Behind(sim, "c", ra, "192.168.1.21");
            room = new MiniRoom(sim, host);
            room.ShareLanEndPoints = false;
            room.Join(a);
            room.Join(c);
            Check.True(sim.RunUntil(delegate { return a.PathTo(2) == LinkPath.Direct && c.PathTo(1) == LinkPath.Direct; }, 3000),
                "a router that loops back: direct");
            ExchangeFrames(sim, a, 1, c, 2);
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }

        private static void HostBehindRouter()
        {
            Sim sim = NatSim(37);
            FakeNatRouter rh = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.30"), FakeNatKind.PortRestricted, false);
            CapturingEnvironment hostEnv = new CapturingEnvironment(rh.CreateEnvironment(IPAddress.Parse("192.168.3.10"), null, null, null));
            SimNode host = sim.AddNode("host", hostEnv);
            SimNode g = sim.AddNode("g", "198.51.100.2");
            FakeNatRouter rb = new FakeNatRouter(sim.Net, IPAddress.Parse("203.0.113.20"), FakeNatKind.PortRestricted, false);
            SimNode b = Behind(sim, "b", rb, "192.168.2.20");
            MiniRoom room = new MiniRoom(sim, host);
            IPEndPoint outside = Ep("203.0.113.30:47820");

            // No port forward: the router throws the HELLO away, the guest hears nothing for 10 s.
            long t0 = sim.Clock.NowMs;
            g.Overlay.BeginJoin(room.Target(outside, Ep("192.168.3.10:47820")), MiniRoom.HelloJson(g));
            Check.True(sim.RunUntil(delegate { return g.Joins.Count == 1; }, 12000), "the join ends");
            Check.Equal(JoinOutcome.NoAnswer, g.Joins[0].Outcome, "no answer through a closed router");
            Check.Equal((long)Proto.JoinTimeoutMs, sim.Clock.NowMs - t0, "after 10 s");
            Check.Equal(0, room.HellosSeen, "the host never saw a HELLO");

            // With the port forwarded (by hand or by UPnP) everyone gets in.
            rh.Forward(47820, hostEnv.Transport);
            Check.Equal(1, room.Join(g, outside, Ep("192.168.3.10:47820")), "g joins through the forwarded port");
            Check.Equal(2, room.Join(b, outside), "b, behind its own router, joins too");
            Check.Equal(LinkPath.Direct, g.PathTo(0), "guest to host: direct");
            Check.True(sim.RunUntil(room.AllPairsVerified, 3000), "everyone connected");
            Check.Equal(LinkPath.Direct, b.PathTo(1), "the two guests punch through b's router");
            Check.Equal(LinkPath.Direct, host.PathTo(2), "host to b");
            ExchangeFrames(sim, g, 1, b, 2);
            ExchangeFrames(sim, host, 0, b, 2);
            Check.True(host.Overlay.SendControl(2, "{\"t\":\"room\"}"), "control to b");
            sim.Run(100);
            Check.Equal(1, b.Controls.Count, "arrives");
            Check.Equal(0L, host.Overlay.GetCounters().RelayedForOthers, "nothing needed the relay");

            // A guest on the host's own home network uses the home address from the invite.
            SimNode h2 = Behind(sim, "h2", rh, "192.168.3.11");
            Check.Equal(3, room.Join(h2, outside, Ep("192.168.3.10:47820")), "a PC in the host's home joins by the home address");
            Check.Equal(LinkPath.Lan, h2.PathTo(0), "path 'lan'");
            Check.True(sim.RunUntil(room.AllPairsVerified, 9000), "and reaches the others");
            sim.CheckNoHandlerFaults();
            sim.CloseAll();
        }
    }
}
