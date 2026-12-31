using System;

namespace Ddo.NetL2
{
    /// <summary>
    /// The NetL2 package's entry point (CONTRACTS.md section 13). The first four methods are the
    /// frozen contract; the last three are extras for the lab and for tests (several Dolphins on
    /// one PC, an in-process stand-in for the overlay).
    /// </summary>
    public static class L2Factory
    {
        public static IDolphinPort CreateDolphinPort(DolphinPortOptions options, IClock clock, ILog log)
        {
            return new DolphinPort(options, clock, log);
        }

        public static IFrameFilter CreateFilter()
        {
            return new FrameFilter();
        }

        public static IDhcpAnswerer CreateDhcpAnswerer()
        {
            return new DhcpAnswerer();
        }

        public static IFrameSwitch CreateSwitch(IClock clock, ILog log)
        {
            return new FrameSwitch(clock, log);
        }

        /// <summary>One loopback port shared by several local Dolphins; one IDolphinPort per seat.</summary>
        public static DolphinHub CreateDolphinHub(DolphinPortOptions options, IClock clock, ILog log)
        {
            return new DolphinHub(options, clock, log);
        }

        /// <summary>An in-process overlay stand-in joining up to 8 frame switches.</summary>
        public static LocalFrameBus CreateLocalBus()
        {
            return new LocalFrameBus();
        }

        /// <summary>Hub + bus + one switch per seat: the whole L2 stack for several Dolphins on one PC.</summary>
        public static LocalHub CreateLocalHub(DolphinPortOptions portOptions, int players, SwitchOptions switchOptions, IClock clock, ILog log)
        {
            return new LocalHub(portOptions, players, switchOptions, clock, log);
        }
    }
}
