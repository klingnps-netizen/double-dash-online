using System.Globalization;

namespace Ddo.Ui
{
    /// <summary>
    /// Every sentence the window shows, in one place. Plain English, no jargon, no addresses.
    /// Sentences shared with other packages come from Ddo.Texts and are only passed through here.
    /// Honesty rule (DESIGN 7.7.1, 7.7.10, 7.8): nothing here promises long-distance play, and the
    /// window says plainly that rooms live in this window, not in the game's own menus.
    /// </summary>
    public static class UiTexts
    {
        public const string Dot = "  \u00B7  ";
        public const string Ellipsis = "...";

        // ---- wordmark and window -----------------------------------------------------------------
        public const string WindowTitle = Proto.AppName;
        public const string WordmarkTop = "DOUBLE DASH";
        public const string WordmarkBottom = "ONLINE";
        public const string Tagline = "Race your friends over the internet, each on your own screen.";

        public static string Version(string version)
        {
            return "Version " + version;
        }

        // ---- hints (bottom bar) ------------------------------------------------------------------
        public const string HintChoose = "Choose";
        public const string HintBack = "Back";
        public const string HintMove = "Move";
        public const string HintDelete = "Delete";
        public const string HintPaste = "Paste";
        public const string HintCopyCode = "Copy code";
        public const string HintCopyInvite = "Copy invite";
        public const string HintFullscreen = "Full screen";
        public const string HintCancel = "Cancel";
        public const string KeyEnter = "Enter";
        public const string KeyEsc = "Esc";
        public const string KeyArrows = "Arrows";
        public const string KeyBackspace = "Backspace";
        public const string KeyCtrlV = "Ctrl+V";
        public const string KeyCtrlC = "Ctrl+C";
        public const string KeyF11 = "F11";
        public const string PadA = "A";
        public const string PadB = "B";
        public const string PadX = "X";
        public const string PadY = "Y";
        public const string PadStick = "Stick";

        // ---- common buttons ----------------------------------------------------------------------
        public const string Back = "Back";
        public const string Cancel = "Cancel";
        public const string On = "ON";
        public const string Off = "OFF";
        public const string Stay = "Stay";

        // ---- main menu ---------------------------------------------------------------------------
        public const string MenuOnlineRace = "ONLINE RACE";
        public const string MenuOnlineRaceSub = "Create a room or join a friend's room.";
        public const string MenuConnectionTest = "Connection Test";
        public const string MenuSettings = "Settings";
        public const string MenuQuit = "Quit";
        public const string HowTitle = "HOW IT WORKS";
        public const string How1 = "Create a room, or join one with the code a friend sends you.";
        public const string How2 = "The game starts by itself. In its menu, choose ONLINE RACE.";
        public const string How3 = "When everyone is in, the host starts the race.";
        public const string HonestTitle = "GOOD TO KNOW";
        public const string Honest1 = "This is an early version. It has been played over the internet, but not yet by many people or on many kinds of connection.";
        public const string Honest2 = "If friends live far apart, the host can choose a longer button delay in the lobby. The dots beside the names show if it fits.";
        public const string Honest3 = "Rooms are made in this window for now, not inside the game's own menus.";

        public static string PlayingAs(string name)
        {
            return "Playing as " + name;
        }

        // ---- online race -------------------------------------------------------------------------
        public const string OnlineTitle = "ONLINE RACE";
        public const string OnlineSub = "Up to 8 players in a room. Whoever creates the room is the host.";
        public const string CreateRoom = "CREATE A ROOM";
        public const string CreateRoomSub = "You host. Friends connect straight to this PC, so keep it on until you are done.";
        public const string JoinRoom = "JOIN A ROOM";
        public const string JoinRoomSub = "Enter the room code or the invite your host sent you.";
        public const string NameRow = "Your name";
        public const string NameTitle = "YOUR NAME";
        public const string NamePrompt = "This is what friends see in the lobby. Up to 20 characters.";
        public const string HostHintUnknown = "Not sure you can host? Run the Connection Test from the main menu first.";
        public const string CodeRevealsAddress = "A room code or invite contains the host's internet address. Share it only with people you trust.";

        // ---- creating / joining ------------------------------------------------------------------
        public const string CreatingTitle = "CREATING YOUR ROOM";
        public const string CreatingSub = "Checking your connection and opening the room. This takes a few seconds.";
        public const string JoiningTitle = "JOINING";
        public const string JoiningSub = "Asking the host to let you in. This can take up to 10 seconds.";

        // ---- join a room -------------------------------------------------------------------------
        public const string JoinTitle = "JOIN A ROOM";
        public const string JoinSub = Texts.EnterCode;
        public const string KeyDelete = "Delete";
        public const string KeyPaste = "Paste";
        public const string KeyClear = "Clear";
        public const string JoinNow = "Join";
        public const string PasteNothing = "There is nothing to paste. Copy the code or invite first.";
        public const string PasteNoCode = "Couldn't find a room code in what you pasted.";
        public const string InviteRead = "Invite read. Joining...";
        public const string LanTitle = "ROOMS ON YOUR HOME NETWORK";
        public const string LanSearching = "Looking...";
        public const string LanNone = "None found. A room hosted on the same Wi-Fi or router shows up here.";
        public const string LanSearchAgain = "Look again";
        public const string LanJoinHint = "Choose a room to join it without a code.";

        public static string CodeProgress(int typed)
        {
            int left = RoomCode.Length - typed;
            if (typed <= 0) return "A room code has 12 characters. You can also paste a long invite.";
            if (left <= 0) return "";
            return left == 1 ? "1 more character." : Number(left) + " more characters.";
        }

        public static string LanRoomLabel(string hostName, int players, int max)
        {
            return hostName + "'s room";
        }

        public static string LanRoomCount(int players, int max)
        {
            return Number(players) + "/" + Number(max);
        }

        // ---- lobby -------------------------------------------------------------------------------
        public const string LobbyTitle = "LOBBY";
        public const string RoomCodeLabel = "ROOM CODE";
        public const string NoRoomCodeHost = "No room code for this room. Use Copy invite instead.";
        public const string NoRoomCodeGuest = "This room was joined by invite. Ask the host for the invite to bring more friends.";
        public const string CopyCode = "Copy code";
        public const string CopyInvite = "Copy invite";
        public const string CodeCopied = "Room code copied. Paste it to your friends.";
        public const string InviteCopied = "Invite copied. Paste it to your friends.";
        public const string CopyFailed = "Couldn't copy. Another program is using the clipboard. Try again.";
        public const string OpenSeat = "Open seat";
        public const string TagHost = "HOST";
        public const string TagYou = "YOU";
        public const string StartRace = "START RACE";
        public const string ReadyToStart = "Everyone is ready. Start when you like.";
        /// <summary>The room lets the host start although somebody is not ready; why = the room's reason.</summary>
        public static string StartWithout(string why)
        {
            return why.Trim() + " You can start without them.";
        }
        public const string GuestWaiting = "Waiting for the host to start the race.";
        public const string ButtonDelay = "Button delay";

        public static string DelayName(int frames)
        {
            return frames <= 2 ? "Short" : (frames == 3 ? "Normal" : "Long");
        }
        public static string DelayChanged(int frames)
        {
            return "Button delay: " + DelayName(frames).ToLowerInvariant() + ", for pings up to about " + Number(Proto.RttGreenMs(frames)) + " ms. Everyone's game starts again.";
        }

        public const string ToggleAuto = "Auto start";
        public const string ToggleSameDolphin = "Same Dolphin only";
        public const string RestartGame = "Restart game";
        public const string LeaveRoom = "Leave room";
        public const string CloseRoom = "Close room";
        public const string ConfirmLeaveTitle = "LEAVE THE ROOM?";
        public const string ConfirmLeaveText = "Your game will close. While the room is still in the lobby you can join again with the same code.";
        public const string ConfirmLeaveYes = "Leave";
        public const string ConfirmCloseTitle = "CLOSE THE ROOM?";
        public const string ConfirmCloseText = "You are the host. Closing the room ends it for everyone and closes your game.";
        public const string ConfirmCloseYes = "Close room";
        public const string LinksTitle = "CONNECTIONS";
        public const string YourGameTitle = "YOUR GAME";
        public const string LinksAlone = "Connections are checked as soon as a friend joins.";
        public const string LinksMeasuring = "Measuring the connections between players...";
        public const string DolphinDiffers = "Other Dolphin version";

        public static string RoomOf(string hostName, int players, int max)
        {
            return hostName + "'s room" + Dot + Number(players) + " of " + Number(max) + " players";
        }

        public static string HostWaitingOn(string why)
        {
            return "The host is waiting: " + why;
        }

        public static string LinksConnectingMany(int pairs)
        {
            return "Still connecting " + Number(pairs) + " pairs of players.";
        }

        public static string PathSuffix(LinkPath path)
        {
            switch (path)
            {
                case LinkPath.ViaHost: return " (through the host)";
                case LinkPath.Lan: return " (home network)";
                default: return "";
            }
        }

        public static string SlowestLink(int ms, LinkPath path)
        {
            return "Slowest link: " + Number(ms) + " ms" + PathSuffix(path);
        }

        public static string LimitGood(int inputDelay)
        {
            return "Every link is within the " + Number(Proto.RttGreenMs(inputDelay)) + " ms that a " + DelayName(inputDelay).ToLowerInvariant() + " button delay is meant for.";
        }

        public static string LimitFair(string nameA, string nameB, int ms, int inputDelay)
        {
            return nameA + " and " + nameB + " are " + Number(ms) + " ms apart, a little more than the " + Number(Proto.RttGreenMs(inputDelay))
                + " ms this button delay is meant for. The race may slow down at times." + LongerHelps(inputDelay);
        }

        public static string LimitPoor(string nameA, string nameB, int ms, int inputDelay)
        {
            return nameA + " and " + nameB + " are " + Number(ms) + " ms apart. This button delay is meant for up to " + Number(Proto.RttGreenMs(inputDelay))
                + " ms, so expect slow motion." + LongerHelps(inputDelay);
        }

        private static string LongerHelps(int inputDelay)
        {
            return inputDelay >= Proto.MaxInputDelay ? "" : " The host can choose a longer button delay below.";
        }

        // ---- player cards ------------------------------------------------------------------------
        public const string StageNotRunning = "Game not running";
        public const string StageStarting = "Game is starting";
        public const string StageBooted = "In the game's menus";
        public const string StageWaiting = "Ready at Online Race";
        public const string StageSearching = "Looking for the others";
        public const string StageLinked = "Linked";
        public const string StageRacing = "Racing";
        public const string LinkAlone = "Waiting for others";
        public const string LinkMeasuring = "Measuring";
        public const string LinkGood = "Good";
        public const string LinkFair = "OK";
        public const string LinkPoor = "Slow";
        public const string LinkViaHost = "via host";

        public static string LinkLine(string word, int ms, bool viaHost)
        {
            string line = word + Dot + Number(ms) + " ms";
            return viaHost ? line + Dot + LinkViaHost : line;
        }

        public static string LinkConnectingTo(int howMany)
        {
            return howMany == 1 ? "Connecting to 1 player" : "Connecting to " + Number(howMany) + " players";
        }

        public static string Speed(int percent)
        {
            return "Speed " + Number(percent) + "%";
        }

        public static string SlotBadge(int slot)
        {
            return "P" + Number(slot + 1);
        }

        // ---- "your game" guidance ----------------------------------------------------------------
        public const string GuideStarting = "Your game is starting. The first start can take a little while. Alt+Tab switches between the game and this window.";
        public const string GuideNotRunning = "Your game is not running. Press Restart game.";
        public const string GuideExited = "Your game closed. Press Restart game to open it again.";
        /// <summary>The engine's own reason, then what to do about it.</summary>
        public static string GuideExitedBecause(string reason)
        {
            return reason.Trim() + " Press Restart game to open it again.";
        }
        /// <summary>Shown as a toast when the game opens: from then on the controller belongs to the game.</summary>
        public const string PadBelongsToGame = "While the game is open, the controller drives the game. Use the keyboard or mouse in this window.";
        /// <summary>Shown instead when Dolphin has no controller. The controller settings are copied at every start of the game.</summary>
        public static string NoController(string problem)
        {
            return problem.Trim() + " Then press Restart game.";
        }
        public const string GuideBooted = "In the game: press START at the title screen, choose ONLINE RACE and confirm. The game then waits for everyone. Alt+Tab brings you back to this window, Alt+Enter leaves full screen.";
        public const string GuideWaiting = "You are ready. Leave the game on its waiting screen until the host starts.";
        public const string GuideWaitingHost = "You are ready. Leave the game on its waiting screen. When everyone is ready, press START RACE in this window.";

        // The app holds a game back for 20 seconds only. In a slow lobby the games find each other
        // before START RACE was pressed; nobody may begin in the game then.
        public const string GuideAheadHost = "Your game is already looking for the others. Don't press anything in it yet: first press START RACE in this window, when everyone is ready. If it went back to its title screen, choose ONLINE RACE again.";
        public const string GuideAheadGuest = "Your game is already looking for the others. Don't press anything in it yet: the host starts the race. If it went back to its title screen, choose ONLINE RACE again.";

        // In the game, A or START on the "N games are connected" screen begins with the games that are
        // there at that moment, whoever presses it, and that player then runs the race menus. So one
        // person does it, at the full number: the room's host. After the menus every player, the host
        // too, enters the race with A ("Awaiting entries... Press the A Button to enter").
        public static string GuideLinkingHost(int games)
        {
            string wait = "Wait until your game says that " + Number(games) + " games are connected. Only then press START in it - you, nobody else.";
            return games > 2 ? wait + " Whoever is missing at that moment is left out." : wait;
        }

        public static string GuideLinkedHost(int games)
        {
            return "Everyone's game is linked. When yours says that " + Number(games) + " games are connected, press START in it - you, nobody else. Then pick the race settings.";
        }

        /// <summary>name = the one player whose game is missing, or null when there are more. there = games without the missing ones.</summary>
        public static string GuideLinkingHostWithout(string name, int missing, int games, int there)
        {
            return NotYet(name, missing, "there")
                + " Wait until yours says that " + Number(games) + " games are connected, or press START when it says " + Number(there)
                + " to race without them. You press it, nobody else.";
        }

        /// <summary>
        /// The room says racing, but a game is still looking for the others: it was left out at START, or
        /// START was not pressed yet after all. The words fit both. there = games including the missing ones.
        /// </summary>
        public static string GuideRacingHostWithout(string name, int missing, int there)
        {
            return NotYet(name, missing, "connected") + " If your game still asks for START, wait until it says " + Number(there)
                + " games are connected. If you are past that, race on; Back to lobby lets everyone in again.";
        }

        private static string NotYet(string name, int missing, string what)
        {
            return (name != null ? name + "'s game is not " : Number(missing) + " games are not ") + what + " yet.";
        }

        public const string GuideLinkingGuest = "Don't press A or START in the game yet: the host does that when everyone is connected. Later, when your game shows \"Awaiting entries\", press A once to enter the race; before that, the stick picks your driver, partner and kart.";
        public const string GuideRacingHost = "Pick the race settings in the game. When it shows \"Awaiting entries\", every player presses A once, you too. Before you press A, the stick picks your driver and kart, and player 1 can choose four tracks for a cup.";
        public const string GuideRacingGuest = "The host picks the race settings. Press nothing in the game until it shows \"Awaiting entries\". Pick your driver, partner and kart there with the stick, then press A once to enter the race.";
        public const string GuideAloneHost = "No other game is linked any more. Press Back to lobby: then everyone can join in again.";
        public const string GuideAloneGuest = "No other game is linked any more. Everyone can join in again when the host presses Back to lobby.";
        public const string GuideNotInHost = "Your game is not connected with the others yet. Leave it on its waiting screen. If they race without it, press Back to lobby when they have finished: then all games start together again.";
        public const string GuideNotInGuest = "Your game is not connected with the others yet. Leave it on its waiting screen. If they race without it, you can join in again when the host presses Back to lobby.";
        public const string GuideLeftOutHost = "The others play on without your game. When they have finished, press Back to lobby: then all games start together again.";
        public const string GuideLeftOutGuest = "The others play on without your game. You can join in again when the host presses Back to lobby.";
        public const string TipScreenDivision = "With 2 to 4 players, the player who picks the race settings should set Screen Division to one screen, so everyone gets a full screen.";

        // ---- match running -----------------------------------------------------------------------
        public const string LinkingTitle = "LINKING UP";
        public const string LinkingSub = "The games find each other, then the host presses START in the game. Alt+Tab takes you there.";
        public const string RacingTitle = "RACE ON";
        public const string RacingSub = "The race runs in the game window. Alt+Tab switches between the game and this page.";
        public const string PlayersTitle = "PLAYERS";
        public const string WhatHappened = "WHAT HAPPENED";
        public const string NothingYet = "Nothing to report.";
        public const string BackToLobby = "Back to lobby";
        public const string ConfirmLobbyTitle = "BACK TO THE LOBBY?";
        public const string ConfirmLobbyText = "This ends the race for everyone. All games start again and the room stays open.";
        public const string ConfirmLobbyYes = "End the race";
        public const string ConfirmRestartTitle = "RESTART YOUR GAME?";
        public const string ConfirmRestartText = "Your game closes and opens again. During a race that takes you out of it; the others race on without you.";
        public const string ConfirmRestartYes = "Restart";
        public const string KeepRacing = "Keep racing";
        public const string NoteHost = "For another race just carry on in the game. \"Back to lobby\" is for letting players in again or changing the settings.";
        public const string NoteGuest = "For another race just carry on in the game. The host can bring everyone back to the lobby to let players in again.";
        public const string DropNote = "When a player drops in a race, the picture may stop for some seconds. Then the race goes on, and their kart stands still.";
        public const string SlowPcNote = "One slow or paused PC slows the race for everyone.";

        // ---- first-run setup ---------------------------------------------------------------------
        public const string SetupTitle = "FIRST-TIME SETUP";
        public const string SetupSub = "Two things are needed, once: the Dolphin emulator and your own copy of the game.";
        public const string SetupStep1 = "DOLPHIN";
        public const string SetupStep2 = "YOUR GAME DISC";
        public const string SetupStep3 = "BUILD YOUR ONLINE COPY";
        public const string SetupDolphinLooking = "Looking for Dolphin in the usual places...";
        public const string SetupDolphinMissing = "Dolphin was not found. Choose Dolphin.exe from the folder where you unpacked Dolphin.";
        public const string SetupDolphinChoose = "Choose Dolphin.exe";
        public const string SetupDiscNone = "Choose your disc image, or drag the file onto this window (.rvz, .iso or .gcm).";
        public const string SetupDiscChecking = "Checking the disc image...";
        public const string SetupDiscChoose = "Choose disc image";
        public const string SetupDiscNote = "It must be the USA version, revision 0. Your file is only read, never changed.";
        public const string SetupDiscGood = "This is the right game.";
        public const string SetupDiscBad = "That file is not the game this app needs. It must be Mario Kart: Double Dash!! (USA), revision 0.";
        public const string SetupStart = "START SETUP";
        public const string SetupRetry = "TRY AGAIN";
        public const string SetupStartHint = "Makes a private, patched copy of the game on this PC. It takes a few minutes and about 1.5 GB of space.";
        public const string SetupNeedBoth = "Choose Dolphin and your disc image first.";
        public const string SetupCancelled = "Setup was cancelled. Nothing was left half done.";
        public const string SetupFootnote = "Nothing is downloaded. No game files come with this app - it uses your own disc image.";
        public const string SetupWorking = "Working...";
        public const string SetupDolphinFilter = "Dolphin (Dolphin.exe)|Dolphin.exe|Programs (*.exe)|*.exe";
        public const string SetupDiscFilter = "GameCube disc images (*.rvz;*.iso;*.gcm)|*.rvz;*.iso;*.gcm|All files (*.*)|*.*";
        public const string SetupDolphinPickTitle = "Choose Dolphin.exe";
        public const string SetupDiscPickTitle = "Choose your Mario Kart: Double Dash!! disc image";
        public const string ConfirmCancelSetupTitle = "STOP THE SETUP?";
        public const string ConfirmCancelSetupText = "The setup has not finished. You can start it again at any time.";
        public const string ConfirmCancelSetupYes = "Stop setup";
        public const string KeepGoing = "Keep going";

        public static string SetupDolphinFound(string version)
        {
            return string.IsNullOrEmpty(version) ? "Dolphin found." : "Dolphin found (version " + version + ").";
        }

        public static string SetupPercent(int percent)
        {
            return Number(percent) + "%";
        }

        // ---- connection test ---------------------------------------------------------------------
        public const string TestTitle = "CONNECTION TEST";
        public const string TestSub = "Checks whether friends can connect to this PC when you host.";
        public const string TestRun = "Run the test";
        public const string TestRunAgain = "Run it again";
        public const string TestIdle = "Not tested yet.";
        public const string TestIdleDetail = "The test asks two public servers (run by Google and Cloudflare) how your connection looks from outside, and asks your router to open one port. Nothing else is sent.";
        public const string TestRunning = "Testing your connection...";
        public const string TestRunningDetail = "This takes a few seconds.";
        public const string TestYes = "Good. Friends can connect to you directly.";
        public const string TestProbably = "Probably fine. Most friends will be able to connect to you.";
        public const string TestUnlikely = "Difficult router. Let a friend host, or forward UDP port 47820 to this PC.";
        public const string TestHomeOnly = "You can't host over the internet from this connection. You can still join a friend's room, or host on your home network.";
        public const string TestNatOpen = "This PC is on the internet directly.";
        public const string TestNatEasy = "Your router is the easy kind: friends can usually find their way in.";
        public const string TestNatDifficult = "Your router is the difficult kind: it changes the way in for every connection, so friends often can't reach you.";
        public const string TestNatNoAnswer = "The test servers did not answer. You may be offline, or something is blocking the test.";
        public const string TestUpnpYes = "Your router opened the port by itself.";
        public const string TestUpnpNo = "Your router did not open the port by itself.";
        public const string TestJoinTip = "Joining a friend's room works from almost any connection. This test is about hosting.";
        public const string TestDistanceTip = "The test says nothing about speed. Once your friends are in the room, the lobby shows how quick each connection is.";

        // ---- settings ----------------------------------------------------------------------------
        public const string SettingsTitle = "SETTINGS";
        public const string SettingsSub = "Changes are saved straight away.";
        public const string SettingsName = "Your name";
        public const string SettingsDolphin = "Dolphin";
        public const string SettingsDisc = "Game disc image";
        public const string SettingsGameFullscreen = "Start the game full screen";
        public const string SettingsWindowFullscreen = "This window full screen (F11)";
        public const string SettingsDup = "Send everything twice";
        public const string SettingsDupSub = "Hides small internet hiccups in rooms you host. Uses a little more data.";
        public const string SettingsLogs = "Open the logs folder";
        public const string SettingsLogsSub = "Two plain-English log files. They never contain room codes or addresses.";
        public const string SettingsNotSet = "Not chosen";
        public const string SettingsDolphinSaved = "Dolphin location saved.";
        public const string SettingsNameSaved = "Name saved.";
        public const string ConfirmDiscTitle = "USE THIS DISC IMAGE?";
        public const string ConfirmDiscText = "The private online copy of the game will be built again from this file. That takes a few minutes.";
        public const string ConfirmDiscYes = "Build again";

        // ---- on-screen keyboard ------------------------------------------------------------------
        public const string KbShift = "abc / ABC";
        public const string KbSpace = "Space";
        public const string KbDelete = "Delete";
        public const string KbDone = "Done";

        // ---- window problems ---------------------------------------------------------------------
        public const string WindowProblem = "Something went wrong in this window. If it keeps happening, restart the app and send the developers the logs folder.";
        public const string DropNotHere = "Drop a disc image on the setup or settings page.";

        private static string Number(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
