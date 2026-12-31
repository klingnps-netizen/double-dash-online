using System.Net;

namespace Ddo.NetOverlay
{
    /// <summary>The package's entry point (CONTRACTS.md section 13).</summary>
    public static class OverlayFactory
    {
        public static INetworkEnvironment CreateRealEnvironment(ILog log)
        {
            return new RealEnvironment(log);
        }

        public static IOverlay CreateOverlay(INetworkEnvironment environment, IClock clock, ILog log)
        {
            return new OverlayNode(environment, clock, log);
        }

        public static IImpairedNetwork CreateImpairedNetwork(IClock clock, int seed)
        {
            return new ImpairedNetwork(clock, seed);
        }

        /// <summary>
        /// An environment whose transport is an endpoint of the impaired network. stun/mapper may be
        /// null (then STUN gets no answer and port mapping fails).
        /// </summary>
        public static INetworkEnvironment CreateTestEnvironment(IImpairedNetwork network, IPAddress myAddress,
                                                                IStun stun, IPortMapper mapper)
        {
            return new TestEnvironment(network, myAddress, stun, mapper);
        }
    }
}
