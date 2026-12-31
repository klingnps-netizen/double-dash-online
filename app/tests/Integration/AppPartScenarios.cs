using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Ddo.App;

namespace Ddo.Tests.Integration
{
    /// <summary>Small parts of the app layer on their own: no sockets, no threads, a clock that only the test moves.</summary>
    public static class AppPartScenarios
    {
        public static void Register()
        {
            RigMain.AddExtra("app_screen_lines", ScreenLines, false);
            RigMain.AddExtra("app_screen_pace", ScreenPace, false);
            RigMain.AddExtra("app_build_number", BuildNumbers, false);
        }

        private static readonly string[] shortNames = new string[] { "Ann", "Ben", "Cy", "Dee", "Eve", "Fay", "Gus", "Hal" };

        private static ScreenFacts Facts(RoomPhase phase, int me, string[] names, params GameStage[] stages)
        {
            ScreenFacts f = new ScreenFacts();
            f.Room = new RoomSnapshot();
            f.Room.Phase = phase;
            f.Room.MySlot = me;
            f.Room.Members = new RoomMember[stages.Length];
            for (int i = 0; i < stages.Length; i++)
            {
                f.Room.Members[i] = new RoomMember();
                f.Room.Members[i].Slot = i;
                f.Room.Members[i].Name = names[i];
                f.Room.Members[i].Stage = stages[i];
            }
            if (me == 0) f.Code = "ABCD-EFGH-JKMN";
            return f;
        }

        /// <summary>The standing line says what comes next, for everybody, in every situation - and fits on a line.</summary>
        private static void ScreenLines(Scn s)
        {
            const GameStage off = GameStage.NotRunning, title = GameStage.Booted, waiting = GameStage.AskedForAddress, looking = GameStage.Searching, linked = GameStage.Linked, racing = GameStage.Racing;
            const RoomPhase lobby = RoomPhase.Lobby, linking = RoomPhase.Linking, race = RoomPhase.Racing;
            string[] n = shortNames;

            ScreenFacts f = Facts(lobby, 0, n, title);
            Line(s, "host_at_the_title", f, "ABCD-EFGH-JKMN", "Alt+Tab", "ONLINE RACE");
            f.Code = null;
            Line(s, "host_without_a_code", f, "Alt+Tab", "invite");
            Line(s, "host_alone_and_ready", Facts(lobby, 0, n, waiting), "ABCD-EFGH-JKMN", "Alt+Tab", "for your friends");
            f = Facts(lobby, 1, n, waiting, title);
            f.Code = null;
            Line(s, "guest_at_the_title", f, "Press START, then choose ONLINE RACE", "Alt+Tab");
            Line(s, "waiting_for_others", Facts(lobby, 1, n, waiting, waiting, title), Texts.OsdWaiting(2, 3));
            Line(s, "host_waiting_for_others", Facts(lobby, 0, n, waiting, waiting, title), Texts.OsdWaiting(2, 3));
            f = Facts(lobby, 0, n, waiting, waiting, title);
            f.MayStart = true;
            Line(s, "host_may_start_without_one", f, "Cy is not ready", "Alt+Tab", "START RACE");
            f = Facts(lobby, 0, n, waiting, waiting);
            f.MayStart = true;
            Line(s, "everyone_ready_host", f, "Everyone is ready", "Alt+Tab", "START RACE");
            Line(s, "everyone_ready_guest", Facts(lobby, 1, n, waiting, waiting), "Everyone is ready", "host starts");
            f = Facts(lobby, 1, n, waiting, waiting);
            f.Room.WhyNotStart = Texts.StillConnecting("Ann", "Ben");
            Line(s, "ready_but_not_connected", f, Texts.StillConnecting("Ann", "Ben"));

            Line(s, "linking_host", Facts(linking, 0, n, linked, linked, looking), "2/3", "3 games are connected", "Press START when");
            Line(s, "linking_guest", Facts(linking, 1, n, linked, linked, looking), "2/3", "the host presses START");
            Line(s, "all_linked_host", Facts(linking, 0, n, linked, linked, linked), "Everyone is connected", "Press START", "only you");
            Line(s, "all_linked_guest", Facts(linking, 2, n, linked, linked, linked), "Everyone is connected", "host presses START");
            Line(s, "linked_but_one_gone_host", Facts(linking, 0, n, linked, linked, off), "2/3 connected", "Cy is missing", "race without them");
            Line(s, "linked_but_one_gone_guest", Facts(linking, 1, n, linked, linked, title), "Cy is missing", "host presses START");
            Line(s, "still_at_the_title_while_they_link", Facts(linking, 2, n, linked, linked, title), "Choose ONLINE RACE now");
            Line(s, "all_have_quit_and_are_back_in", Facts(race, 0, n, linked, linked, linked), "Everyone is connected", "Press START");

            f = Facts(race, 1, n, racing, racing);
            f.InSession = true;
            Same(s, "nothing_in_a_race", null, GameScreen.Standing(f));
            Same(s, "nothing_while_my_game_follows", null, GameScreen.Standing(Facts(race, 1, n, racing, linked)));
            f = Facts(race, 2, n, racing, racing, looking);
            f.LeftOut = true;
            Line(s, "left_out", f, "without your game", "join in after Back to lobby");
            f.WasIn = true;
            Line(s, "dropped_out", f, "Your game is out of this race", "join in after Back to lobby");
            f = Facts(race, 0, n, title, racing, racing);
            f.LeftOut = f.WasIn = true;
            Line(s, "host_dropped_out", f, "Your game is out of this race", "Back to lobby (in the app) ends their race");
            f = Facts(lobby, 5, n, waiting, waiting);
            Same(s, "nothing_when_i_am_not_in_the_picture", null, GameScreen.Standing(f));

            // The longest names, eight players, everybody in any stage: no line may be cut.
            string[] longest = new string[8];
            for (int i = 0; i < 8; i++) longest[i] = new string((char)('A' + i), Proto.MaxNameLength);
            Random r = new Random(5);
            int cut = 0, lines = 0;
            string example = "";
            for (int k = 0; k < 20000; k++)
            {
                GameStage[] stages = new GameStage[1 + r.Next(8)];
                for (int i = 0; i < stages.Length; i++) stages[i] = (GameStage)r.Next(6);
                f = Facts((RoomPhase)r.Next(3), r.Next(stages.Length), longest, stages);
                f.MayStart = r.Next(2) == 0;
                f.LeftOut = r.Next(4) == 0;
                f.WasIn = r.Next(2) == 0;
                f.InSession = r.Next(8) == 0;
                if (r.Next(4) == 0) f.Room.WhyNotStart = Texts.StillConnecting(longest[0], longest[1]);
                string line = GameScreen.Standing(f);
                if (line == null) continue;
                lines++;
                if (line.EndsWith(".", StringComparison.Ordinal) || line.IndexOf("Waiting for the others", StringComparison.Ordinal) >= 0) continue;
                cut++;
                example = line;
            }
            s.Check("every_line_fits", cut == 0 && lines > 10000, lines + " lines, " + cut + " cut " + example);
        }

        private static void Line(Scn s, string what, ScreenFacts f, params string[] words)
        {
            string line = GameScreen.Standing(f);
            bool ok = line != null && line.Length <= GameScreen.MaxLine;
            for (int i = 0; ok && i < words.Length; i++) ok = line.IndexOf(words[i], StringComparison.Ordinal) >= 0;
            if (ok && f.Room.MySlot != 0) ok = line.IndexOf("ABCD", StringComparison.Ordinal) < 0;
            s.Check(what, ok, "\"" + line + "\"");
        }

        /// <summary>One line a second at most, news first, and the standing line again once Dolphin has taken it away.</summary>
        private static void ScreenPace(Scn s)
        {
            GameScreen g = new GameScreen();
            List<string> sent = new List<string>();
            List<long> at = new List<long>();
            string wanted = "A";
            for (long now = 0; now < 60000; now += 250)
            {
                if (now == 5000) { g.Tell("news 1"); g.Tell("news 2"); }
                if (now == 20000) wanted = "B";
                if (now == 40000) wanted = null;
                if (now == 50000) wanted = "B";
                string line = g.Next(wanted, now);
                if (line == null) continue;
                sent.Add(line);
                at.Add(now);
            }
            Same(s, "order", "A,news 1,news 2,A,B,B,B", string.Join(",", sent.ToArray()));
            long closest = long.MaxValue;
            for (int i = 1; i < at.Count; i++) closest = Math.Min(closest, at[i] - at[i - 1]);
            s.AtLeast("time_between_two_lines", closest, Proto.DolphinOsdMinIntervalMs, "ms");

            g.Clear();
            g.Tell(Texts.RaceNeedsHostToEnd);
            List<string> parts = new List<string>();
            for (long now = 100000; now < 110000; now += 250)
            {
                string line = g.Next(null, now);
                if (line != null) parts.Add(line);
            }
            bool fit = parts.Count == 2;
            for (int i = 0; i < parts.Count; i++) if (parts[i].Length > GameScreen.MaxLine) fit = false;
            s.Check("a_long_sentence_is_cut_between_words", fit && string.Join(" ", parts.ToArray()) == Texts.RaceNeedsHostToEnd, string.Join(" | ", parts.ToArray()));

            g.Clear();
            for (int i = 0; i < 40; i++) g.Tell("n" + i);
            string first = g.Next(null, 200000);
            Same(s, "old_news_are_dropped", "n28", first);
            g.Clear();
            g.Tell("Ren\u00e9 joined.");
            Same(s, "accents_become_plain_letters", "Rene joined.", g.Next(null, 300000));
        }

        private static void Same(Scn s, string what, string expected, string actual)
        {
            s.Check(what, expected == actual, "\"" + actual + "\"");
        }

        private static void BuildNumbers(Scn s)
        {
            string exe = Assembly.GetExecutingAssembly().Location;
            DateTime? built = BuildNumber.BuiltAt(exe);
            s.Check("the_program_knows_when_it_was_built", built != null && Math.Abs((File.GetLastWriteTimeUtc(exe) - built.Value).TotalMinutes) < 3, built == null ? "unknown" : built.Value.ToString("u"));
            s.Check("version_text", built != null && BuildNumber.Text == Proto.AppVersion + " (build " + built.Value.ToString("yyyyMMdd.HHmm") + ")", BuildNumber.Text);
            string junk = Path.Combine(Path.GetTempPath(), "ddo-build-" + Guid.NewGuid().ToString("N") + ".bin");
            try
            {
                File.WriteAllBytes(junk, new byte[200]);
                s.Check("another_file_has_no_build_time", BuildNumber.BuiltAt(junk) == null, "");
            }
            finally
            {
                File.Delete(junk);
            }
        }
    }
}
