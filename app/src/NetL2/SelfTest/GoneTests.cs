using System;
using System.Collections.Generic;
using System.Globalization;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// Players who disappear, with whole simulated consoles (Sim.cs) behind real RaceSites: anybody, the
    /// room's host and the player who pressed START included, at any moment. The others must see no error
    /// screen, must stay in the same race to the last button, and must get through the menus into the next one.
    /// </summary>
    internal static class GoneTests
    {
        public static void Register(TestRunner r)
        {
            r.Add("gone: nobody leaves, races and menus in turn", NobodyLeaves);
            r.Add("gone: the host's game closes in a race", HostCloses);
            r.Add("gone: the player who pressed START leaves in a race", StarterLeaves);
            r.Add("gone: the host and the starter at every step", EveryStep);
            r.Add("gone: the others leave in the instant a game wakes up", WakesUpAlone);
            r.Add("gone: the lead goes while it settles somebody else's last frame", LeadGoesToo);
            r.Add("gone: two go, and only one knew the other's last button", LastButtonLost);
            r.Add("gone: several players at any moment on a bad network", Several);
            r.Add("gone: a game that stood still comes back", ComesBack);
            r.Add("gone: the whole switch, every way to go", WholeSwitch);
            r.Add("gone: a game hangs for ever, on any screen", HangsForEver);
            r.Add("gone: a pause while everybody wakes up", PausesWhileWaking);
            r.Add("gone: the next match after 'Back to lobby'", NextMatch);
        }

        /// <summary>
        /// Everybody who is left has to finish that many races more. Somebody left alone only has to reach the
        /// join screen of the menus: the game never starts a race that fewer than two have joined.
        /// </summary>
        private static void GetOn(SimWorld w, int races, int without)
        {
            List<SimConsole> left = w.Left(without);
            bool alone = left.Count == 1;
            int goal = 0;
            for (int i = 0; i < left.Count; i++) goal = Math.Max(goal, left[i].Races);
            goal += races;
            int calls = 0;
            bool done = w.Run(30.0 + 25.0 * races, delegate
            {
                if ((++calls & 63) != 0) return false;
                bool all = true;
                for (int i = 0; i < left.Count; i++)
                {
                    if (left[i].Errors.Count > 0) return true;
                    if (left[i].Races < goal && !(alone && left[i].Screen == "join")) all = false;
                }
                return all;
            });
            string trouble = w.Trouble(without);
            if (trouble != null) Check.True(false, w.Story + " -> " + trouble);
            if (!done) Check.True(false, w.Story + " -> nobody gets any further: " + w.Where(without));
        }

        private static bool Reach(SimWorld w, int who, string screen, int frames)
        {
            SimConsole c = w.Consoles[who];
            return w.Run(60.0, delegate { return c.Screen == screen && (frames == 0 || c.Runs.Count > 0 && c.Runs[c.Runs.Count - 1].Count >= frames); });
        }

        private static void NobodyLeaves()
        {
            for (int n = 2; n <= 8; n++)
            {
                SimWorld w = new SimWorld(n, 2 + n % 3, 100 + n);
                w.Lag = 0.020 + 0.005 * (n % 3);
                w.Jitter = 0.005;
                w.Loss = 0.01;
                w.Start(n % 2 == 0 ? 0 : n - 1);
                GetOn(w, 3, 0);
                List<string> names = w.Consoles[0].RunNames;
                for (int k = 0; k < names.Count; k++) Check.Equal(k % 2 == 0 ? "menus" : "race", names[k], "menus and races take turns");
                Check.True(names.Count >= 6, "three times through the menus");
            }
        }

        private static void HostCloses()
        {
            int[] sizes = { 2, 3, 4, 8 };
            for (int i = 0; i < sizes.Length; i++)
            {
                int n = sizes[i];
                for (int starter = 0; starter < n; starter += Math.Max(1, n - 1))
                {
                    SimWorld w = new SimWorld(n, 3, 200 + 10 * n + starter);
                    w.Start(starter);
                    Check.True(Reach(w, 0, "race", 100), "a race");
                    w.Kill(0, 0.02, 0.3);
                    GetOn(w, 2, 0);
                }
            }
        }

        private static void StarterLeaves()
        {
            int[] sizes = { 3, 4, 8 };
            for (int i = 0; i < sizes.Length; i++)
            {
                int n = sizes[i];
                SimWorld w = new SimWorld(n, 2 + i, 300 + n);
                w.Start(n - 1);
                Check.True(Reach(w, 0, "race", 100), "a race");
                w.Kill(n - 1, 0.02, 0.3);
                GetOn(w, 2, 0);
            }
        }

        /// <summary>One player goes, a little later in every round: link screen, sleeping, loading, waking, title, join screen and race.</summary>
        private static void EveryStep()
        {
            Dictionary<string, int> hit = new Dictionary<string, int>();
            for (int who = 0; who < 3; who++)
            {
                for (int k = 0; k < 44; k++)
                {
                    // 0: the host pressed START. 1: the host, somebody else pressed it. 2: the one who pressed it, not the host.
                    int starter = who == 0 ? 0 : 2;
                    int victim = who == 2 ? 2 : 0;
                    SimWorld w = new SimWorld(4, 2 + k % 3, 1000 + 100 * who + k);
                    w.Jitter = 0.004;
                    w.Start(starter);
                    Check.True(w.Run(10.0, delegate { return AllIn(w); }), "everybody is in the session");
                    w.Run(0.27 * k, null);
                    string screen = w.Consoles[victim].Screen;
                    int seen;
                    hit.TryGetValue(screen, out seen);
                    hit[screen] = seen + 1;
                    w.Kill(victim, 0.02, 0.25);
                    GetOn(w, 2, 0);
                }
            }
            string[] steps = { "load", "title", "join", "race" };
            for (int i = 0; i < steps.Length; i++) Check.True(hit.ContainsKey(steps[i]), "somebody left on: " + steps[i]);
        }

        /// <summary>
        /// The awake has come back to the first console, its first token is a frame away, and now the others are
        /// reported gone. Settling that must not finish a frame of the race before: "everybody wants to sleep"
        /// would send the console straight back to sleep, and it would never wake again.
        /// </summary>
        private static void WakesUpAlone()
        {
            for (int n = 2; n <= 4; n++)
            {
                SimWorld w = new SimWorld(n, 3, 600 + n);
                w.Start(0);
                SimConsole host = w.Consoles[0];
                Check.True(w.Run(60.0, delegate { return host.Screen == "wake" && host.Races > 0 && host.State == 0xC; }, true), "the host's game has just been woken");
                w.Story.Append(", everybody else gone as it wakes");
                for (int i = 1; i < n; i++)
                {
                    w.Dead |= 1 << i;
                    w.TellLater(0, i, 0.0);
                }
                GetOn(w, 2, 0);
            }
        }

        /// <summary>
        /// Player 3 goes. The host settles its last frame, and that word reaches only one of the other two before the
        /// host itself goes. The next lead has to ask, and to take the frame that is settled already.
        /// </summary>
        private static void LeadGoesToo()
        {
            for (int k = 0; k < 4; k++)
            {
                int misses = 1 + k % 2;                     // the player who does not hear of it: the next lead, or the other one
                SimWorld w = new SimWorld(4, 3, 640 + k);
                w.Start(k < 2 ? 0 : 3);
                Check.True(Reach(w, 0, "race", 60), "a race");
                bool settled = false;
                w.Lost = delegate(int from, int to, byte[] m)
                {
                    bool word = from == 0 && m[0] == 0xD1 && m.Length > 18 && (m[15] & 4) != 0;
                    settled |= word;
                    return word && to == misses;
                };
                w.Kill(3, 0.05, 0.08);
                Check.True(w.Run(3.0, delegate { return settled; }, true), "the host settles it");
                w.Kill(0, 0.10, 0.20);
                GetOn(w, 2, 0);
            }
        }

        /// <summary>
        /// What player 1 pressed last reached the host but not player 2, and then both are gone. The host's last word about
        /// where everybody is counted that button, player 2's game cannot. Nobody is left to disagree with, so no warning.
        /// </summary>
        private static void LastButtonLost()
        {
            for (int n = 3; n <= 4; n++)
            {
                SimWorld w = new SimWorld(n, 4, 660 + n);
                w.Lag = 0.005;
                w.Start(0);
                Check.True(Reach(w, 2, "race", 60), "a race");
                w.Lost = delegate(int from, int to, byte[] m) { return from == 1 && to >= 2; };
                w.Run(0.3, null);
                w.Kill(1, 0.05, 0.10);
                w.Kill(0, 0.05, 0.10);
                GetOn(w, 1, 0);
            }
        }

        private static bool AllIn(SimWorld w)
        {
            if (w.Switches != null && !w.Racing) return false;
            for (int i = 0; i < w.N; i++) if (!w.IsDead(i) && w.Site(i).Epoch < 1) return false;
            return true;
        }

        /// <summary>
        /// Random sessions: 2 to 8 players, any lag, jitter, loss, bursts of loss and packets that arrive twice; one to
        /// four players vanish or stand still at any moment, the host and the starter more often than the others,
        /// and the members' apps hear of it at different times. 60 of them; 1,500 with -long.
        /// </summary>
        private static void Several()
        {
            int rounds = SoakTests.Long ? 1500 : 60;
            for (int round = 0; round < rounds; round++) SeveralOnce(round);
        }

        private static double Pick(Random r, params double[] x) { return x[r.Next(x.Length)]; }

        internal static void SeveralOnce(int round)
        {
            Random r = new Random(7000 + round);
            int n = r.Next(2, 9);
            SimWorld w = new SimWorld(n, r.Next(2, 5), 5000 + round);
            w.Lag = Pick(r, 0.001, 0.005, 0.012, 0.020, 0.030, 0.045, 0.060);
            w.Jitter = Pick(r, 0.0, 0.002, 0.005, 0.010, 0.020);
            w.Loss = Pick(r, 0.0, 0.0, 0.01, 0.03, 0.05, 0.10);
            w.Twice = Pick(r, 0.0, 0.0, 0.02);
            w.LoopLoss = Pick(r, 0.0, 0.0, 0.002);
            w.Burst = Pick(r, 0.0, 0.0, 0.0005);
            w.BurstLength = Pick(r, 0.1, 0.4);
            w.Story.Append(string.Format(CultureInfo.InvariantCulture, " (round {0}: {1:0} ms, jitter {2:0} ms, loss {3:0} %, twice {4:0} %, loopback {5:0.0} %, bursts {6:0.00} % of {7:0.0} s)",
                round, w.Lag * 1000, w.Jitter * 1000, w.Loss * 100, w.Twice * 100, w.LoopLoss * 100, w.Burst * 100, w.BurstLength));
            w.Start(r.Next(n));
            Check.True(w.Run(20.0, delegate { return AllIn(w); }), w.Story + ": everybody is in the session");
            int victims = Math.Min(n - 1, (int)Pick(r, 1, 1, 2, 3, 4));
            int asleep = 0;
            for (int v = 0; v < victims; v++)
            {
                w.Run((v == 0 ? 14.0 : Pick(r, 0.0, 0.05, 0.3, 1.0, 6.0)) * r.NextDouble(), null);
                int who;
                do { who = r.Next(3) == 0 ? 0 : r.Next(n); } while (w.IsDead(who) || (asleep >> who & 1) != 0);
                double most = Pick(r, 0.05, 0.5, 3.0);
                if (r.Next(5) != 0)
                {
                    w.Kill(who, most * 0.3, most);
                    continue;
                }
                asleep |= 1 << who;
                StandStill(w, who, 6.1 + 6.0 * r.NextDouble());
            }
            GetOn(w, 2, asleep);
        }

        /// <summary>That player's game does nothing for a while. After six seconds its own app gives it up and tells the others.</summary>
        private static void StandStill(SimWorld w, int who, double seconds)
        {
            w.Story.Append(string.Format(CultureInfo.InvariantCulture, ", {0} stands still for {1:0.0} s from {2:0.00} on {3}", who, seconds, w.Now, w.Consoles[who].Screen));
            w.FrozenUntil[who] = w.Now + seconds;
            for (int i = 0; i < w.N; i++) if (i != who) w.TellLater(i, who, 6.02 + 0.03 * ((i * 5 + who) % 8));
        }

        /// <summary>
        /// A paused or stuck game that wakes again after the others have gone on: it must not disturb them,
        /// whoever it was.
        /// </summary>
        private static void ComesBack()
        {
            for (int k = 0; k < 9; k++)
            {
                int n = 3 + k % 3;
                int starter = k < 3 ? 0 : n - 1;
                int victim = k < 6 ? 0 : n - 1;
                SimWorld w = new SimWorld(n, 3, 900 + k);
                w.Jitter = 0.004;
                w.Start(starter);
                Check.True(Reach(w, victim, "race", 60), "a race");
                StandStill(w, victim, 6.1 + 1.5 * (k % 3));
                GetOn(w, 2, 1 << victim);
            }
        }

        private const string Chooses = "You choose in the menus now";

        /// <summary>
        /// The same with everything the app has between the game and the network: the room learns that somebody has left,
        /// or that a game is not linked any more, and every switch hears of it at another moment.
        /// </summary>
        private static void WholeSwitch()
        {
            for (int round = 0; round < (SoakTests.Long ? 1000 : 40); round++) WholeSwitchOnce(round);
        }

        internal static void WholeSwitchOnce(int round)
        {
            Random r = new Random(8000 + round);
            int n = r.Next(2, 9);
            SimWorld w = new SimWorld(n, r.Next(2, 5), 6000 + round, true);
            w.Lag = Pick(r, 0.002, 0.012, 0.030, 0.045);
            w.Jitter = Pick(r, 0.0, 0.004, 0.015);
            w.Loss = Pick(r, 0.0, 0.01, 0.05);
            w.Story.Append(string.Format(CultureInfo.InvariantCulture, " (round {0}: {1:0} ms, jitter {2:0} ms, loss {3:0} %)", round, w.Lag * 1000, w.Jitter * 1000, w.Loss * 100));
            int starter = r.Next(n);
            w.Start(starter);
            Check.True(w.Run(20.0, delegate { return AllIn(w); }), w.Story + ": everybody is in the session");
            int victims = Math.Min(n - 1, (int)Pick(r, 1, 1, 1, 2, 3));
            int asleep = 0;
            for (int v = 0; v < victims; v++)
            {
                w.Run((v == 0 ? 14.0 : Pick(r, 0.0, 0.05, 0.3, 1.0, 6.0)) * r.NextDouble(), null);
                int who;
                do { who = r.Next(3) == 0 ? 0 : r.Next(3) == 0 ? starter : r.Next(n); } while (((w.Dead | w.Closed | asleep) >> who & 1) != 0);
                switch (r.Next(4))
                {
                    case 0: w.Kill(who, 0.3, 3.0); break;
                    case 1: w.LeaveSession(who); break;
                    case 2:
                        w.CloseGame(who);
                        if (r.Next(2) != 0) break;
                        w.Run(1.0 + 3.0 * r.NextDouble(), null);
                        w.Ports[who].AttachGame();               // "Restart game": it sits at its title screen
                        break;
                    default:
                        asleep |= 1 << who;
                        w.Freeze(who, 6.1 + 6.0 * r.NextDouble());
                        break;
                }
            }
            GetOn(w, 2, asleep);
            w.Run(4.0, null);                                    // somebody left alone gets this far sooner than the news
            for (int i = 0; i < n; i++)
            {
                if (!w.IsDead(i)) SwitchTests.CheckAccounting(w.Switches[i], w.Story + ", player " + i);
                if (victims != 1 || ((w.Dead | w.Closed | asleep) >> i & 1) != 0) continue;
                // Whoever chooses in the menus instead of the player who pressed START has to know it. Nobody else.
                int gone = w.GoneFor(i);
                int first = 0;
                while ((gone >> first & 1) != 0) first++;
                bool stoodIn = (gone >> starter & 1) != 0 && first == i;
                int told = Told(w, i);
                Check.True(stoodIn ? told >= 1 : told == 0, w.Story + ": player " + i + " was told " + told + " times to choose in the menus");
            }
        }

        private static int Told(SimWorld w, int who)
        {
            int told = 0;
            foreach (string line in w.Ports[who].OsdTexts) if (line.Contains(Chooses)) told++;
            return told;
        }

        /// <summary>
        /// Every match begins afresh: nobody counts as gone any more, and whoever has to choose for the player who
        /// pressed START is told so each time, also when it happens at the same step as in the match before.
        /// </summary>
        private static void NextMatch()
        {
            SimWorld w = new SimWorld(4, 3, 1700, true);
            w.Jitter = 0.004;
            for (int match = 1; match <= 3; match++)
            {
                w.Start(0);
                Check.True(w.Run(20.0, delegate { return AllIn(w); }), w.Story + ": everybody is in the session");
                for (int i = 0; i < w.N; i++) if (!w.IsDead(i)) Check.Equal(w.Dead, w.GoneFor(i), w.Story + ": nobody else counts as gone for player " + i);
                Check.True(Reach(w, 1, "title", 0), w.Story + ": the menus");
                w.CloseGame(0);
                GetOn(w, 1, 0);
                Check.Equal(match, Told(w, 1), w.Story + ": player 1 is told to choose");
                Check.Equal(0, Told(w, 2), w.Story + ": player 2 is not");
                if (match == 2) w.Kill(3, 0.1, 0.5);            // somebody leaves the room between two matches
                w.BackToLobby(1700 + match);
            }
        }

        /// <summary>
        /// A game that never moves again (it crashed but its window is still open). In a race its own app gives it up after
        /// six seconds; while it loads, silence is normal, so there it takes longer, but less than the others' patience.
        /// </summary>
        private static void HangsForEver()
        {
            string[] screens = { "race", "sleep", "load", "wake", "title", "join" };
            for (int k = 0; k < screens.Length * 3; k++)
            {
                int n = 3 + k % 3;
                int starter = k % 2 == 0 ? 0 : n - 1;
                int victim = k / screens.Length == 0 ? 0 : k / screens.Length == 1 ? n - 1 : 1;
                SimWorld w = new SimWorld(n, 3, 950 + k, true);
                w.Jitter = 0.004;
                w.Start(starter);
                SimConsole c = w.Consoles[victim];
                Check.True(w.Run(20.0, delegate { return AllIn(w); }), w.Story + ": everybody is in the session");
                // After the first race: every screen comes by.
                Check.True(w.Run(60.0, delegate { return c.Races == 1; }), w.Story + ": a race");
                Check.True(w.Run(60.0, delegate { return c.Screen == screens[k % screens.Length]; }, true), w.Story + ": player " + victim + " gets to " + screens[k % screens.Length]);
                w.Freeze(victim, double.PositiveInfinity);
                GetOn(w, 1, 1 << victim);
            }
        }

        /// <summary>
        /// The first console stands still while the others are waking up, for less than it takes to be given up. Nobody
        /// may be given up in the meantime: a game that was called while it still loaded, and then no more, owes nothing.
        /// </summary>
        private static void PausesWhileWaking()
        {
            for (int k = 0; k < 12; k++)
            {
                int n = 2 + k % 4;
                SimWorld w = new SimWorld(n, 3, 980 + k, true);
                w.Start(0);
                // One of the others needs a second longer than the first console.
                w.Consoles[0].LoadTime = 0.3;
                w.Consoles[n - 1].LoadTime = 1.3;
                SimConsole c = w.Consoles[0];
                Check.True(w.Run(20.0, delegate { return AllIn(w); }), w.Story + ": everybody is in the session");
                Check.True(w.Run(60.0, delegate { return c.Races == 1 && c.Screen == "wake"; }), w.Story + ": loaded again");
                w.Run(0.15 + 0.03 * k, null);                    // it calls the others, one of whom still loads
                w.Freeze(0, 9.9);
                GetOn(w, 1, 0);
                for (int i = 0; i < n; i++) Check.Equal(0, w.GoneFor(i), w.Story + ": everybody is still there for player " + i);
            }
        }
    }
}
