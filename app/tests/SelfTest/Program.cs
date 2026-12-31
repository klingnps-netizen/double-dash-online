using System;

namespace Ddo.Tests.SelfTest
{
    /// <summary>
    /// The rig's own self-test: every scenario, run against the rig's reference fakes. It proves the
    /// rig works; it says nothing about the product. The real packages are plugged in by the
    /// integration program (Integration\Program.cs), which is built into DoubleDashOnline.Tests.exe.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            Ddo.Tests.Reference.ReferencePackages reference = new Ddo.Tests.Reference.ReferencePackages();
            PackageRegistry.RegisterReference(reference);
            PackageRegistry.Register(reference);
            return RigMain.Run(args);
        }
    }
}
