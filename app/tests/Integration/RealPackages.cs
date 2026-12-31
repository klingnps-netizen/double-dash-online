using System;

namespace Ddo.Tests.Integration
{
    /// <summary>
    /// The product packages behind the rig's composition seam. This file is compiled only into
    /// DoubleDashOnline.Tests.exe (folder Integration\), where every package is present; it is the
    /// one place in the rig that names package classes, and it names only the factories fixed in
    /// CONTRACTS.md section 13.
    /// </summary>
    public sealed class RealPackages : IPackageFactory
    {
        public string Name { get { return "product packages (NetL2, NetOverlay, Rooms)"; } }
        public bool IsReference { get { return false; } }

        public IDolphinPort CreateDolphinPort(DolphinPortOptions options, IClock clock, ILog log)
        {
            return global::Ddo.NetL2.L2Factory.CreateDolphinPort(options, clock, log);
        }

        public IFrameFilter CreateFilter()
        {
            return global::Ddo.NetL2.L2Factory.CreateFilter();
        }

        public IDhcpAnswerer CreateDhcpAnswerer()
        {
            return global::Ddo.NetL2.L2Factory.CreateDhcpAnswerer();
        }

        public IFrameSwitch CreateSwitch(IClock clock, ILog log)
        {
            return global::Ddo.NetL2.L2Factory.CreateSwitch(clock, log);
        }

        public IOverlay CreateOverlay(INetworkEnvironment environment, IClock clock, ILog log)
        {
            return global::Ddo.NetOverlay.OverlayFactory.CreateOverlay(environment, clock, log);
        }

        public IImpairedNetwork CreateImpairedNetwork(IClock clock, int seed)
        {
            return global::Ddo.NetOverlay.OverlayFactory.CreateImpairedNetwork(clock, seed);
        }

        public IRoomHost CreateHost(IOverlay overlay, IClock clock, ILog log)
        {
            return global::Ddo.Rooms.RoomFactory.CreateHost(overlay, clock, log);
        }

        public IRoomClient CreateClient(IOverlay overlay, IClock clock, ILog log)
        {
            return global::Ddo.Rooms.RoomFactory.CreateClient(overlay, clock, log);
        }
    }
}
