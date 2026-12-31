using System;
using System.Collections.Generic;

namespace Ddo.Tests
{
    /// <summary>
    /// The same stacks in real time: real UDP sockets on 127.x.y.z between the overlays, a real UDP
    /// game cable between each Dolphin port and its fake Dolphin. Times here depend on how busy this
    /// PC is, so they are printed and only judged with -strict-timing.
    /// </summary>
    public static class SocketScenarios
    {
        private static void JudgeTiming(Scn s, string label, RunTotals t, double p99LimitMs)
        {
            NetworkScenarios.PrintDelay(s, label, t);
            if (s.Options.StrictTiming)
            {
                s.Between(label + "_one_way_p99_ms", t.Delay.PercentileUs(99) / 1000.0, 0, p99LimitMs, "ms");
                s.AtMost(label + "_longest_gap_ms", t.LongestGapUs / 1000, Proto.MaxStallMs, "ms");
            }
            else
            {
                s.Info(label + ": timing not judged on a shared PC (longest gap " + Num.Ms(t.LongestGapUs) + " ms against the " + Proto.MaxStallMs + " ms limit); run with -strict-timing on a quiet PC to judge it");
            }
        }

        public static void EightStacks(Scn s)
        {
            int players = s.Options.Players;
            int seconds = s.Options.LiveSecondsOrDefault;
            WorldOptions o = new WorldOptions();
            o.Mode = RigMode.Sockets;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                s.Must("room_of_" + players + "_over_real_sockets", w.BuildRoom(players, new RoomSettings(), false));
                RigStack host = w.HostStack;
                RoomCreated created = host.Created;
                RoomSnapshot snap = host.Snapshot;
                s.Info("lobby shows worst round trip " + snap.WorstRttMs() + " ms; host path to first guest: " + snap.PairPath(0, 1));
                s.Must("race_started", w.StartRace(0));
                long t0 = w.NowUs();
                w.Step(seconds * 1000);
                long raceUs = w.NowUs() - t0;
                RigStack[] m = w.InRoom;
                RoomSnapshot end = host.Snapshot;
                s.Check("still_racing_at_the_end", m.Length == players && end != null && end.Phase == RoomPhase.Racing, w.DescribeRoom(host));
                w.QuietAndDrain(600);
                RunTotals t = w.CollectRace(m);
                long perPair = raceUs * 60 / 1000000;
                long low = long.MaxValue, high = 0;
                for (int i = 0; i < t.Pairs.Count; i++)
                {
                    low = Math.Min(low, t.Pairs[i].Sent);
                    high = Math.Max(high, t.Pairs[i].Sent);
                }
                s.Info(players + " players, " + seconds + " s of racing in real time, " + t.Pairs.Count + " one-way streams");
                s.Check("each_stream_sent_about_60_a_second", t.Pairs.Count == players * (players - 1) && low >= perPair * 85 / 100 && high <= perPair * 105 / 100 + 2,
                    "per stream " + Num.I(low) + " to " + Num.I(high) + " datagrams, 60 a second would be " + Num.I(perPair));
                s.Check("nearly_everything_arrived", t.Sent > 0 && t.DeliveryPercent >= 99.9, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " missing=" + Num.I(t.Missing) + " (" + Num.F3(t.DeliveryPercent) + "%)");
                s.Equal("duplicates_reaching_a_console", 0, t.Duplicates);
                JudgeTiming(s, "real_sockets", t, 20);
                NetworkScenarios.Accounting(s, m, "");
                NetworkScenarios.PrintOverlayCounters(s, m);
                int mss = -1;
                for (int i = 0; i < m.Length; i++) mss = Math.Max(mss, m[i].Game.LargestMssSeen);
                s.Check("tcp_mss_clamped", mss > 0 && mss <= Proto.TcpMssClamp, "largest MSS a console saw: " + mss);

                host.Leave();
                bool closed = w.WaitUntil(delegate
                {
                    for (int i = 0; i < m.Length; i++) if (m[i].InRoom) return false;
                    return true;
                }, 5000);
                s.Check("host_closing_ends_the_room", closed, closed ? "all players out" : "some player is still in the room");
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        public static void TwoRooms(Scn s)
        {
            WorldOptions o = new WorldOptions();
            o.Mode = RigMode.Sockets;
            o.OnePc = true;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                RigStack hostA, hostB;
                const int perRoom = 4;
                s.Must("two_rooms_on_one_loopback_address", RoomScenarios.BuildTwoRooms(w, perRoom, out hostA, out hostB));
                RigStack[] all = w.Stacks;
                HashSet<int> ports = new HashSet<int>();
                for (int i = 0; i < all.Length; i++) ports.Add(all[i].Overlay.LocalEndPoint.Port);
                s.Check("eight_programs_share_one_address", ports.Count == all.Length, ports.Count + " different overlay ports for " + all.Length + " programs on one address");
                s.Must("both_races_started", RoomScenarios.StartTwoRooms(w, hostA, hostB, perRoom));
                w.Step(Math.Max(4, s.Options.LiveSecondsOrDefault - 1) * 1000);
                w.QuietAndDrain(600);
                List<RigStack> a = new List<RigStack>(), b = new List<RigStack>();
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i].Name.StartsWith("HostA", StringComparison.Ordinal) || all[i].Name.StartsWith("A", StringComparison.Ordinal)) a.Add(all[i]);
                    else b.Add(all[i]);
                }
                RoomScenarios.JudgeTwoRooms(s, w, a.ToArray(), b.ToArray(), false);
                s.CleanWorld(w, new string[] { hostA.Created.Code, hostA.Created.Invite, hostB.Created.Code, hostB.Created.Invite });
            }
        }

        public static void LiveImpaired(Scn s)
        {
            int players = Math.Min(4, s.Options.Players);
            int seconds = s.Options.LiveSecondsOrDefault;
            WorldOptions o = new WorldOptions();
            o.Mode = RigMode.LiveImpaired;
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                w.Network.SetDefault(NetworkScenarios.Link(40, 5, 1));
                s.Must("room_of_" + players + "_in_real_time_on_a_40ms_1pct_network", w.BuildRoom(players, new RoomSettings(), false));
                RoomCreated created = w.HostStack.Created;
                s.Must("race_started", w.StartRace(0));
                w.Step(seconds * 1000);
                RigStack[] m = w.InRoom;
                w.QuietAndDrain(800);
                RunTotals t = w.CollectRace(m);
                s.Check("nobody_dropped", m.Length == players, m.Length + " of " + players + " players in the room");
                s.Check("duplicate_send_hides_the_loss", t.Sent > 0 && t.DeliveryPercent >= 99.5, Num.F3(t.DeliveryPercent) + "% of " + Num.I(t.Sent) + " arrived over a network that lost " + Num.I(w.Network.LostCount) + " of " + Num.I(w.Network.SentCount) + " datagrams");
                s.Equal("duplicates_reaching_a_console", 0, t.Duplicates);
                NetworkScenarios.PrintDelay(s, "40 ms +/-5 ms, 1% loss, real time", t);
                if (s.Options.StrictTiming) s.Between("one_way_p50_ms", t.Delay.PercentileUs(50) / 1000.0, 40, 60, "ms");
                s.Info(NetworkScenarios.Model(t.Delay));
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }
    }
}
