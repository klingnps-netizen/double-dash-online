using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// NetL2 self-tests.
    ///
    ///   NetL2.SelfTest.exe                 run everything (the real-socket soak runs for 3 s)
    ///   NetL2.SelfTest.exe -long           the same, with the real-socket soak at a full 60 s
    ///   NetL2.SelfTest.exe filter dhcp     only tests whose name contains one of the words
    ///   NetL2.SelfTest.exe -list           list the test names
    ///   NetL2.SelfTest.exe -hub ...        not a test: run the L2 stack for several Dolphins on this PC (see Hub)
    ///
    /// Nothing here touches a real network: every socket is bound to 127.x.x.x on a port chosen by
    /// Windows, and the default game port (34523) is never used by a test.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "-hub") return Hub(args);
                    if (args[i] == "-long") SoakTests.Long = true;
                }
            }

            TestRunner r = new TestRunner("netl2");
            FilterTests.Register(r);
            DhcpTests.Register(r);
            SwitchTests.Register(r);
            EarlyTests.Register(r);
            PortTests.Register(r);
            StackTests.Register(r);
            SoakTests.Register(r);
            FuzzTests.Register(r);
            SiteTests.Register(r);
            GoneTests.Register(r);
            return r.Run(args);
        }

        /// <summary>
        /// Lab mode for the experiments agent and for trying the game by hand without the overlay:
        ///
        ///   NetL2.SelfTest.exe -hub [-players N] [-port P] [-bind 127.0.0.1] [-barrier dhcp|frames|off]
        ///                           [-strict] [-norelease] [-pcap FILE] [-seconds S]
        ///
        /// Listens on one loopback port (default 34523, the port Dolphin's XLink Kai adapter talks
        /// to), seats each Dolphin by its adapter address (BBA_MAC = 00:09:bf:77:01:01 for seat 0,
        /// ...:02 for seat 1, and so on), answers DHCP and gateway ARP, and switches frames between
        /// the seats through the same filter the product uses. With the default barrier, addresses
        /// are held until all N games have asked, then given to all at once.
        /// Stops after S seconds (default: runs until Ctrl+C). -pcap captures seat 0's traffic.
        /// </summary>
        private static int Hub(string[] args)
        {
            int players = 2;
            int seconds = 0;
            string capture = null;
            bool autoRelease = true;
            DolphinPortOptions portOptions = new DolphinPortOptions();
            SwitchOptions switchOptions = new SwitchOptions();
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (a == "-hub") continue;
                    else if (a == "-strict") switchOptions.Filter.StrictPorts = true;
                    else if (a == "-norelease") autoRelease = false;
                    else if (a == "-players") players = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    else if (a == "-port") portOptions.Port = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    else if (a == "-bind") portOptions.BindAddress = args[++i];
                    else if (a == "-seconds") seconds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    else if (a == "-pcap") capture = args[++i];
                    else if (a == "-barrier")
                    {
                        string mode = args[++i];
                        if (mode == "dhcp") switchOptions.Barrier = BarrierMode.HoldDhcp;
                        else if (mode == "frames") switchOptions.Barrier = BarrierMode.HoldFrames;
                        else if (mode == "off") switchOptions.Barrier = BarrierMode.Off;
                        else throw new FormatException();
                    }
                    else throw new FormatException();
                }
            }
            catch (Exception)
            {
                Console.WriteLine("Usage: NetL2.SelfTest.exe -hub [-players N] [-port P] [-bind 127.0.0.1] [-barrier dhcp|frames|off] [-strict] [-norelease] [-pcap FILE] [-seconds S]");
                return 2;
            }

            SystemClock clock = new SystemClock();
            ConsoleLog log = new ConsoleLog();
            LocalHub hub;
            try
            {
                hub = L2Factory.CreateLocalHub(portOptions, players, switchOptions, clock, log);
                hub.AutoRelease = autoRelease;
                hub.Start();
            }
            catch (PortBusyException)
            {
                Console.WriteLine("The port is already in use on this PC (is XLink Kai or another copy running?).");
                return 3;
            }
            catch (ArgumentException)
            {
                Console.WriteLine("Could not start: check -players (1 to 8), -port and -bind (a 127.x.x.x address).");
                return 2;
            }

            List<string> lines = new List<string>();
            object gate = new object();
            for (int i = 0; i < players; i++)
            {
                int seat = i;
                hub.GetSwitch(i).Warning += delegate(SwitchWarning w)
                {
                    lock (gate) { lines.Add("WARNING seat " + seat + ": " + w.Kind + " - " + w.Text); }
                };
                hub.GetSwitch(i).StageChanged += delegate(GameStage s)
                {
                    lock (gate) { lines.Add("STAGE seat " + seat + ": " + s); }
                };
            }
            if (capture != null) hub.GetSwitch(0).SetCaptureFile(capture);

            bool stop = false;
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                Volatile.Write(ref stop, true);
            };
            Console.WriteLine("HUB listening for " + players + " game(s). Seats by adapter address: seat 0 = " + SlotAddress.MacText(0)
                + (players > 1 ? ", seat 1 = " + SlotAddress.MacText(1) + ", ..." : "") + "  Ctrl+C to stop.");

            long lastReport = clock.NowMs;
            while (!Volatile.Read(ref stop))
            {
                hub.Tick();
                string[] toPrint = null;
                lock (gate)
                {
                    if (lines.Count > 0)
                    {
                        toPrint = lines.ToArray();
                        lines.Clear();
                    }
                }
                if (toPrint != null)
                {
                    for (int i = 0; i < toPrint.Length; i++) Console.WriteLine(toPrint[i]);
                }
                long now = clock.NowMs;
                if (now - lastReport >= 5000)
                {
                    lastReport = now;
                    PrintStats(hub, players);
                }
                if (seconds > 0 && now >= seconds * 1000L) break;
                Thread.Sleep(5);
            }

            PrintStats(hub, players);
            hub.Dispose();
            Console.WriteLine("HUB stopped.");
            return 0;
        }

        private static void PrintStats(LocalHub hub, int players)
        {
            for (int i = 0; i < players; i++)
            {
                SwitchStats s = hub.GetSwitch(i).GetStats();
                Console.WriteLine("STATS seat " + i + ": stage " + hub.GetSwitch(i).Stage
                    + ", forwarded " + s.FromGameForwarded + ", dropped " + s.FromGameDropped
                    + ", delivered " + s.FromPeerDelivered + ", peer drops " + s.FromPeerDropped
                    + ", address answers " + s.DhcpAnswers + ", gateway ARP " + s.GatewayArpAnswers
                    + ", race data/s " + s.GameDataPerSecond + ", largest frame " + s.LargestFrameFromGame);
            }
            if (hub.UnroutableDatagrams > 0)
            {
                Console.WriteLine("STATS datagrams with no seat (a Dolphin whose adapter address is not a seat address?): " + hub.UnroutableDatagrams);
            }
        }
    }
}
