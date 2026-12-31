using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Ddo.App
{
    /// <summary>
    /// What the command line asked for. A player starts the app with no arguments; everything here
    /// except --version exists so several instances can be run and driven on one PC for tests.
    ///
    ///   --version                 print the version line and exit (no window)
    ///   --data-root DIR           DIR plays the part of %APPDATA% (data folder = DIR\DoubleDashOnline)
    ///   --no-game                 never start Dolphin (rooms and the network still work)
    ///   --test-loopback A         TEST MODE: everything this instance does on the network stays on
    ///                             this PC. Its overlay socket and its Dolphin port bind the loopback
    ///                             address A (127.x.x.x); no STUN, no UPnP, no DNS; any datagram for
    ///                             an address outside 127.0.0.0/8 is refused and counted.
    ///   --test-peers A,B          TEST MODE: the other instances' loopback addresses; they stand in
    ///                             for "the home network" when rooms are searched for.
    ///   --test-public A           TEST MODE: the internet address the connection test pretends to
    ///                             have found (so a 12-character room code can be made). Nothing is
    ///                             ever sent to it.
    ///   --test-skip-setup         TEST MODE: behave as if first-run setup were done, with a made-up
    ///                             build fingerprint (the same in every test instance). Needs
    ///                             --test-loopback, and switches the game off like --no-game.
    ///   --test-plain-ring         TEST MODE: for made-up consoles: carry their race packets as they are and
    ///                             leave the game's button delay alone. --test-skip-setup does this too.
    ///   --test-dolphin-user DIR   TEST MODE: DIR stands in for the player's normal Dolphin settings folder.
    ///   --test-link D,J,L         TEST MODE: everything this instance sends arrives D ms late plus up to J ms
    ///                             more, and L percent of it not at all.
    ///   --script FILE             drive the real window from a script (see ScriptRunner)
    ///   --result FILE             where the script writes what it saw
    /// </summary>
    internal sealed class AppOptions
    {
        public bool VersionOnly;
        public string DataRoot;
        public bool NoGame;
        public IPAddress TestLoopback;
        public IPAddress[] TestPeers = new IPAddress[0];
        public IPAddress TestPublic;
        public bool TestSkipSetup;
        /// <summary>For made-up consoles: carry the game's race ring as it is instead of bypassing it. Follows TestSkipSetup.</summary>
        public bool PlainRing;
        public string TestDolphinUser;
        public LinkImpairment TestLink;
        public string ScriptFile;
        public string ResultFile;
        /// <summary>Plain English when the command line could not be understood, else null.</summary>
        public string Problem;

        public bool TestMode { get { return TestLoopback != null; } }
        public bool Scripted { get { return !string.IsNullOrEmpty(ScriptFile); } }

        public static AppOptions Parse(string[] args)
        {
            AppOptions o = new AppOptions();
            if (args == null) return o;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? "";
                string value = i + 1 < args.Length ? args[i + 1] : null;
                switch (a)
                {
                    case "--version":
                        o.VersionOnly = true;
                        break;
                    case "--no-game":
                        o.NoGame = true;
                        break;
                    case "--test-skip-setup":
                        o.TestSkipSetup = true;
                        o.PlainRing = true;
                        o.NoGame = true;
                        break;
                    case "--test-dolphin-user":
                        if (value == null) { o.Problem = "--test-dolphin-user needs a folder."; return o; }
                        o.TestDolphinUser = value;
                        i++;
                        break;
                    case "--test-link":
                        {
                            string[] parts = (value ?? "").Split(',');
                            int delay;
                            int jitter;
                            double loss;
                            if (parts.Length != 3 || !int.TryParse(parts[0], out delay) || !int.TryParse(parts[1], out jitter)
                                || !double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out loss)
                                || delay < 0 || delay > 1000 || jitter < 0 || jitter > 1000)
                            {
                                o.Problem = "--test-link needs DELAY,JITTER,LOSS (ms, ms, percent).";
                                return o;
                            }
                            o.TestLink = new LinkImpairment();
                            o.TestLink.DelayMs = delay;
                            o.TestLink.JitterMs = jitter;
                            o.TestLink.LossPercent = loss;
                            i++;
                            break;
                        }
                    case "--test-plain-ring":
                        o.PlainRing = true;
                        break;
                    case "--data-root":
                        if (value == null) { o.Problem = "--data-root needs a folder."; return o; }
                        o.DataRoot = value;
                        i++;
                        break;
                    case "--script":
                        if (value == null) { o.Problem = "--script needs a file."; return o; }
                        o.ScriptFile = value;
                        i++;
                        break;
                    case "--result":
                        if (value == null) { o.Problem = "--result needs a file."; return o; }
                        o.ResultFile = value;
                        i++;
                        break;
                    case "--test-loopback":
                        o.TestLoopback = Loopback(value);
                        if (o.TestLoopback == null) { o.Problem = "--test-loopback needs an address that starts with 127."; return o; }
                        i++;
                        break;
                    case "--test-peers":
                        {
                            if (value == null) { o.Problem = "--test-peers needs addresses."; return o; }
                            List<IPAddress> list = new List<IPAddress>();
                            string[] parts = value.Split(',');
                            for (int k = 0; k < parts.Length; k++)
                            {
                                IPAddress p = Loopback(parts[k].Trim());
                                if (p == null) { o.Problem = "--test-peers takes only addresses that start with 127."; return o; }
                                list.Add(p);
                            }
                            o.TestPeers = list.ToArray();
                            i++;
                            break;
                        }
                    case "--test-public":
                        {
                            IPAddress p;
                            if (value == null || !IPAddress.TryParse(value, out p) || p.AddressFamily != AddressFamily.InterNetwork)
                            {
                                o.Problem = "--test-public needs an IPv4 address.";
                                return o;
                            }
                            o.TestPublic = p;
                            i++;
                            break;
                        }
                    default:
                        o.Problem = "Unknown option: " + a;
                        return o;
                }
            }
            if ((o.TestPeers.Length > 0 || o.TestPublic != null || o.TestSkipSetup || o.PlainRing || o.TestLink != null || o.TestDolphinUser != null || o.ScriptFile != null) && o.TestLoopback == null)
            {
                // A scripted window must never be able to open a room on the real network.
                o.Problem = "--test-peers, --test-public, --test-skip-setup, --test-plain-ring, --test-link, --test-dolphin-user and --script only work together with --test-loopback.";
            }
            return o;
        }

        private static IPAddress Loopback(string text)
        {
            IPAddress a;
            if (string.IsNullOrEmpty(text) || !IPAddress.TryParse(text, out a)) return null;
            if (a.AddressFamily != AddressFamily.InterNetwork || !IPAddress.IsLoopback(a)) return null;
            return a;
        }
    }
}
