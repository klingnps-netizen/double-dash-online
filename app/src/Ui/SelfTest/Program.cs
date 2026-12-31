using System;

namespace Ddo.Ui.SelfTest
{
    /// <summary>
    /// Ui.SelfTest.exe. With no arguments it runs every test without showing a window and writes
    /// one PNG per scene to out/Ui/screens/. A word runs only the tests whose name contains it.
    ///   -list     print the test names
    ///   -window   also open the real window for two seconds and close it again (no click needed)
    ///   -demo     open the real window on a scripted pretend app, to look at and drive by hand;
    ///             nothing is tested, and it stays open until you close it
    /// </summary>
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool demo = false;
            bool window = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "-demo") demo = true;
                    if (args[i] == "-window") window = true;
                }
            }
            if (demo) return Demo.Run();

            TestRunner runner = new TestRunner("Ui");
            LogicTests.AddTo(runner);
            PageTests.AddTo(runner);
            ScreenTests.AddTo(runner);
            if (window) WindowTests.AddTo(runner);
            return runner.Run(args);
        }
    }
}
