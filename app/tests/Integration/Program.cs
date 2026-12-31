using System;
using System.Collections.Generic;

namespace Ddo.Tests.Integration
{
    /// <summary>
    /// Entry point of DoubleDashOnline.Tests.exe: every rig scenario, run against the product
    /// packages. Results from this program are product results.
    ///
    ///   DoubleDashOnline.Tests.exe                     all scenarios, shortened
    ///   DoubleDashOnline.Tests.exe -full               the long runs (10-minute soak and so on)
    ///   DoubleDashOnline.Tests.exe soak loss_matrix    only the scenarios whose names contain these words
    ///   DoubleDashOnline.Tests.exe -reference          the same scenarios against the rig's own reference
    ///                                                  fakes (to tell a rig fault from a product fault)
    ///
    /// The integrator changes nothing here unless a factory in CONTRACTS.md section 13 changes;
    /// then RealPackages.cs is the only file to touch.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            Ddo.Tests.Reference.ReferencePackages reference = new Ddo.Tests.Reference.ReferencePackages();
            PackageRegistry.RegisterReference(reference);
            bool useReference = false;
            List<string> rest = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-reference") useReference = true;
                else rest.Add(args[i]);
            }
            if (useReference) PackageRegistry.Register(reference);
            else PackageRegistry.Register(new RealPackages());
            // The app's own controller (src/App), wired exactly as DoubleDashOnline.exe wires it.
            AppScenarios.Register();
            AppPartScenarios.Register();
            RaceScenarios.Register();
            return RigMain.Run(rest.ToArray());
        }
    }
}
