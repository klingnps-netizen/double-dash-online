using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Ddo.App
{
    /// <summary>What the standing line on the game's screen depends on.</summary>
    internal sealed class ScreenFacts
    {
        public RoomSnapshot Room;
        /// <summary>Only on the host's PC, and only when the room has one. NEVER log.</summary>
        public string Code;
        /// <summary>The host's START RACE works now, if need be without somebody who is not ready.</summary>
        public bool MayStart;
        /// <summary>This PC's game is in the online session: START has been pressed in the game.</summary>
        public bool InSession;
        /// <summary>The others have been in a session for a while, and this PC's game is not in it.</summary>
        public bool LeftOut;
        /// <summary>This PC's game has been in a session of this match.</summary>
        public bool WasIn;
    }

    /// <summary>
    /// What the app writes on the game's own screen. The game opens full screen over the app's window, so
    /// whatever has to be done next must be said there too: the room code, that START RACE is in the app and
    /// how to get there, who presses START in the game.
    ///
    /// One standing line for the present situation, said again when it has gone (Dolphin shows a line for 15
    /// seconds) and nothing at all during a race; news go in between, one line a second at most.
    /// Not thread safe: the controller calls it under its own lock.
    /// </summary>
    internal sealed class GameScreen
    {
        /// <summary>The game link cuts what is longer (CONTRACTS.md 6).</summary>
        public const int MaxLine = 120;
        public const int RepeatMs = 15500;
        private const int MaxWaiting = 12;

        private readonly Queue<string> news = new Queue<string>();
        private string standing;
        private long standingAtMs;
        private long lastMs = -100000;

        /// <summary>No game is attached: nothing is on its screen, and old news are of no use to the next one.</summary>
        public void Clear()
        {
            news.Clear();
            standing = null;
        }

        public void Tell(string text)
        {
            List<string> lines = Split(text);
            for (int i = 0; i < lines.Count; i++) news.Enqueue(lines[i]);
            while (news.Count > MaxWaiting) news.Dequeue();
        }

        /// <summary>The line to send now, or null. wanted = the standing line for the present situation, or null for none.</summary>
        public string Next(string wanted, long now)
        {
            if (wanted == null) standing = null;
            if (now - lastMs < Proto.DolphinOsdMinIntervalMs) return null;
            string line = null;
            if (news.Count > 0)
            {
                line = news.Dequeue();
            }
            else if (wanted != null && (wanted != standing || now - standingAtMs >= RepeatMs))
            {
                standing = wanted;
                standingAtMs = now;
                line = wanted;
            }
            if (line != null) lastMs = now;
            return line;
        }

        /// <summary>Pieces that fit on a line, cut between words. Accents go (the screen can show plain letters only).</summary>
        internal static List<string> Split(string text)
        {
            List<string> lines = new List<string>();
            string rest = Plain(text).Trim();
            while (rest.Length > MaxLine)
            {
                int cut = rest.LastIndexOf(". ", MaxLine - 1, StringComparison.Ordinal);
                if (cut >= 0) cut++;
                else cut = rest.LastIndexOf(' ', MaxLine);
                if (cut <= 0) cut = MaxLine;
                lines.Add(rest.Substring(0, cut).Trim());
                rest = rest.Substring(cut).Trim();
            }
            if (rest.Length > 0) lines.Add(rest);
            return lines;
        }

        private static string Plain(string text)
        {
            if (text == null) return "";
            string apart;
            try { apart = text.Normalize(NormalizationForm.FormD); }
            catch (ArgumentException) { apart = text; }
            StringBuilder sb = new StringBuilder(apart.Length);
            for (int i = 0; i < apart.Length; i++)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(apart[i]) != UnicodeCategory.NonSpacingMark) sb.Append(apart[i]);
            }
            return sb.ToString();
        }

        // =============================================================================================
        //  the standing line
        // =============================================================================================

        /// <summary>What the player has to know or do now, in one line; null when there is nothing (in a race).</summary>
        public static string Standing(ScreenFacts f)
        {
            string line = f == null || f.Room == null || f.Room.Me == null ? null
                : (f.Room.Phase == RoomPhase.Lobby ? InLobby(f) : InMatch(f));
            return line == null ? null : Split(line)[0];
        }

        private static string InLobby(ScreenFacts f)
        {
            RoomSnapshot r = f.Room;
            bool host = r.IAmHost;
            string invite = string.IsNullOrEmpty(f.Code) ? "Alt+Tab to the app to copy the invite for your friends" : "Room code " + f.Code + ". Alt+Tab to the app to copy it";
            if (r.Me.Stage < GameStage.AskedForAddress)
            {
                return host ? invite + ". In the game: press START, then choose ONLINE RACE."
                    : "Press START, then choose ONLINE RACE. Alt+Tab to the app shows who is in the room.";
            }
            if (r.Members.Length == 1) return string.IsNullOrEmpty(f.Code) ? invite + "." : invite + " for your friends.";
            List<string> missing = Below(r, GameStage.AskedForAddress);
            if (missing.Count > 0)
            {
                if (!host || !f.MayStart) return Texts.OsdWaiting(r.Members.Length - missing.Count, r.Members.Length);
                return Who(missing) + " not ready. Alt+Tab to the app: START RACE starts without them.";
            }
            if (r.WhyNotStart != null) return r.WhyNotStart;
            if (r.Settings.AutoStart) return "Everyone is ready. The app starts the race in a moment.";
            return host ? "Everyone is ready. Alt+Tab to the app and press START RACE." : "Everyone is ready. The host starts the race.";
        }

        private static string InMatch(ScreenFacts f)
        {
            RoomSnapshot r = f.Room;
            if (f.InSession) return null;
            if (f.LeftOut)
            {
                return (f.WasIn ? "Your game is out of this race, the others race on. " : "The others are racing without your game. ")
                    + (r.IAmHost ? "Back to lobby (in the app) ends their race." : "You can join in after Back to lobby.");
            }
            for (int i = 0; i < r.Members.Length; i++)
            {
                // START has just been pressed; my game follows within a second or two.
                if (r.Members[i].Stage == GameStage.Racing) return null;
            }
            if (r.Me.Stage < GameStage.AskedForAddress) return "The others are linking up. Choose ONLINE RACE now to join in.";
            // Whoever is not even looking for the others is not waited for.
            List<string> missing = Below(r, GameStage.AskedForAddress);
            int all = r.Members.Length;
            int looking = all - missing.Count;
            int linked = all - Below(r, GameStage.Linked).Count;
            if (linked < looking || linked < 2)
            {
                string so_far = "Linking up... " + N(linked) + "/" + N(looking) + ".";
                if (!r.IAmHost) return so_far + " Leave the game alone, the host presses START.";
                return so_far + (looking > 1 ? " Press START when your game says that " + N(looking) + " games are connected." : "");
            }
            if (missing.Count == 0)
            {
                return r.IAmHost ? "Everyone is connected. Press START in the game - only you, the host." : "Everyone is connected. The host presses START now.";
            }
            return N(linked) + "/" + N(all) + " connected, " + Who(missing) + " missing. "
                + (r.IAmHost ? "Press START in the game to race without them." : "The host presses START.");
        }

        private static List<string> Below(RoomSnapshot r, GameStage stage)
        {
            List<string> names = new List<string>();
            for (int i = 0; i < r.Members.Length; i++) if (r.Members[i].Stage < stage) names.Add(r.Members[i].Name);
            return names;
        }

        /// <summary>"Dan is", "Dan and Eve are", "Dan and 3 others are".</summary>
        private static string Who(List<string> names)
        {
            if (names.Count == 1) return names[0] + " is";
            if (names.Count == 2) return names[0] + " and " + names[1] + " are";
            return names[0] + " and " + N(names.Count - 1) + " others are";
        }

        private static string N(int n) { return n.ToString(CultureInfo.InvariantCulture); }
    }
}
