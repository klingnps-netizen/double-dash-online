using System;

namespace Ddo.Tests
{
    /// <summary>
    /// The scenario list and the command line. Both test programs (the rig's own self-test with the
    /// reference fakes, and the integration program with the real packages) end up here.
    /// </summary>
    public static class RigMain
    {
        public static int Run(string[] args)
        {
            RigOptions o = RigOptions.Parse(args);
            if (args != null && (Array.IndexOf(args, "-help") >= 0 || Array.IndexOf(args, "-?") >= 0))
            {
                PrintHelp();
                return 0;
            }
            IPackageFactory f = PackageRegistry.Current;
            bool listing = args != null && Array.IndexOf(args, "-list") >= 0;
            if (!listing)
            {
                Console.WriteLine("INFO rig: packages under test = " + f.Name);
                if (f.IsReference)
                {
                    Console.WriteLine("INFO rig: these are the rig's own reference fakes. Every line below is a self-test of the rig, NOT a result about the product.");
                }
                Console.WriteLine("INFO rig: seed=" + o.Seed + " players=" + o.Players + " soak=" + o.SoakSecondsOrDefault + "s chaos=" + o.ChaosOrDefault + (o.Full ? " full-length" : " (network cases 10 s each, real sockets " + o.LiveSecondsOrDefault + " s; -full for 60 s and 30 s)"));
            }

            TestRunner t = new TestRunner("rig");
            RigSelfChecks.Register(t, o);
            Add(t, o, "xlink_port_conformance", PortScenarios.Conformance);
            Add(t, o, "filter_attack_set", AttackScenarios.FilterSet);
            Add(t, o, "rooms_create_join", RoomScenarios.CreateJoin);
            Add(t, o, "start_barrier", RoomScenarios.StartBarrier);
            Add(t, o, "soak", NetworkScenarios.Soak);
            Add(t, o, "delay_matrix", NetworkScenarios.DelayMatrix);
            Add(t, o, "loss_matrix", NetworkScenarios.LossMatrix);
            Add(t, o, "relay_pair", NetworkScenarios.RelayPair);
            Add(t, o, "guest_killed", FailureScenarios.GuestKilled);
            Add(t, o, "host_killed", FailureScenarios.HostKilled);
            Add(t, o, "guest_freeze", FailureScenarios.GuestFreeze);
            Add(t, o, "late_joiner_refused", RoomScenarios.LateJoiner);
            Add(t, o, "mismatch_refused", RoomScenarios.MismatchRefused);
            Add(t, o, "two_rooms_one_pc", RoomScenarios.TwoRooms);
            Add(t, o, "attack_from_game", AttackScenarios.FromGame);
            Add(t, o, "attack_from_peer", AttackScenarios.FromPeer);
            Add(t, o, "attack_from_outside", AttackScenarios.FromOutside);
            Add(t, o, "chaos", RoomScenarios.Chaos);
            if (!o.NoSockets)
            {
                Add(t, o, "sockets_8_stacks", SocketScenarios.EightStacks);
                Add(t, o, "sockets_two_rooms_one_pc", SocketScenarios.TwoRooms);
                Add(t, o, "live_impaired", SocketScenarios.LiveImpaired);
            }
            if (PackageRegistry.Reference != null && !f.IsReference)
            {
                Add(t, o, "mixed_with_reference", RoomScenarios.Mixed);
            }
            // Scenarios that only exist where the whole product is linked in (DoubleDashOnline.Tests.exe).
            if (!f.IsReference)
            {
                for (int i = 0; i < extras.Count; i++)
                {
                    if (extras[i].NeedsSockets && o.NoSockets) continue;
                    Add(t, o, extras[i].Name, extras[i].Body);
                }
            }
            return t.Run(args);
        }

        private sealed class Extra
        {
            public string Name;
            public Action<Scn> Body;
            public bool NeedsSockets;
        }

        private static readonly System.Collections.Generic.List<Extra> extras = new System.Collections.Generic.List<Extra>();

        /// <summary>
        /// Adds a scenario that runs after the rig's own list, against the product only (never with
        /// -reference). needsSockets: it binds real loopback sockets, so -no-sockets leaves it out.
        /// Call before Run.
        /// </summary>
        public static void AddExtra(string name, Action<Scn> body, bool needsSockets)
        {
            Extra e = new Extra();
            e.Name = name;
            e.Body = body;
            e.NeedsSockets = needsSockets;
            extras.Add(e);
        }

        private static void Add(TestRunner t, RigOptions o, string name, Action<Scn> body)
        {
            t.Add(name, delegate
            {
                RigFaults.Take();
                Scn s = new Scn(name, o);
                body(s);
                s.Finish();
            });
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Double Dash Online - system test rig");
            Console.WriteLine("  <words>            run only the scenarios whose name contains one of the words");
            Console.WriteLine("  -list              print the scenario names");
            Console.WriteLine("  -full              full-length runs (60 s per network case, 30 s on real sockets; the soak is 10 minutes either way)");
            Console.WriteLine("  -seed=N            seed of the simulated network (default 20261230)");
            Console.WriteLine("  -players=N         players per room, 2 to 8 (default 8)");
            Console.WriteLine("  -soak-seconds=N    simulated seconds of racing in 'soak'");
            Console.WriteLine("  -live-seconds=N    real seconds of racing in the socket scenarios");
            Console.WriteLine("  -chaos=N           iterations of 'chaos' (default 500)");
            Console.WriteLine("  -strict-timing     judge real-time gaps on real sockets (only on a quiet PC)");
            Console.WriteLine("  -no-sockets        skip the scenarios that open real loopback sockets");
            Console.WriteLine("  -echo-logs         print every package log line");
            Console.WriteLine("See RUNBOOK.md next to the sources.");
        }
    }
}
