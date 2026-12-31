using System;
using System.Diagnostics;
using System.Net;
using System.Threading;

namespace Ddo.Tests
{
    /// <summary>
    /// THE COMPOSITION SEAM. The rig builds every player's stack through one of these and never
    /// names a package class itself. Two implementations exist:
    ///   Ddo.Tests.Reference.ReferencePackages   the rig's own minimal reference fakes (always present)
    ///   Ddo.Tests.Integration.RealPackages      the product packages (compiled only into
    ///                                           DoubleDashOnline.Tests.exe, where they exist)
    /// The signatures mirror the factories fixed in CONTRACTS.md section 13.
    /// </summary>
    public interface IPackageFactory
    {
        /// <summary>Shown in every report header, e.g. "reference fakes" or "product packages".</summary>
        string Name { get; }
        /// <summary>True for the rig's own fakes. Results from them are rig self-tests, never product results.</summary>
        bool IsReference { get; }

        // ---- NetL2 ------------------------------------------------------------------------------
        IDolphinPort CreateDolphinPort(DolphinPortOptions options, IClock clock, ILog log);
        IFrameFilter CreateFilter();
        IDhcpAnswerer CreateDhcpAnswerer();
        IFrameSwitch CreateSwitch(IClock clock, ILog log);

        // ---- NetOverlay -------------------------------------------------------------------------
        IOverlay CreateOverlay(INetworkEnvironment environment, IClock clock, ILog log);
        /// <summary>
        /// The package's own in-memory network, or null if it has none. The scenarios always run on
        /// the rig's network (the one whose delay and loss numbers the rig self-tests validate); a
        /// network returned here is only put through the "package_impaired_network" conformance check.
        /// </summary>
        IImpairedNetwork CreateImpairedNetwork(IClock clock, int seed);

        // ---- Rooms ------------------------------------------------------------------------------
        IRoomHost CreateHost(IOverlay overlay, IClock clock, ILog log);
        IRoomClient CreateClient(IOverlay overlay, IClock clock, ILog log);
    }

    /// <summary>Where the integrator registers the packages under test. One process, one registration.</summary>
    public static class PackageRegistry
    {
        private static IPackageFactory current;
        private static IPackageFactory reference;

        /// <summary>The packages every scenario runs against.</summary>
        public static IPackageFactory Current
        {
            get
            {
                if (current == null) throw new InvalidOperationException("No packages registered. Call PackageRegistry.Register first.");
                return current;
            }
        }

        /// <summary>The rig's reference fakes (for mixed "interop" scenarios). Never null once RegisterReference ran.</summary>
        public static IPackageFactory Reference { get { return reference; } }

        public static void Register(IPackageFactory factory)
        {
            if (factory == null) throw new ArgumentNullException("factory");
            current = factory;
        }

        public static void RegisterReference(IPackageFactory factory)
        {
            reference = factory;
        }
    }

    /// <summary>
    /// The fingerprint every rig player presents unless a scenario changes it. The values are made
    /// up (no game or emulator file is read): "0000...0001" is not the hash of anything.
    /// </summary>
    public static class RigBuild
    {
        public const string DolSha1 = "00000000000000000000000000000000000000d1";
        public const string DolphinSha1 = "00000000000000000000000000000000000000d2";
        public const string PatchVersion = "1.0.0";

        public static BuildFingerprint Default()
        {
            BuildFingerprint f = new BuildFingerprint();
            f.PatchVersion = PatchVersion;
            f.DolSha1 = DolSha1;
            f.DolphinSha1 = DolphinSha1;
            f.DolphinVersion = "rig";
            return f;
        }
    }

    /// <summary>Address plans. Sim addresses exist only in memory; live addresses are loopback only.</summary>
    public static class RigAddress
    {
        /// <summary>In-memory "internet" address of player i (203.0.113.0/24 is reserved for documentation; nothing is ever sent to it).</summary>
        public static IPAddress SimInternet(int index)
        {
            return new IPAddress(new byte[] { 203, 0, 113, (byte)(10 + index) });
        }

        /// <summary>In-memory "home network" address of player i.</summary>
        public static IPAddress SimHome(int index)
        {
            return new IPAddress(new byte[] { 192, 168, 77, (byte)(10 + index) });
        }

        /// <summary>Real loopback address of player i in this program's block: no other world and no other test program has it.</summary>
        public static IPAddress Loopback(int index, int worldOffset)
        {
            return LoopbackAt(worldOffset, 10 + index);
        }

        public static IPAddress LoopbackAt(int worldOffset, int last)
        {
            return new IPAddress(new byte[] { 127, (byte)LoopbackBlock.OfThisProgram, (byte)worldOffset, (byte)last });
        }
    }

    /// <summary>
    /// The second octet of every real loopback address of a test program: 127.BLOCK.world.player. It is claimed for as
    /// long as the program lives (a named mutex, which Windows drops with the process), so that test programs running at
    /// the same time never meet on an address. A number made from the process id alone was the same for two of them now
    /// and then, and both then failed with "the port the game needs is in use".
    /// </summary>
    internal sealed class LoopbackBlock : IDisposable
    {
        public const int First = 10, Count = 200;
        private static readonly object gate = new object();
        private static LoopbackBlock mine;
        private readonly Mutex claim;
        public readonly int Octet;

        /// <summary>Takes the first free block, beginning with a guess (0 to Count - 1).</summary>
        public LoopbackBlock(int guess)
        {
            for (int i = 0; i < Count; i++)
            {
                int octet = First + (guess + i) % Count;
                bool free;
                Mutex m = new Mutex(false, "ddo-rig-loopback-127." + octet, out free);
                if (free)
                {
                    claim = m;
                    Octet = octet;
                    return;
                }
                m.Close();
            }
            throw new InvalidOperationException("Every block of loopback addresses is in use by another test program.");
        }

        public static int OfThisProgram
        {
            get
            {
                lock (gate)
                {
                    if (mine == null) mine = new LoopbackBlock(Process.GetCurrentProcess().Id / 4 % Count);
                    return mine.Octet;
                }
            }
        }

        public void Dispose() { claim.Close(); }
    }
}
