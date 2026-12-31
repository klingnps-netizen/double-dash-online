using System.Text;

namespace Ddo
{
    /// <summary>
    /// Player-facing sentences that more than one package needs, so the room service, the room
    /// client and the window always say the same thing. Plain English, no jargon, no addresses.
    /// </summary>
    public static class Texts
    {
        // ---- joining --------------------------------------------------------------------------
        public const string EnterCode = "Type or paste the room code your host sent you.";
        public const string BadCode = "That code isn't right. Check it with the host.";
        public const string BadInvite = "That invite is damaged. Ask the host to copy it again.";
        public const string RefusedVersion = "You and the host have different versions of the online mod.";
        public const string RefusedBuild = "Your game files don't match the host's. Everyone needs the same game version and the same online patch.";
        public const string RefusedFull = "That room is full.";
        public const string RefusedClosed = "Couldn't join. That game has already started.";
        public const string RefusedRate = "Too many tries. Wait half a minute and try again.";
        public const string NoAnswer = "Couldn't reach the host. Check the code, and ask the host to run the connection test.";
        public const string HomeNetworkOnlyCode = "That room can only be joined from the host's home network.";

        // ---- room ends --------------------------------------------------------------------------
        public const string HostClosed = "The host closed the game.";
        public const string HostLost = "Lost connection to the host.";
        public const string YouLeft = "You left the room.";
        public const string Dropped = "You were disconnected from the room.";

        // ---- lobby --------------------------------------------------------------------------------
        public const string WaitingForFriend = "Waiting for a friend to join.";
        public const string MatchRunning = "The match has already started.";
        public const string LinkingSlow = "Linking is taking longer than usual. Everyone should be on the game's \"Looking for systems\" screen.";
        public const string FrameTooBig = "The game sent a network packet that is too large to carry. Tell the developers - the race may not start.";
        public const string XlinkRunning = "Another program is using the port the game needs (is XLink Kai running?). Close it and try again.";

        public static string ForRefusal(string refuseCode)
        {
            switch (refuseCode)
            {
                case RefuseCode.Version: return RefusedVersion;
                case RefuseCode.Build: return RefusedBuild;
                case RefuseCode.Full: return RefusedFull;
                case RefuseCode.Closed: return RefusedClosed;
                case RefuseCode.BadCode: return BadCode;
                case RefuseCode.Rate: return RefusedRate;
                case "noanswer": return NoAnswer;
                default: return null;
            }
        }

        public static string ForClose(RoomCloseReason reason)
        {
            switch (reason)
            {
                case RoomCloseReason.HostClosed: return HostClosed;
                case RoomCloseReason.HostLost: return HostLost;
                case RoomCloseReason.Dropped: return Dropped;
                default: return YouLeft;
            }
        }

        public static string Joined(string name) { return name + " joined."; }
        public static string Left(string name) { return name + " left."; }
        public static string Lost(string name) { return name + " lost connection."; }
        public static string StillConnecting(string nameA, string nameB) { return "Still connecting " + nameA + " and " + nameB + "."; }
        public static string WaitingForGame(string name) { return "Waiting for " + name + "'s game to start."; }
        public static string WaitingForOnlineRace(string name) { return "Waiting for " + name + " to choose Online Race in the game."; }
        public static string DifferentDolphin(string name) { return name + " has a different Dolphin version."; }
        public static string BackToLobbyBecause(string name) { return name + " lost connection. Everyone is back in the lobby."; }
        /// <summary>A player is gone while the consoles are already racing (or in the menus before a race).</summary>
        public static string RaceGoesOnLeft(string name) { return Left(name) + " The race goes on without them."; }
        public static string RaceGoesOnLost(string name) { return name + " lost connection. The race goes on without them."; }
        public static string RaceGoesOnGameClosed(string name) { return name + "'s game has closed. The race goes on without them."; }
        /// <summary>The game ends a race once all karts but one have finished, so with two missing it never does.</summary>
        public const string RaceNeedsHostToEnd = "Two or more players are gone. The race still ends by itself once enough of the others have finished. If it does not, the host presses \"Back to lobby\".";
        /// <summary>A player pressed Leave while a match was on.</summary>
        public static string LeftDuringMatch(string name) { return Left(name) + " Everyone is back in the lobby."; }

        /// <summary>What Dolphin's on-screen text says while the barrier holds: "Waiting for the others... 5/8".</summary>
        public static string OsdWaiting(int ready, int total)
        {
            return "Waiting for the others... " + ready + "/" + total;
        }

        /// <summary>
        /// A display name made safe: control characters removed, trimmed, at most MaxNameLength
        /// characters, "Player" if nothing is left. Apply to every name that arrives over the network.
        /// </summary>
        public static string CleanName(string name)
        {
            if (name == null) return Proto.DefaultPlayerName;
            StringBuilder sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsControl(c) || char.IsSurrogate(c)) continue;
                if (c == '\u200B' || c == '\u200E' || c == '\u200F' || c == '\u202E' || c == '\uFEFF') continue;
                sb.Append(c);
            }
            string clean = sb.ToString().Trim();
            if (clean.Length > Proto.MaxNameLength) clean = clean.Substring(0, Proto.MaxNameLength).Trim();
            return clean.Length == 0 ? Proto.DefaultPlayerName : clean;
        }
    }
}
