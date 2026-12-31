using System;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>
    /// Self-tests of the NetOverlay package. Everything runs in memory on a fake clock, except the
    /// tests named udp_* and real_*, which use real sockets bound to 127.0.0.1 only. Nothing here
    /// contacts a STUN server, a router or any other machine.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            TestRunner t = new TestRunner("overlay");
            CryptoTests.Register(t);
            UnitTests.Register(t);
            SessionTests.Register(t);
            MeshTests.Register(t);
            HostingTests.Register(t);
            RealTests.Register(t);
            return t.Run(args);
        }
    }
}
