using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Ddo.App
{
    /// <summary>
    /// Entry point of DoubleDashOnline.exe: reads the command line, makes sure only one copy uses a
    /// data folder, sets up the crash handler, wires everything (AppController) and runs the window.
    ///
    /// Exit codes: 0 fine, 2 a scripted run failed, 3 another copy already uses this data folder,
    /// 4 the command line was not understood, 5 the app crashed.
    /// </summary>
    public static class Program
    {
        private static AppController controller;
        private static string logsDir;
        private static int crashed;

        [STAThread]
        public static int Main(string[] args)
        {
            AppOptions options = AppOptions.Parse(args);
            if (options.VersionOnly)
            {
                // No window: lets scripts check that the exe starts.
                return 0;
            }
            if (options.Problem != null)
            {
                if (!options.Scripted && !options.TestMode)
                {
                    System.Windows.MessageBox.Show(options.Problem, Proto.AppName);
                }
                return 4;
            }

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            AppPaths early = Ddo.Engine.PathLayout.Build(exeDir, options.DataRoot);
            logsDir = early.LogsDir;
            bool quiet = options.Scripted || options.TestMode;

            // One copy per data folder: two copies would fight over the game files, the logs and the
            // ports. Tests run several copies by giving each its own folder (--data-root).
            bool mine;
            Mutex guard = new Mutex(true, GuardName(early.DataDir), out mine);
            if (!mine)
            {
                bool got = false;
                try { got = guard.WaitOne(0); }
                catch (AbandonedMutexException) { got = true; }     // the last copy died without letting go
                if (!got)
                {
                    if (!quiet) System.Windows.MessageBox.Show(Proto.AppName + " is already running.", Proto.AppName);
                    return 3;
                }
            }

            AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
            int exit = 0;
            ScriptRunner script = null;
            try
            {
                Ddo.Engine.ProcessTuning.DisablePowerThrottlingForThisProcess();
                IClock clock = new SystemClock();
                IEngine engine = Ddo.Engine.EngineFactory.Create(exeDir, clock, options.DataRoot, options.TestDolphinUser);
                ILog log = engine.Log;
                // TEST MODE never creates the real environment: no router, no name lookup, no socket
                // on anything but 127.x.x.x.
                INetworkEnvironment environment = options.TestMode
                    ? (INetworkEnvironment)new LoopbackEnvironment(log, options.TestLoopback, options.TestPeers, options.TestPublic, options.TestLink)
                    : Ddo.NetOverlay.OverlayFactory.CreateRealEnvironment(log);
                controller = new AppController(options, engine, clock, environment);
                controller.Start();

                if (options.Scripted)
                {
                    script = new ScriptRunner(options.ScriptFile, options.ResultFile, controller);
                    ScriptRunner runner = script;
                    Ddo.Ui.UiFactory.Run(controller, delegate(Ddo.Ui.IUiDriver ui) { runner.Run(ui); });
                }
                else
                {
                    Ddo.Ui.UiFactory.Run(controller);
                }
                controller.Shutdown();      // the window already called it; a second call does nothing
                if (script != null && (script.Failures > 0 || !script.Finished)) exit = 2;
            }
            catch (Exception e)
            {
                Crash(e, quiet);
                exit = 5;
            }
            finally
            {
                try { guard.ReleaseMutex(); }
                catch (Exception) { }
                guard.Dispose();
            }
            return exit;
        }

        private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
        {
            Crash(e.ExceptionObject as Exception, true);
        }

        /// <summary>Writes what happened where the player can find it, and stops the game this app started.</summary>
        private static void Crash(Exception e, bool quiet)
        {
            if (Interlocked.Exchange(ref crashed, 1) != 0) return;
            string report = CrashReport.Describe(e);
            AppController c = controller;
            try
            {
                if (c != null) c.Log.App("crash", report.Replace("\r\n", " | "));
            }
            catch (Exception) { }
            CrashReport.WriteFile(logsDir, report);
            try
            {
                if (c != null) c.EmergencyStop();
            }
            catch (Exception) { }
            if (!quiet)
            {
                try
                {
                    System.Windows.MessageBox.Show(
                        Proto.AppName + " hit a problem and has to close.\n\nWhat happened was written to crash.txt in the logs folder.",
                        Proto.AppName);
                }
                catch (Exception) { }
            }
        }

        private static string GuardName(string dataDir)
        {
            string key = (dataDir ?? "").Trim().ToLowerInvariant();
            using (SHA1 sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
                StringBuilder sb = new StringBuilder("Local\\DoubleDashOnline-");
                for (int i = 0; i < 10; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }

    /// <summary>The Windows multimedia timer switch: 1 ms sleeps for this process while it is on.</summary>
    internal static class NativeTimer
    {
        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint milliseconds);

        [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint milliseconds);

        public static bool Begin()
        {
            try { return TimeBeginPeriod(1) == 0; }
            catch (Exception) { return false; }
        }

        public static void End()
        {
            try { TimeEndPeriod(1); }
            catch (Exception) { }
        }
    }

    /// <summary>
    /// What a crash looks like on paper. Exception MESSAGES are left out on purpose: they can carry
    /// an address or a path with the player's name in it. The type and the stack say where it broke.
    /// </summary>
    internal static class CrashReport
    {
        public static string Describe(Exception e)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Proto.AppName).Append(' ').Append(BuildNumber.Text).Append(" crashed at ")
                .Append(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(" UTC");
            int depth = 0;
            while (e != null && depth < 4)
            {
                sb.Append("\r\n").Append(depth == 0 ? "Error: " : "Caused by: ").Append(e.GetType().FullName);
                try
                {
                    StackTrace trace = new StackTrace(e, false);
                    for (int i = 0; i < trace.FrameCount && i < 30; i++)
                    {
                        System.Reflection.MethodBase m = trace.GetFrame(i).GetMethod();
                        if (m == null) continue;
                        sb.Append("\r\n   at ").Append(m.DeclaringType == null ? "?" : m.DeclaringType.FullName).Append('.').Append(m.Name);
                    }
                }
                catch (Exception) { }
                e = e.InnerException;
                depth++;
            }
            return sb.ToString();
        }

        public static string FirstFrame(Exception e)
        {
            try
            {
                StackTrace trace = new StackTrace(e, false);
                if (trace.FrameCount == 0) return "?";
                System.Reflection.MethodBase m = trace.GetFrame(0).GetMethod();
                return (m.DeclaringType == null ? "?" : m.DeclaringType.Name) + "." + m.Name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        public static void WriteFile(string logsDir, string report)
        {
            try
            {
                if (string.IsNullOrEmpty(logsDir)) return;
                Directory.CreateDirectory(logsDir);
                File.WriteAllText(Path.Combine(logsDir, "crash.txt"), report + "\r\n");
            }
            catch (Exception) { }
        }
    }
}
