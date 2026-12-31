using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Ddo.App;

namespace Ddo.Tests.Integration
{
    /// <summary>
    /// Whole matches behind real AppControllers, with consoles that speak the game's race protocol
    /// (RaceConsole): the way to the start, a race, and everything that can go wrong on the way, seen
    /// from every player's app. The race code (NetL2's RaceSite), the room's phases and the
    /// controller's decisions about who is still in only work together, and only here they do.
    /// Real time on loopback sockets; every scenario takes 15 to 50 seconds.
    /// </summary>
    public static class RaceScenarios
    {
        private const int Ann = RaceParty.Ann, Ben = RaceParty.Ben, Cy = RaceParty.Cy, Dee = RaceParty.Dee, Eve = RaceParty.Eve, Fay = RaceParty.Fay, Gus = RaceParty.Gus, Hal = RaceParty.Hal;

        public static void Register()
        {
            RigMain.AddExtra("race_match_after_match", MatchAfterMatch, true);
            RigMain.AddExtra("race_somebody_drops", SomebodyDrops, true);
            RigMain.AddExtra("race_drop_on_the_way_in", DropOnTheWayIn, true);
            RigMain.AddExtra("race_hang_on_the_way_in", HangOnTheWayIn, true);
            RigMain.AddExtra("race_back_out_before_start", BackOutBeforeStart, true);
            RigMain.AddExtra("race_quit_inside_the_game", QuitInsideTheGame, true);
            RigMain.AddExtra("race_begun_without_one", BegunWithoutOne, true);
            RigMain.AddExtra("race_fresh_games_in_the_lobby", FreshGamesInTheLobby, true);
            RigMain.AddExtra("race_several_drops", SeveralDrops, true);
            RigMain.AddExtra("race_short_outage", ShortOutage, true);
            RigMain.AddExtra("race_start_without_one", StartWithoutOne, true);
            RigMain.AddExtra("race_game_port_taken", GamePortTaken, true);
        }

        private static bool Wait(Func<bool> done, int ms) { return AppTest.Wait(done, ms); }

        private static int Warnings(RaceParty p)
        {
            int count = 0;
            for (int i = 0; i < p.Count; i++)
            {
                UiMessage[] all = p.Seats[i].Messages;
                for (int k = 0; k < all.Length; k++) if (all[k].Kind == UiMessageKind.Warning || all[k].Kind == UiMessageKind.Error) count++;
            }
            return count;
        }

        // =============================================================================================
        //  when everything goes right
        // =============================================================================================

        /// <summary>
        /// Room, link screen, race, back to the lobby, the next match. The app's window is covered by the
        /// game, so the game's own screen has to say what comes next at every step.
        /// </summary>
        private static void MatchAfterMatch(Scn s)
        {
            RaceTrial.RunTogether(s, new RaceTrial("", 3, delegate(RaceParty p)
            {
                p.Room();
                p.WaitForTitle(p.Everybody());
                string code = p.Host.Status.RoomCode;
                p.Check("hosts_screen_shows_the_code_and_the_way_back", Wait(delegate { return p.Game(Ann).ScreenSaid(code) && p.Game(Ann).ScreenSaid("Alt+Tab"); }, 4000), Screen(p, Ann, code));
                p.Check("guests_screen_says_what_to_choose", Wait(delegate { return p.Game(Ben).ScreenSaid("ONLINE RACE") && !p.Game(Ben).ScreenSaid(code); }, 4000), Screen(p, Ben, code));
                p.ChooseOnlineRace(Ann, Ben);
                p.Check("screen_counts_who_is_ready", Wait(delegate { return p.Game(Ben).ScreenSaid(Texts.OsdWaiting(2, 3)); }, 5000), Screen(p, Ben, code));
                p.ChooseOnlineRace(Cy);
                p.Check("hosts_screen_says_press_start_race", Wait(delegate { return p.Game(Ann).ScreenSaid("START RACE"); }, 5000), Screen(p, Ann, code));
                p.StartMatch();
                p.Linked(p.Everybody());

                // Five seconds on "3 systems connected": packets every frame, but nobody has pressed START.
                Thread.Sleep(5000);
                p.Check("nobody_races_before_start_is_pressed", p.AllInPhase(RoomPhase.Linking) && p.Stage(Ann) == GameStage.Linked && p.Stage(Ben) == GameStage.Linked && p.Stage(Cy) == GameStage.Linked, p.Now());
                p.Check("host_told_to_press_start", p.Game(Ann).ScreenSaid("ress START") && p.Host.Heard(AppTexts.HostPressesStart), Screen(p, Ann, code));
                p.Check("guests_told_the_host_does_it", p.Game(Ben).ScreenSaid("he host presses START") && p.Seats[Cy].Heard(AppTexts.GuestWaitsForStart), Screen(p, Ben, code));

                p.Need(p.Game(Ann).PressStart(), "START accepted");
                p.Check("then_it_is_a_race", Wait(delegate { return p.AllInPhase(RoomPhase.Racing) && p.Stage(Ann) == GameStage.Racing && p.Stage(Ben) == GameStage.Racing && p.Stage(Cy) == GameStage.Racing; }, 5000), p.Now());
                p.InRace(1, p.Everybody());
                p.RacesOn("full_speed", 0.5, 4, p.Everybody());
                p.SameRace("same_race_everywhere", 0, p.Everybody());
                p.Check("nobody_was_warned_about_anything", Warnings(p) == 0, Warnings(p) + " warnings");

                int launches = p.Host.Engine.Launches;
                p.Host.App.ReturnToLobby();
                p.EverybodyIsReadyForTheNextMatch("fresh_games_in_the_lobby", launches);
                p.Race(Ben);
                p.RacesOn("second_match_runs", 0.5, 2, p.Everybody());
                p.SameRace("second_match_is_the_same_race", 0, p.Everybody());
                p.Check("every_game_started_twice", p.AllLaunched(2) && p.Host.Engine.LaunchesWhileAlive == 0, p.Launches());
                bool quiet = true;
                for (int i = 0; i < p.Count; i++) if (p.Seats[i].Engine.MemoryLog.Contains(code) || p.Seats[i].Engine.MemoryLog.Contains(code.Replace("-", ""))) quiet = false;
                p.Check("the_code_is_not_in_the_logs", quiet, "");
            }));
        }

        private static string Screen(RaceParty p, int who, string code)
        {
            RaceConsole g = p.Game(who);
            return p.Name(who) + "'s screen: " + (g == null ? "(no game)" : "\"" + string.Join("\" \"", g.Screen).Replace(code, "(the code)") + "\"");
        }

        // =============================================================================================
        //  somebody drops
        // =============================================================================================

        /// <summary>In a race: a guest's game closes, the host's game closes, the player who pressed START leaves.</summary>
        private static void SomebodyDrops(Scn s)
        {
            RaceTrial.RunTogether(s,
                new RaceTrial("guests_game", 3, delegate(RaceParty p) { GameCloses(p, Cy); }),
                new RaceTrial("hosts_game", 3, delegate(RaceParty p) { GameCloses(p, Ann); }),
                new RaceTrial("starter_leaves", 4, delegate(RaceParty p)
                {
                    p.Configure = delegate(int who, RaceConsole c) { c.RaceFramesEach = 480; c.RacesLeft = 5; };
                    p.Room();
                    p.Race(Ben);
                    p.ClearMessages();
                    p.Seats[Ben].App.LeaveRoom();
                    p.RacesOn("the_others_race_on", 2.5, 2, Ann, Cy, Dee);
                    p.Check("they_are_told", p.Seats[Cy].Heard(Texts.RaceGoesOnLeft("Ben")) && p.Host.Heard(Texts.RaceGoesOnLeft("Ben")), "");
                    p.Check("on_the_games_screen_too", p.Game(Cy).ScreenSaid("Ben left."), Screen(p, Cy, "-"));
                    p.InRace(2, Ann, Cy, Dee);
                    p.RacesOn("the_next_race_runs_too", 0.5, 2, Ann, Cy, Dee);
                    p.SameRace("same_race_everywhere", 0, Ann, Cy, Dee);
                    p.SameRace("same_next_race_everywhere", 1, Ann, Cy, Dee);
                    p.Check("nobodys_game_was_closed", p.Phase(Ann) == RoomPhase.Racing && p.AllLaunched(1, Ben), p.Launches());
                }));
        }

        private static void GameCloses(RaceParty p, int victim)
        {
            int[] rest = p.AllBut(victim);
            p.Room();
            p.Race(Ann);
            p.ClearMessages();
            p.Seats[victim].Engine.Crash();
            p.RacesOn("the_others_race_on", 2.5, 3, rest);
            p.SameRace("same_race_everywhere", 0, rest);
            string says = Texts.RaceGoesOnGameClosed(p.Name(victim));
            p.Check("they_are_told_once", p.Seats[rest[0]].TimesHeard(says) == 1 && p.Seats[rest[1]].TimesHeard(says) == 1, "");
            p.Check("on_the_games_screen_too", p.Game(rest[0]).ScreenSaid(says), Screen(p, rest[0], "-"));
            p.Check("the_room_still_races", p.AllInPhase(RoomPhase.Racing), p.Now());

            // Much later the host presses "Back to lobby": the game that had closed starts again as well.
            Thread.Sleep(6000);
            p.Host.App.ReturnToLobby();
            p.EverybodyIsReadyForTheNextMatch("fresh_games_for_everybody", 1);
            p.Race(Ann);
            p.RacesOn("next_match_with_everybody", 0.5, 1.5, p.Everybody());
        }

        /// <summary>A guest's or the host's game closes in the menus, at each step of the loading screen, and on the one between two races.</summary>
        private static void DropOnTheWayIn(Scn s)
        {
            string[] steps = new string[] { "menu", "to-sleep", "loading", "waking", "between-races" };
            for (int half = 0; half < 2; half++)
            {
                List<RaceTrial> trials = new List<RaceTrial>();
                for (int k = 0; k < steps.Length; k++)
                {
                    trials.Add(OnTheWayIn((k + half) % 2 == 0 ? Ann : Cy, steps[k], false));
                }
                RaceTrial.RunTogether(s, trials.ToArray());
            }
        }

        /// <summary>
        /// The same with a game that does not close but stands still for good. It takes its own app six seconds to be
        /// sure of that, ten on a loading screen, and the others' games give up by themselves after fifteen.
        /// </summary>
        private static void HangOnTheWayIn(Scn s)
        {
            RaceTrial.RunTogether(s, OnTheWayIn(Ann, "loading", true), OnTheWayIn(Cy, "loading", true), OnTheWayIn(Ann, "between-races", true), OnTheWayIn(Cy, "menu", true));
        }

        private static RaceTrial OnTheWayIn(int victim, string step, bool hangs)
        {
            int race = step == "between-races" ? 2 : 1;             // the race they are on their way to
            string script = step == "between-races" ? "loading" : step;
            return new RaceTrial((victim == Ann ? "host_" : "guest_") + step.Replace('-', '_'), 3, delegate(RaceParty p)
            {
                p.Configure = delegate(int who, RaceConsole c) { c.MenuFrames = 90; c.LoadSeconds = 0.8; c.RaceFramesEach = 300; c.RacesLeft = 4; };
                p.Room();
                p.LinkAll();
                Thread.Sleep(1200);
                p.ClearMessages();
                RaceConsole v = p.Game(victim);
                p.Need(p.Game(Ann).PressStart(), "START accepted");
                bool caught = false;
                while (!caught && v.RacesStarted < race)
                {
                    Thread.Sleep(1);
                    caught = v.Script == script && v.RacesStarted == race - 1;
                }
                p.Need(caught, "caught in the step '" + step + "'");
                if (hangs) v.Freeze(3600);
                else p.Seats[victim].Engine.Crash();
                Stopwatch w = Stopwatch.StartNew();
                int[] rest = p.AllBut(victim);
                bool all = Wait(delegate { return AllIn(p, race, 60, rest); }, hangs ? 20000 : 12000);
                p.Check("the_others_get_into_the_race", all, "after " + Num.F1(w.Elapsed.TotalSeconds) + " s; " + p.Now());
                p.RacesOn("and_race", 0, 1.5, rest);
                p.SameRace("same_race_everywhere", race - 1, rest);
                p.Check("and_into_the_next_one", Wait(delegate { return AllIn(p, race + 1, 40, rest); }, 15000), p.Now());
                p.SameRace("same_next_race_everywhere", race, rest);
                p.Check("nobody_else_lost_a_game", p.AllLaunched(1), p.Launches());
            });
        }

        private static bool AllIn(RaceParty p, int race, int frames, int[] who)
        {
            for (int i = 0; i < who.Length; i++) if (p.Game(who[i]).RacesStarted < race || p.Frames(who[i]) <= frames) return false;
            return true;
        }

        // =============================================================================================
        //  before START
        // =============================================================================================

        /// <summary>
        /// "3 systems connected": somebody presses B, or his game closes. He goes back in, everybody is
        /// linked again, and then START has to begin a race with all of them.
        /// </summary>
        private static void BackOutBeforeStart(Scn s)
        {
            RaceTrial.RunTogether(s,
                new RaceTrial("guest_presses_b", 3, delegate(RaceParty p) { OutAndBackIn(p, Cy, false); }),
                new RaceTrial("host_presses_b", 3, delegate(RaceParty p) { OutAndBackIn(p, Ann, false); }),
                new RaceTrial("guests_game_restarted", 3, delegate(RaceParty p) { OutAndBackIn(p, Cy, true); }));
        }

        private static void OutAndBackIn(RaceParty p, int who, bool crash)
        {
            p.Room();
            p.LinkAll();
            Thread.Sleep(4500);         // long enough for the packets of the link screen to look like a race
            p.ClearMessages();
            if (crash)
            {
                p.Seats[who].Engine.Crash();
                Thread.Sleep(1000);
                p.Seats[who].App.RestartGame();
                p.WaitForTitle(who);
            }
            else p.Game(who).BackOut();
            Thread.Sleep(2500);
            p.Game(who).EnterOnlineRace();
            p.Linked(p.Everybody());
            Thread.Sleep(2500);
            string closed = Texts.RaceGoesOnGameClosed(p.Name(who));
            int heard = 0;
            for (int i = 0; i < p.Count; i++) heard += p.Seats[i].TimesHeard(closed);
            p.Check("nobody_is_written_off_before_the_race", heard == 0 && p.AllInPhase(RoomPhase.Linking), heard + " times '" + closed + "'; " + p.Now());
            p.Need(p.Game(Ann).PressStart(), "START accepted");
            bool all = Wait(delegate
            {
                for (int i = 0; i < p.Count; i++) if (p.Frames(i) < 60) return false;
                return true;
            }, 9000);
            p.Check("start_begins_a_race_with_everybody", all, p.Now());
            p.RacesOn("and_it_runs", 0, 2, p.Everybody());
            p.SameRace("same_race_everywhere", 0, p.Everybody());
        }

        // =============================================================================================
        //  quitting inside the game
        // =============================================================================================

        /// <summary>
        /// The game's own "quit?" question sends every console to its title screen. That is nobody's crash.
        /// Whoever goes straight back in gets a new session in the same match; when nobody does, the match is over.
        /// (Two of the four parties have games that leave without telling anybody: then six seconds of silence have
        /// to be read the right way.)
        /// </summary>
        private static void QuitInsideTheGame(Scn s)
        {
            RaceTrial.RunTogether(s,
                new RaceTrial("and_straight_back_in", 3, delegate(RaceParty p) { QuitAndComeBack(p, true); }),
                new RaceTrial("silently_and_straight_back_in", 3, delegate(RaceParty p) { QuitAndComeBack(p, false); }),
                new RaceTrial("and_stay_out", 3, delegate(RaceParty p) { QuitAndStayOut(p, true); }),
                new RaceTrial("silently_and_stay_out", 3, delegate(RaceParty p) { QuitAndStayOut(p, false); }));
        }

        private static void QuitAndComeBack(RaceParty p, bool goodbye)
        {
            p.Configure = delegate(int who, RaceConsole c) { c.SaysGoodbye = goodbye; };
            p.Room();
            p.Race(Ann);
            Thread.Sleep(1000);
            p.ClearMessages();
            EverybodyQuits(p);
            Thread.Sleep(2500);
            for (int i = 0; i < p.Count; i++) p.Game(i).EnterOnlineRace();
            p.Linked(p.Everybody());
            Thread.Sleep(5000);         // past the six seconds after which a silent game counts as hung
            p.Check("nobodys_game_has_closed", NobodyHeard(p, "game has closed") && p.AllLaunched(1), p.Launches());
            p.Need(p.Game(Ann).PressStart(), "START accepted");
            bool all = Wait(delegate
            {
                for (int i = 0; i < p.Count; i++) if (p.Game(i).RacesStarted < 2 || p.Frames(i) < 60) return false;
                return true;
            }, 9000);
            p.Check("the_next_session_has_everybody", all, p.Now());
            p.RacesOn("and_it_runs", 0, 2, p.Everybody());
            p.SameRace("same_race_everywhere", 1, p.Everybody());
        }

        private static void QuitAndStayOut(RaceParty p, bool goodbye)
        {
            p.Configure = delegate(int who, RaceConsole c) { c.SaysGoodbye = goodbye; };
            p.Room();
            p.Race(Ann);
            Thread.Sleep(1000);
            p.ClearMessages();
            EverybodyQuits(p);
            bool lobby = Wait(delegate { return p.AllInPhase(RoomPhase.Lobby); }, 14000);
            p.Check("the_match_ends_by_itself", lobby, p.Now());
            p.Check("nobodys_game_has_closed", NobodyHeard(p, "game has closed") && NobodyHeard(p, Texts.RaceNeedsHostToEnd), "");
            p.Check("everybody_is_told_why", Wait(delegate { return p.Host.Heard("left the online session") && p.Seats[Cy].Heard("left the online session"); }, 2000), "");
            p.EverybodyIsReadyForTheNextMatch("fresh_games_in_the_lobby", 1);
            p.Race(Cy);
            p.RacesOn("next_match_runs", 0.5, 1.5, p.Everybody());
        }

        /// <summary>The consoles do it in the same frame of the session, which is not quite the same moment everywhere.</summary>
        private static void EverybodyQuits(RaceParty p)
        {
            for (int i = 0; i < p.Count; i++)
            {
                if (i > 0) Thread.Sleep(200);
                p.Game(i).BackOut();
            }
        }

        private static bool NobodyHeard(RaceParty p, string words)
        {
            for (int i = 0; i < p.Count; i++) if (p.Seats[i].Heard(words)) return false;
            return true;
        }

        // =============================================================================================
        //  a match in which not everybody takes part
        // =============================================================================================

        /// <summary>
        /// Dee's game closes just as the host presses START RACE; the host begins with the three consoles
        /// it found. The three have to be as safe as any other race, and Dee's comings and goings are none
        /// of their business.
        /// </summary>
        private static void BegunWithoutOne(Scn s)
        {
            RaceTrial.RunTogether(s,
                new RaceTrial("a_racer_drops", 4, delegate(RaceParty p)
                {
                    RaceOfThree(p);
                    p.Seats[Cy].Engine.Crash();
                    p.RacesOn("the_others_race_on", 2.5, 3, Ann, Ben);
                    p.SameRace("same_race_everywhere", 0, Ann, Ben);
                    p.Check("they_are_told", p.Host.TimesHeard(Texts.RaceGoesOnGameClosed("Cy")) == 1 && p.Seats[Ben].TimesHeard(Texts.RaceGoesOnGameClosed("Cy")) == 1, "");
                }),
                new RaceTrial("the_left_out_one_leaves", 4, delegate(RaceParty p)
                {
                    RaceOfThree(p);
                    p.Seats[Dee].App.LeaveRoom();
                    p.RacesOn("the_others_race_on", 1, 3, Ann, Ben, Cy);
                    p.SameRace("same_race_everywhere", 0, Ann, Ben, Cy);
                    p.Check("nobodys_game_was_closed", p.AllInPhase(RoomPhase.Racing, Dee) && p.AllLaunched(1), p.Launches());
                    p.Check("they_are_told_who_left", p.Host.Heard(Texts.Left("Dee")), "");
                }),
                new RaceTrial("the_left_out_one_comes_back", 4, delegate(RaceParty p)
                {
                    RaceOfThree(p);
                    p.Seats[Dee].App.RestartGame();
                    p.WaitForTitle(Dee);
                    Thread.Sleep(500);
                    p.Game(Dee).EnterOnlineRace();
                    p.RacesOn("the_others_race_on", 1, 6, Ann, Ben, Cy);
                    p.Check("dee_is_told_that_the_race_began_without_that_game", p.Seats[Dee].Heard("without your game") && p.Game(Dee).ScreenSaid("without your game"), Screen(p, Dee, "-"));
                    p.Host.App.ReturnToLobby();
                    p.EverybodyIsReadyForTheNextMatch("fresh_games_for_everybody", 1);
                    p.Race(Ann);
                    p.RacesOn("next_match_with_everybody", 0.5, 1.5, p.Everybody());
                }));
        }

        private static void RaceOfThree(RaceParty p)
        {
            p.Room();
            p.ChooseOnlineRace(p.Everybody());
            p.StartMatch();
            p.Seats[Dee].Engine.Crash();
            p.Linked(Ann, Ben, Cy);
            Thread.Sleep(1500);
            p.Need(p.Game(Ann).PressStart(), "START accepted");
            p.InRace(1, Ann, Ben, Cy);
            Thread.Sleep(3500);
            p.Check("the_room_knows_it_is_a_race", p.AllInPhase(RoomPhase.Racing), p.Now());
            p.ClearMessages();
        }

        /// <summary>One player stays at the title screen. After a while the host may start without them, but is asked first.</summary>
        private static void StartWithoutOne(Scn s)
        {
            RaceTrial.RunTogether(s, new RaceTrial("", 3, delegate(RaceParty p)
            {
                p.Room();
                p.ChooseOnlineRace(Ann, Ben);
                p.Need(Wait(delegate { return p.Stage(Ann) >= GameStage.AskedForAddress && p.Stage(Ben) >= GameStage.AskedForAddress; }, 5000), "two of three ready");
                Thread.Sleep(3000);
                p.Host.ClearMessages();
                p.Host.App.StartMatch();
                p.Check("not_at_once", p.Phase(Ann) == RoomPhase.Lobby && p.Host.Status.WhyNotStart != null && p.Host.Heard("Cy"), p.Host.Status.WhyNotStart ?? "(start allowed)");
                p.Check("after_a_while_it_is_possible", Wait(delegate { return p.Host.Status.WhyNotStart == null; }, 20000), p.Host.Status.WhyNotStart ?? "(start allowed)");
                p.Check("the_host_is_told", Wait(delegate { return p.Host.Heard("without them") && p.Game(Ann).ScreenSaid("Cy"); }, 3000), Screen(p, Ann, p.Host.Status.RoomCode));
                p.Host.ClearMessages();
                p.Host.App.StartMatch();
                Thread.Sleep(400);
                p.Check("the_first_press_asks", p.Phase(Ann) == RoomPhase.Lobby && p.Host.Heard("START RACE again"), p.Now());
                p.Host.App.StartMatch();
                p.Check("the_second_press_starts", Wait(delegate { return p.Phase(Ann) == RoomPhase.Linking; }, 2000), p.Now());
                p.Linked(Ann, Ben);
                Thread.Sleep(500);
                p.Need(p.Game(Ann).PressStart(), "START accepted");
                p.InRace(1, Ann, Ben);
                p.RacesOn("the_two_race", 0.5, 2, Ann, Ben);
                p.Check("the_third_keeps_its_game", p.Seats[Cy].Engine.Launches == 1 && p.Seats[Cy].Status.Room != null, p.Launches());
                p.Host.App.ReturnToLobby();
                p.Need(Wait(delegate { return p.AllInPhase(RoomPhase.Lobby) && p.Seats[Ann].Engine.Launches == 2 && p.Seats[Ben].Engine.Launches == 2; }, 5000), "back in the lobby");
                p.Check("a_game_that_never_went_online_stays_open", p.Seats[Cy].Engine.Launches == 1, p.Launches());
                p.Race(Ann);
                p.RacesOn("next_match_with_everybody", 0.5, 1.5, p.Everybody());
            }));
        }

        // =============================================================================================
        //  back to the lobby after an accident
        // =============================================================================================

        /// <summary>"Back to lobby" has to start exactly those games again that need it most: hung ones and ones with the communication error.</summary>
        private static void FreshGamesInTheLobby(Scn s)
        {
            RaceTrial.RunTogether(s,
                new RaceTrial("after_a_hung_game", 3, delegate(RaceParty p)
                {
                    p.Room();
                    p.Race(Ann);
                    p.Game(Cy).Freeze(3600);
                    p.RacesOn("the_others_race_on", 9, 2, Ann, Ben);
                    p.Check("the_hung_one_counts_as_out", p.Stage(Cy) < GameStage.Linked, p.Now());
                    p.Host.App.ReturnToLobby();
                    p.EverybodyIsReadyForTheNextMatch("fresh_games_for_everybody", 1);
                }),
                new RaceTrial("after_one_woke_up_too_late", 3, delegate(RaceParty p)
                {
                    p.Room();
                    p.Race(Ann);
                    p.Game(Cy).Freeze(8);
                    p.RacesOn("the_others_race_on", 9, 2, Ann, Ben);
                    // It runs again and waits for the others, who are far away by now. Its own app must know that too.
                    p.Check("its_own_app_does_not_say_racing", p.Stage(Cy) < GameStage.Racing, p.Now());
                    p.Check("its_player_is_told", Wait(delegate { return p.Seats[Cy].Heard(AppTexts.OutOfTheRace + AppTexts.JoinInLater); }, 5000), "");
                    p.Host.App.ReturnToLobby();
                    p.EverybodyIsReadyForTheNextMatch("fresh_games_for_everybody", 1);
                }),
                new RaceTrial("after_communication_errors", 3, delegate(RaceParty p)
                {
                    p.Configure = delegate(int who, RaceConsole c) { c.StallLimit = 60; };
                    p.Room();
                    p.Race(Ann);
                    // Longer than these games wait for each other, shorter than the room waits for a player.
                    p.Nets[Ann].Pulled = true;
                    Thread.Sleep(2500);
                    p.Nets[Ann].Pulled = false;
                    p.Need(Wait(delegate { return p.Game(Ann).At == RaceConsole.Where.Error && p.Game(Ben).At == RaceConsole.Where.Error && p.Game(Cy).At == RaceConsole.Where.Error; }, 3000), "all games at the error screen");
                    // Nobody presses anything. The app notices that no game is in a session any more.
                    p.EverybodyIsReadyForTheNextMatchIn("back_in_the_lobby_with_fresh_games_by_itself", 1, 16000);
                    p.Race(Ann);
                    p.RacesOn("next_match_runs", 0.5, 1.5, p.Everybody());
                }),
                new RaceTrial("after_two_communication_errors", 3, delegate(RaceParty p)
                {
                    p.Configure = delegate(int who, RaceConsole c) { c.StallLimit = 60; };
                    p.Room();
                    p.Race(Ann);
                    // The games of the host and of Ben give up; Cy's wakes up again and goes on alone.
                    p.Game(Cy).Freeze(4);
                    p.Need(Wait(delegate { return p.Game(Ann).At == RaceConsole.Where.Error && p.Game(Ben).At == RaceConsole.Where.Error; }, 4000), "two games at the error screen");
                    p.RacesOn("the_third_races_on", 3.5, 2, Cy);
                    p.Check("the_two_know_that_they_are_out", Wait(delegate { return p.Host.Heard(AppTexts.OutOfTheRace + AppTexts.YouEndTheRace) && p.Seats[Ben].Heard(AppTexts.OutOfTheRace + AppTexts.JoinInLater); }, 3000)
                        && NobodyHeard(p, AppTexts.StartedWithoutYou), "");
                    p.Host.App.ReturnToLobby();
                    p.EverybodyIsReadyForTheNextMatch("fresh_games_for_everybody", 1);
                }));
        }

        /// <summary>A full room of eight: two games close and a third player leaves within 0.6 s, with a loading screen soon after.</summary>
        private static void SeveralDrops(Scn s)
        {
            RaceTrial.RunTogether(s, new RaceTrial("", 8, delegate(RaceParty p)
            {
                p.Configure = delegate(int who, RaceConsole c) { c.RaceFramesEach = 480; c.RacesLeft = 3; };
                p.Room();
                p.Race(Ann);
                p.ClearMessages();
                p.Seats[Fay].Engine.Crash();
                Thread.Sleep(300);
                p.Seats[Eve].Engine.Crash();
                Thread.Sleep(300);
                p.Seats[Dee].App.LeaveRoom();
                p.RacesOn("the_other_five_race_on", 2.5, 1.5, Ann, Ben, Cy, Gus, Hal);
                p.InRace(2, Ann, Ben, Cy, Gus, Hal);
                p.RacesOn("the_next_race_runs_too", 0.5, 1.5, Ann, Ben, Cy, Gus, Hal);
                p.SameRace("same_race_everywhere", 0, Ann, Ben, Cy, Gus, Hal);
                p.SameRace("same_next_race_everywhere", 1, Ann, Ben, Cy, Gus, Hal);
                p.Check("the_host_learns_that_this_race_will_not_end_by_itself", p.Host.TimesHeard(Texts.RaceNeedsHostToEnd) == 1, "");
                p.Check("nobody_else_lost_a_game", p.AllLaunched(1), p.Launches());
            }));
        }

        /// <summary>A guest's connection is gone for a moment just when START is pressed, and once more in the race. Nobody drops anybody for that.</summary>
        private static void ShortOutage(Scn s)
        {
            RaceTrial.RunTogether(s, new RaceTrial("", 3, delegate(RaceParty p)
            {
                p.Room();
                p.LinkAll();
                Thread.Sleep(500);
                p.ClearMessages();
                // Ben presses B and comes back in, so that the news of his being linked is what gets lost.
                p.Game(Ben).BackOut();
                Thread.Sleep(1500);
                p.Game(Ben).EnterOnlineRace();
                p.Linked(p.Everybody());
                p.Need(p.Game(Ann).PressStart(), "START accepted");
                p.Need(Wait(delegate { return p.Game(Cy).At == RaceConsole.Where.Session; }, 3000), "Cy in the session");
                p.Nets[Cy].Pulled = true;
                Thread.Sleep(1800);
                p.Nets[Cy].Pulled = false;
                p.InRace(1, p.Everybody());
                p.RacesOn("everybody_races", 1.5, 2, p.Everybody());
                p.Nets[Ben].Pulled = true;
                Thread.Sleep(2500);
                p.Nets[Ben].Pulled = false;
                p.RacesOn("everybody_still_races", 1.5, 2, p.Everybody());
                p.SameRace("same_race_everywhere", 0, p.Everybody());
                p.Check("nobody_was_written_off", NobodyHeard(p, "goes on without them") && NobodyHeard(p, "not in this race"), "");
            }));
        }

        // =============================================================================================
        //  the game's port
        // =============================================================================================

        /// <summary>Another program (XLink Kai) has the port the game talks to. A game started now could never connect.</summary>
        private static void GamePortTaken(Scn s)
        {
            RaceTrial.RunTogether(s,
                new RaceTrial("closed_and_restart_pressed", 2, delegate(RaceParty p) { PortTaken(p, true); }),
                new RaceTrial("closed_and_nothing_pressed", 2, delegate(RaceParty p) { PortTaken(p, false); }));
        }

        private static void PortTaken(RaceParty p, bool press)
        {
            Socket other = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            other.ExclusiveAddressUse = true;
            other.Bind(new IPEndPoint(IPAddress.Parse(p.HostAddress), Proto.DolphinPort));
            try
            {
                p.Host.App.CreateRoom("Ann");
                p.Need(Wait(delegate { return p.Host.Status.Phase == AppPhase.InRoom && p.Host.Status.Room != null; }, 8000), "creating the room");
                Thread.Sleep(1200);
                AppStatus a = p.Host.Status;
                p.Check("the_player_is_told", p.Host.Heard(UiMessageKind.Error, Texts.XlinkRunning) && a.GameProblem == Texts.XlinkRunning && a.Game == GameProcessState.ExitedUnexpectedly, a.Game + ": " + (a.GameProblem ?? "(no problem shown)"));
                p.Host.ClearMessages();
                p.Host.App.RestartGame();
                Thread.Sleep(1500);
                a = p.Host.Status;
                p.Check("restart_game_says_it_again", p.Host.Heard(UiMessageKind.Error, Texts.XlinkRunning) && a.GameProblem == Texts.XlinkRunning, a.Game + ": " + (a.GameProblem ?? "(no problem shown)"));
                p.Check("no_game_is_started_that_could_not_connect", p.Host.Engine.Launches == 0, p.Launches());
                p.Check("and_it_is_said_once_not_every_second", p.Host.TimesHeard(Texts.XlinkRunning) == 1, p.Host.TimesHeard(Texts.XlinkRunning) + " times");
            }
            finally
            {
                other.Close();
            }
            if (press) p.Host.App.RestartGame();
            p.Check("then_the_game_starts_and_is_connected", Wait(delegate { return p.Host.Engine.Launches == 1 && p.Stage(0) == GameStage.Booted && p.Host.Status.GameProblem == null; }, 5000), p.Now() + "; problem: " + (p.Host.Status.GameProblem ?? "(none)"));
            p.Seats[1].App.JoinRoom(p.Host.Status.Invite, "Ben");
            p.Need(Wait(delegate { return p.Seats[1].Members == 2; }, 12000), "Ben joining");
            p.Need(Wait(delegate { return p.Host.Status.Room.AllPairsVerified(); }, 8000), "the two connected");
            p.Race(0);
            p.RacesOn("and_a_race_runs", 0.5, 1.5, p.Everybody());
        }
    }
}
