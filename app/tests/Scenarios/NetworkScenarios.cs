using System;
using System.Diagnostics;
using System.Net;

namespace Ddo.Tests
{
    /// <summary>Races over the simulated network: the soak with exact counting, delay, jitter, loss, the relayed pair.</summary>
    public static class NetworkScenarios
    {
        public static LinkImpairment Link(int delayMs, int jitterMs, double lossPercent)
        {
            LinkImpairment i = new LinkImpairment();
            i.DelayMs = delayMs;
            i.JitterMs = jitterMs;
            i.LossPercent = lossPercent;
            return i;
        }

        /// <summary>"lockstep model" line. A formula, not a measurement of the game: nobody has measured how the game waits.</summary>
        public static string Model(DelaySeries delay)
        {
            double p95 = delay.PercentileUs(95) / 1000.0;
            double frame = 1000.0 / 60.0;
            double speed = 100.0 * frame / Math.Max(frame, p95);
            return "model only, not the game: if the game waits for every input, a p95 one-way delay of " + Num.F1(p95)
                + " ms allows about " + Num.F1(speed) + "% speed with no input delay";
        }

        public static void PrintDelay(Scn s, string label, RunTotals t)
        {
            s.Info(label + ": one-way delay p50=" + Num.Ms(t.Delay.PercentileUs(50)) + " p95=" + Num.Ms(t.Delay.PercentileUs(95))
                + " p99=" + Num.Ms(t.Delay.PercentileUs(99)) + " max=" + Num.Ms(t.Delay.MaxUs) + " ms over " + Num.I(t.Delay.Count)
                + " datagrams; longest gap " + Num.Ms(t.LongestGapUs) + " ms; reordered " + Num.I(t.Reordered));
        }

        /// <summary>The counting identities that must hold on any network once it has drained (one console per player).</summary>
        public static void Accounting(Scn s, RigStack[] members, string prefix)
        {
            long gameSent = 0, portFromGame = 0, portToGame = 0, gameReceived = 0, switchToGame = 0;
            long switchFromGame = 0, localRequests = 0, tooBig = 0;
            int badOut = 0, badIn = 0, badSwitchIn = 0, badSwitchOut = 0;
            for (int i = 0; i < members.Length; i++)
            {
                FakeDolphin d = members[i].Game;
                DolphinPortStats p = members[i].Port.GetStats();
                SwitchStats w = members[i].Switch.GetStats();
                gameSent += d.FramesSent;
                portFromGame += p.FramesFromGame;
                portToGame += p.FramesToGame;
                gameReceived += d.FramesReceived;
                long toGame = w.FromPeerDelivered + w.DhcpAnswers + w.GatewayArpAnswers;
                switchToGame += toGame;
                long fromGame = w.FromGameForwarded + w.FromGameDropped;
                switchFromGame += fromGame;
                long local = d.SentDhcp + d.SentGatewayArp;
                localRequests += local;
                tooBig += p.FramesTooBig;
                if (d.FramesSent != p.FramesFromGame) badOut++;
                if (p.FramesToGame != d.FramesReceived) badIn++;
                if (toGame != p.FramesToGame) badSwitchIn++;
                if (fromGame > p.FramesFromGame || fromGame < p.FramesFromGame - local) badSwitchOut++;
            }
            s.Check(prefix + "console_to_port_exact", badOut == 0, "consoles sent " + Num.I(gameSent) + " frames, ports took " + Num.I(portFromGame) + " (" + badOut + " players differ)");
            s.Check(prefix + "port_to_console_exact", badIn == 0, "ports sent " + Num.I(portToGame) + " frames, consoles got " + Num.I(gameReceived) + " (" + badIn + " players differ)");
            s.Check(prefix + "switch_to_port_exact", badSwitchIn == 0, "switches delivered+answered " + Num.I(switchToGame) + ", ports sent " + Num.I(portToGame) + " (" + badSwitchIn + " players differ)");
            s.Check(prefix + "switch_judged_every_frame", badSwitchOut == 0, "switches forwarded+dropped " + Num.I(switchFromGame) + " of " + Num.I(portFromGame)
                + " from the consoles; " + Num.I(localRequests) + " were address requests answered locally (" + badSwitchOut + " players out of range)");
        }

        /// <summary>Per-pair overlay counters. Printed, not judged: the contract does not say whether a duplicate copy counts as a frame sent.</summary>
        public static void PrintOverlayCounters(Scn s, RigStack[] members)
        {
            long sent = 0, received = 0, repeats = 0;
            int pairsDiffer = 0;
            for (int a = 0; a < members.Length; a++)
            {
                for (int b = 0; b < members.Length; b++)
                {
                    if (a == b) continue;
                    LinkStats ab = members[a].Overlay.GetLinkStats(members[b].Slot);
                    LinkStats ba = members[b].Overlay.GetLinkStats(members[a].Slot);
                    if (ab == null || ba == null) continue;
                    sent += ab.FramesSent;
                    received += ba.FramesReceived;
                    repeats += ba.RepeatsDropped;
                    if (ab.FramesSent != ba.FramesReceived) pairsDiffer++;
                }
            }
            s.Info("overlay link counters (not judged): frames sent " + Num.I(sent) + ", received " + Num.I(received) + ", repeats dropped " + Num.I(repeats) + ", pairs that differ " + pairsDiffer);
        }

        // ---- the 10-minute soak --------------------------------------------------------------------------

        public static void Soak(Scn s)
        {
            int players = s.Options.Players;
            int seconds = s.Options.SoakSecondsOrDefault;
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                Stopwatch wall = Stopwatch.StartNew();
                s.Must("room_of_" + players, w.BuildRoom(players, new RoomSettings(), false));
                RoomCreated created = w.HostStack.Created;
                s.Must("race_started", w.StartRace(0));
                long startUs = w.NowUs();
                w.Step(seconds * 1000);
                long raceUs = w.NowUs() - startUs;
                RigStack[] m = w.InRoom;
                RoomSnapshot snap = w.HostStack.Snapshot;
                s.Check("still_racing_at_the_end", m.Length == players && snap != null && snap.Phase == RoomPhase.Racing && snap.Members.Length == players,
                    "players in room " + m.Length + " of " + players + ", " + w.DescribeRoom(w.HostStack));
                w.QuietAndDrain(500);
                RunTotals t = w.CollectRace(m);
                long perPair = raceUs * 60 / 1000000;
                s.Info(players + " players, " + seconds + " s of racing (simulated), " + (players * (players - 1)) + " one-way streams, about " + Num.I(perPair) + " datagrams each; took " + Num.F1(wall.ElapsedMilliseconds / 1000.0) + " s of real time");
                s.Check("every_frame_arrived_once", t.Sent > 0 && t.Unique == t.Sent, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " missing=" + Num.I(t.Missing));
                s.Equal("duplicates_reaching_a_console", 0, t.Duplicates);
                s.Equal("reordered_on_a_clean_network", 0, t.Reordered);
                int wrongCount = 0;
                for (int i = 0; i < t.Pairs.Count; i++) if (Math.Abs(t.Pairs[i].Sent - perPair) > 1) wrongCount++;
                s.Check("each_stream_sent_60_a_second", wrongCount == 0 && t.Pairs.Count == players * (players - 1),
                    t.Pairs.Count + " streams, " + wrongCount + " not within 1 of " + Num.I(perPair));
                PrintDelay(s, "clean network", t);
                s.AtMost("one_way_delay_max_us", t.Delay.MaxUs, 2000, "us");
                s.AtMost("longest_gap_ms", t.LongestGapUs / 1000, 20, "ms");
                Accounting(s, m, "");
                PrintOverlayCounters(s, m);

                long multicastSent = 0, multicastGot = 0, early = 0;
                int notDone = 0, mssMax = -1, tcpMax = 0;
                for (int a = 0; a < m.Length; a++)
                {
                    FakeDolphin d = m[a].Game;
                    multicastSent += d.SentMulticast * (m.Length - 1);
                    early += d.EarlyFrames;
                    FakePeer[] peers = d.Peers;
                    for (int k = 0; k < peers.Length; k++)
                    {
                        multicastGot += peers[k].Discovery.Unique;
                        if (!peers[k].DescriptionDone) notDone++;
                    }
                    mssMax = Math.Max(mssMax, d.LargestMssSeen);
                    tcpMax = Math.Max(tcpMax, d.LargestTcpDataSeen);
                }
                s.Check("discovery_multicast_reached_everyone", multicastGot + early == multicastSent || (early > 0 && multicastGot <= multicastSent),
                    "copies expected " + Num.I(multicastSent) + ", arrived " + Num.I(multicastGot) + ", ignored before an address " + Num.I(early));
                s.Check("tcp_download_worked_and_mss_clamped", notDone == 0 && mssMax > 0 && mssMax <= Proto.TcpMssClamp && tcpMax <= Proto.TcpMssClamp,
                    "unfinished downloads " + notDone + ", largest MSS seen " + mssMax + ", largest TCP segment " + tcpMax + " (limit " + Proto.TcpMssClamp + ")");
                s.Info(Model(t.Delay));
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        // ---- delay and jitter ------------------------------------------------------------------------------

        private static RunTotals RaceOn(Scn s, string label, int players, int raceMs, LinkImpairment link, RoomSettings settings, int drainMs, out RigStack[] members)
        {
            members = null;
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed + label.GetHashCode() % 1000;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                w.Network.SetDefault(link);
                string problem = w.BuildRoom(players, settings, true);
                if (problem == null) problem = w.StartRace(0);
                if (problem != null)
                {
                    s.Check(label + "_race_started", false, problem);
                    return null;
                }
                w.Step(raceMs);
                RigStack[] m = w.InRoom;
                RoomSnapshot snap = w.HostStack.Snapshot;
                int rtt = snap == null ? -1 : snap.WorstRttMs();
                w.QuietAndDrain(drainMs);
                RunTotals t = w.CollectRace(m);
                s.Check(label + "_nobody_dropped", m.Length == players, m.Length + " of " + players + " players still in the room");
                s.Equal(label + "_duplicates_reaching_a_console", 0, t.Duplicates);
                s.Info(label + ": worst round trip shown in the lobby " + rtt + " ms; network lost " + Num.I(w.Network.LostCount) + " of " + Num.I(w.Network.SentCount) + " datagrams");
                Accounting(s, m, label + "_");
                string[] faults = RigFaults.Take();
                s.Check(label + "_no_exceptions_escaped", faults.Length == 0, faults.Length == 0 ? "0" : faults.Length + ", first: " + faults[0]);
                s.Equal(label + "_nothing_sent_to_foreign_address", 0, w.Network.ForeignCount);
                long unexpected = 0;
                for (int i = 0; i < m.Length; i++) unexpected += m[i].Game.UnexpectedFrames + m[i].Game.ChecksumErrors + m[i].Game.AddressConflicts;
                s.Equal(label + "_consoles_saw_only_clean_frames", 0, unexpected);
                members = m;
                // carry the lobby RTT out through the totals' description
                lastRtt = rtt;
                return t;
            }
        }

        private static int lastRtt;

        public static void DelayMatrix(Scn s)
        {
            int players = s.Options.Players;
            int raceMs = s.Options.Full ? 60000 : 10000;
            int[] delays = new int[] { 0, 20, 40, 80 };
            for (int i = 0; i < delays.Length; i++)
            {
                int d = delays[i];
                string label = "delay_" + d + "ms";
                RigStack[] m;
                RunTotals t = RaceOn(s, label, players, raceMs, Link(d, 0, 0), new RoomSettings(), d + 500, out m);
                if (t == null) continue;
                s.Check(label + "_every_frame_arrived_once", t.Sent > 0 && t.Unique == t.Sent, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " missing=" + Num.I(t.Missing));
                PrintDelay(s, label, t);
                s.Between(label + "_one_way_p50_ms", t.Delay.PercentileUs(50) / 1000.0, Math.Max(1, d), d + 2, "ms");
                s.Between(label + "_one_way_max_ms", t.Delay.MaxUs / 1000.0, Math.Max(1, d), d + 3, "ms");
                s.Equal(label + "_reordered", 0, t.Reordered);
                s.Between(label + "_lobby_round_trip_ms", lastRtt, 2 * d, 2 * d + 8, "ms");
                s.AtMost(label + "_longest_gap_ms", t.LongestGapUs / 1000, 20, "ms");
                s.Info(label + ": " + Model(t.Delay));
            }

            // jitter, with the network also duplicating and reordering a little
            LinkImpairment rough = Link(40, 15, 0);
            rough.DuplicatePercent = 1;
            rough.ReorderPercent = 1;
            RigStack[] members;
            RunTotals j = RaceOn(s, "jitter_40_15ms", players, raceMs, rough, new RoomSettings(), 700, out members);
            if (j != null)
            {
                s.Check("jitter_40_15ms_every_frame_arrived_once", j.Sent > 0 && j.Unique == j.Sent, "sent=" + Num.I(j.Sent) + " arrived=" + Num.I(j.Unique) + " missing=" + Num.I(j.Missing));
                PrintDelay(s, "jitter_40_15ms", j);
                s.Between("jitter_40_15ms_one_way_p50_ms", j.Delay.PercentileUs(50) / 1000.0, 41, 56, "ms");
                s.Between("jitter_40_15ms_one_way_p99_ms", j.Delay.PercentileUs(99) / 1000.0, 41, 56 + 56, "ms");
                s.AtMost("jitter_40_15ms_longest_gap_ms", j.LongestGapUs / 1000, Proto.MaxStallMs, "ms");
                s.Info("jitter_40_15ms: " + Model(j.Delay));
            }
        }

        // ---- loss, with and without duplicate-send ---------------------------------------------------------

        public static void LossMatrix(Scn s)
        {
            int players = s.Options.Players;
            int raceMs = s.Options.Full ? 60000 : 10000;
            double[] losses = new double[] { 1, 3 };
            for (int i = 0; i < losses.Length; i++)
            {
                for (int dup = 0; dup < 2; dup++)
                {
                    double p = losses[i];
                    string label = "loss_" + (int)p + "pct_" + (dup == 1 ? "dup_on" : "dup_off");
                    RoomSettings settings = new RoomSettings();
                    settings.DuplicateSend = dup == 1;
                    RigStack[] m;
                    RunTotals t = RaceOn(s, label, players, raceMs, Link(20, 0, p), settings, 600, out m);
                    if (t == null) continue;
                    double expected = dup == 1 ? 100.0 - p * p / 100.0 : 100.0 - p;
                    double tolerance = dup == 1 ? 0.25 : 0.6;
                    PrintDelay(s, label, t);
                    s.Info(label + ": delivered " + Num.F3(t.DeliveryPercent) + "% of " + Num.I(t.Sent) + " (theory " + Num.F3(expected) + "%), worst stream " + Num.F2(t.WorstPairDeliveryPercent) + "%");
                    s.Between(label + "_delivery_percent", t.DeliveryPercent, expected - tolerance, Math.Min(100.0, expected + tolerance), "%");
                    if (dup == 1) s.Check(label + "_better_than_single_send", t.DeliveryPercent > 100.0 - p + 0.3, Num.F3(t.DeliveryPercent) + "% against " + Num.F1(100.0 - p) + "% without duplicates");
                }
            }
        }

        // ---- one pair that cannot reach each other directly ------------------------------------------------

        public static void RelayPair(Scn s)
        {
            int players = Math.Max(3, Math.Min(s.Options.Players, 5));
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                w.Network.SetDefault(Link(10, 0, 0));
                // players 2 and 3 (the first two guests) cannot punch through to each other
                IPAddress a = RigAddress.SimInternet(1);
                IPAddress b = RigAddress.SimInternet(2);
                w.Network.SetBlocked(a, b, true);
                s.Must("room_of_" + players, w.BuildRoom(players, new RoomSettings(), false));
                RigStack host = w.HostStack;
                RigStack ga = w.Stacks[1];
                RigStack gb = w.Stacks[2];
                RoomSnapshot snap = host.Snapshot;
                LinkPath path = snap.PairPath(ga.Slot, gb.Slot);
                s.Check("blocked_pair_goes_through_host", path == LinkPath.ViaHost, "lobby shows the pair as " + path + " (" + NetText.PathWord(path) + ")");
                int others = 0, othersDirect = 0;
                for (int i = 0; i < snap.Members.Length; i++)
                {
                    for (int k = i + 1; k < snap.Members.Length; k++)
                    {
                        int x = snap.Members[i].Slot, y = snap.Members[k].Slot;
                        if ((x == ga.Slot && y == gb.Slot) || (x == gb.Slot && y == ga.Slot)) continue;
                        others++;
                        LinkPath p = snap.PairPath(x, y);
                        if (p == LinkPath.Direct || p == LinkPath.Lan) othersDirect++;
                    }
                }
                s.Check("other_pairs_stay_direct", others == othersDirect, othersDirect + " of " + others + " other pairs direct");
                s.Must("race_started", w.StartRace(0));
                w.Step(s.Options.Full ? 60000 : 10000);
                RigStack[] m = w.InRoom;
                w.QuietAndDrain(600);
                RunTotals t = w.CollectRace(m);
                s.Check("every_frame_arrived_once", t.Sent > 0 && t.Unique == t.Sent, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " missing=" + Num.I(t.Missing));
                PairResult ab = t.Find(ga.Slot, gb.Slot);
                PairResult ba = t.Find(gb.Slot, ga.Slot);
                PairResult ha = t.Find(host.Slot, ga.Slot);
                s.Check("relayed_pair_complete", ab != null && ba != null && ab.Sent > 0 && ab.Unique == ab.Sent && ba.Unique == ba.Sent,
                    ab == null || ba == null ? "no data" : "one way " + ab.Unique + "/" + ab.Sent + ", other way " + ba.Unique + "/" + ba.Sent);
                if (ab != null && ha != null && ab.Delay.Count > 0 && ha.Delay.Count > 0)
                {
                    s.Between("relayed_one_way_p50_ms", ab.Delay.PercentileUs(50) / 1000.0, 20, 24, "ms");
                    s.Between("direct_one_way_p50_ms", ha.Delay.PercentileUs(50) / 1000.0, 10, 12, "ms");
                }
                OverlayCounters hc = host.Overlay.GetCounters();
                long[] direct = w.Network.GetPairCounters(a, b);
                s.AtLeast("host_relayed_datagrams", hc.RelayedForOthers, ab == null ? 1 : ab.Sent, "datagrams");
                s.Equal("host_refused_no_relay", 0, hc.RelayRefused);
                s.Info("the blocked pair tried the direct path " + Num.I(direct[0]) + " times (all blocked: " + Num.I(direct[2]) + "); the host carried " + Num.I(hc.RelayedForOthers) + " datagrams for them");
                Accounting(s, m, "");
                s.CleanWorld(w, Scn.Secrets(host.Created));
            }
        }
    }
}
