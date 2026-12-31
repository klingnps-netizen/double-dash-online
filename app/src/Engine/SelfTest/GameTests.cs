using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

namespace Ddo.Engine.SelfTest
{
    /// <summary>
    /// Starting, watching and stopping the game - against the stand-in Dolphin, never the real one -
    /// plus the Windows job object and the busy-port check.
    /// </summary>
    internal static class GameTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("game.button_delay_words", DelayWords);
            t.Add("game.launch_runs_dolphin_with_the_agreed_command_line", Lifecycle);
            t.Add("game.stubborn_game_is_stopped_after_the_grace_time", Stubborn);
            t.Add("game.exit_right_after_start_is_reported", QuickExit);
            t.Add("game.crash_and_player_close_are_told_apart", CrashAndClose);
            t.Add("game.no_window_within_a_minute_is_a_failed_start", NoWindow);
            t.Add("game.closing_the_app_ends_the_game_and_its_children", DisposeKills);
            t.Add("game.not_started_while_another_program_holds_the_port", PortHeldRefusesLaunch);
            t.Add("job.child_dies_when_its_parent_is_killed", JobKillOnParentDeath);
            t.Add("job.terminate_ends_the_whole_tree", JobTerminateAll);
            t.Add("job.process_helpers", ProcessHelpers);
            t.Add("port.busy_port_is_detected_with_its_owner", PortBusyDetection);
            t.Add("port.listener_table_is_read_correctly", PortTableScan);
        }

        private static int CloseWindowsOf(int pid)
        {
            int asked = 0;
            NativeMethods.EnumWindowsProc callback = delegate(IntPtr hWnd, IntPtr lParam)
            {
                uint owner;
                NativeMethods.GetWindowThreadProcessId(hWnd, out owner);
                if (owner == (uint)pid && NativeMethods.IsWindowVisible(hWnd))
                {
                    if (NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) asked++;
                }
                return true;
            };
            NativeMethods.EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return asked;
        }

        private static bool Gone(int pid, int timeoutMs)
        {
            return Scratch.WaitUntil(delegate() { return Scratch.ProcessIsGone(pid); }, timeoutMs);
        }

        /// <summary>A made-up program file that holds the original words where the real one has them.</summary>
        private static void DelayWords()
        {
            uint[] address = { 0x801D8AA0, 0x801D8CEC, 0x801D8A88, 0x801D8C54, 0x801D8A1C, 0x801D8BB4, 0x801D8080, 0x801D8154, 0x801D75B4, 0x801D75B8 };
            uint[] stock = { 0x3BC4FFFF, 0x3803FFFE, 0x28000001, 0x28030001, 0x28000001, 0x2C00012C, 0x2C00012C, 0x2C000258, 0xC03D0004, 0xFC000800 };
            uint[][] want =
            {
                new uint[] { 0x3BC4FFFF, 0x3803FFFE, 0x28000001, 0x28030001, 0x28000001 },
                new uint[] { 0x3BC4FFFE, 0x3803FFFD, 0x28000002, 0x28030002, 0x28000002 },
                new uint[] { 0x3BC4FFFD, 0x3803FFFC, 0x28000003, 0x28030003, 0x28000003 }
            };
            byte[] original = new byte[0x1D8D00];
            new Random(3).NextBytes(original);
            for (int i = 0; i < stock.Length; i++) Bytes.WriteU32(original, (int)(address[i] - 0x800030C0), stock[i]);
            string file = Path.Combine(Path.GetTempPath(), "ddo-dol-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllBytes(file, original);
                string sha = Hashing.Sha1Hex(original);
                int[] order = { 3, 4, 2, 2, 3 };
                for (int k = 0; k < order.Length; k++)
                {
                    int d = order[k];
                    Check.True(RacePatch.Write(file, d), "written");
                    byte[] now = File.ReadAllBytes(file);
                    for (int i = 0; i < 5; i++) Check.Equal(want[d - 2][i], Bytes.ReadU32(now, (int)(address[i] - 0x800030C0)), "delay " + d + ", word " + i);
                    Check.Equal(0x2C000384u, Bytes.ReadU32(now, (int)(0x801D8BB4 - 0x800030C0)), "waits 15 s");
                    Check.Equal(0x48000104u, Bytes.ReadU32(now, (int)(0x801D75B8 - 0x800030C0)), "own check value");
                    int different = 0;
                    for (int i = 0; i < now.Length; i++) if (now[i] != original[i]) different++;
                    Check.True(different <= 40, "nothing else changed: " + different + " bytes");
                    Check.Equal(sha, RacePatch.Fingerprint(file), "the fingerprint does not depend on the delay");
                }
                Check.True(RacePatch.Write(file, 0), "original again");
                Check.BytesEqual(original, File.ReadAllBytes(file), "byte for byte");
                original[0x801D8A88 - 0x800030C0 + 1] ^= 1;
                File.WriteAllBytes(file, original);
                Check.False(RacePatch.Write(file, 3), "another program is refused");
                Check.BytesEqual(original, File.ReadAllBytes(file), "and left alone");
                Check.False(sha == RacePatch.Fingerprint(file), "and does not pass for the right one");
                Check.True(RacePatch.Write(file, 0), "as it is: nothing to do");
            }
            finally { File.Delete(file); }
        }

        private static void Lifecycle()
        {
            using (Rig rig = Rig.Ready())
            using (Socket ours = Rig.BindUdp("127.0.0.1", rig.Options.DolphinUdpPort))
            {
                Scratch.SetFakeMode(rig.DolphinDir, "run");
                Check.Equal(GameProcessState.NotRunning, rig.Engine.GameState, "not running to begin with");
                Check.Equal(0, rig.Engine.GameProcessId, "no process id");
                Check.Equal(-1, rig.Engine.GameSpeedPercent, "speed is unknown");

                GameLaunch launch = rig.NewLaunch(3);
                rig.Engine.LaunchGame(launch);
                Check.Equal(GameProcessState.Starting, rig.Engine.GameState, "starting");
                int pid = rig.WaitForFakePid("last-pid.txt");
                Check.Equal(pid, rig.Engine.GameProcessId, "the engine knows the process id");

                // Exactly the agreed command line reached the program.
                string[] expected = LaunchCommand.BuildArguments(rig.Engine.Paths.DolphinUserDir, PathLayout.MainDol(rig.GameDir), launch);
                Check.True(Scratch.WaitUntil(delegate() { return File.Exists(Path.Combine(rig.DolphinDir, "last-cwd.txt")); }, 5000), "the stand-in wrote down how it was started");
                string[] got = File.ReadAllLines(Path.Combine(rig.DolphinDir, "last-args.txt"));
                Check.Equal(string.Join("\n", expected), string.Join("\n", got), "arguments as Dolphin received them");
                Check.Equal("-u", got[0], "first argument");
                Check.Equal(rig.Engine.Paths.DolphinUserDir, got[1], "private user folder (a path with spaces arrives whole)");
                Check.Equal("-b", got[2], "batch mode");
                Check.Equal("-e", got[3], "run this file");
                Check.Equal(Path.Combine(Path.Combine(rig.GameDir, "sys"), "main.dol"), got[4], "the patched copy");
                Check.Equal("Dolphin.Core.BBA_MAC=00:09:bf:77:01:04", got[10], "slot 3's adapter address");
                Check.Equal(rig.DolphinDir, File.ReadAllText(Path.Combine(rig.DolphinDir, "last-cwd.txt")), "started in Dolphin's own folder");

                // The profile was rewritten for this launch.
                IniText ini = IniText.TryLoad(Path.Combine(Path.Combine(rig.Engine.Paths.DolphinUserDir, "Config"), "Dolphin.ini"));
                Check.Equal("00:09:bf:77:01:04", ini.Get("Core", "BBA_MAC"), "profile has the slot address");
                Check.Equal("False", ini.Get("Display", "Fullscreen"), "profile has the window mode asked for");

                // One key does something to the game window: Alt+Enter. Escape in particular does not end the game.
                IniText hot = IniText.TryLoad(Path.Combine(Path.Combine(rig.Engine.Paths.DolphinUserDir, "Config"), "Hotkeys.ini"));
                List<string> bound = new List<string>();
                foreach (string key in hot.KeysOf("Hotkeys"))
                {
                    if (key != "Device" && hot.Get("Hotkeys", key).Length > 0) bound.Add(key + "=" + hot.Get("Hotkeys", key));
                }
                Check.Equal("General/Toggle Fullscreen=@(Alt+RETURN)", string.Join(";", bound.ToArray()), "keys that act on the game window");

                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.Running; }, 20000, 25), "running once its window is up");
                Check.IsNull(rig.Engine.LastGameProblem, "no problem");

                // While it runs: no second game, no setup.
                Check.Throws<InvalidOperationException>(delegate() { rig.Engine.LaunchGame(launch); }, "second launch");
                string gameBefore = Scratch.Snapshot(rig.GameDir);
                SetupProgress refused = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(SetupStep.Failed, refused.Step, "setup refused while the game runs");
                Check.Equal(EngineCore.GameRunningText, refused.Text, "says why");
                Check.Equal(gameBefore, Scratch.Snapshot(rig.GameDir), "game files untouched");

                // A clean stop: asked to close, closes by itself.
                rig.Engine.StopGame();
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.NotRunning; }, 10000, 5), "stopped");
                Check.True(File.Exists(Path.Combine(rig.DolphinDir, "closed-politely.txt")), "it was asked to close and did - not killed");
                Check.True(Gone(pid, 5000), "the process is gone");
                Check.Equal(0, rig.Engine.GameProcessId, "no process id any more");
                Check.IsNull(rig.Engine.LastGameProblem, "a wanted stop is not a problem");
                Check.Equal("Starting,Running,Stopping,NotRunning", rig.StatesText(), "state changes, in order");

                string log = rig.AppLog();
                Check.True(log.IndexOf("nothing is listening", StringComparison.Ordinal) < 0, "no warning: this app holds the game's port");
                Check.Contains(log, "Game started for Player 4", "the log names the player, not an address");

                // And it can be started again.
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                Check.Equal(GameProcessState.Starting, rig.Engine.GameState, "second launch after a stop");
                rig.Engine.StopGame();
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.NotRunning; }, 10000, 5), "stopped again");
            }
        }

        private static void Stubborn()
        {
            using (Rig rig = Rig.Ready())
            {
                Scratch.SetFakeMode(rig.DolphinDir, "stubborn");
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                int pid = rig.WaitForFakePid("last-pid.txt");
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.Running; }, 20000, 25), "running");

                rig.Engine.StopGame();
                Check.Equal(GameProcessState.Stopping, rig.Engine.GameState, "stopping");
                Check.True(Scratch.WaitUntil(delegate() { return File.Exists(Path.Combine(rig.DolphinDir, "close-ignored.txt")); }, 10000), "it was asked to close first");
                rig.Engine.Tick();
                Check.Equal(GameProcessState.Stopping, rig.Engine.GameState, "still given time to close");
                Check.False(Scratch.ProcessIsGone(pid), "not killed before the grace time is up");
                rig.Engine.StopGame();
                Check.Equal(GameProcessState.Stopping, rig.Engine.GameState, "asking twice changes nothing");

                rig.Clock.Advance(rig.Options.PoliteStopMs + 1);
                rig.Engine.Tick();
                Check.Equal(GameProcessState.NotRunning, rig.Engine.GameState, "stopped by force after the grace time");
                Check.True(Gone(pid, 5000), "the process is gone");
                Check.Equal("Starting,Running,Stopping,NotRunning", rig.StatesText(), "state changes");
                Check.Contains(rig.AppLog(), "did not close when asked", "the log says it had to be stopped");
            }
        }

        private static void QuickExit()
        {
            using (Rig rig = Rig.Ready())
            {
                Scratch.SetFakeMode(rig.DolphinDir, "exit:3");
                rig.Engine.LaunchGame(rig.NewLaunch(1));
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.ExitedUnexpectedly; }, 15000, 10), "noticed that it ended");
                Check.Equal(EngineCore.QuickExitText, rig.Engine.LastGameProblem, "plain-English reason");
                Check.Equal(0, rig.Engine.GameProcessId, "no process id");
                Check.Contains(rig.AppLog(), "nothing is listening", "with nobody on the game's port, the log carries a warning");

                rig.Engine.StopGame();
                Check.Equal(GameProcessState.NotRunning, rig.Engine.GameState, "acknowledged");
                Check.Equal("Starting,ExitedUnexpectedly,NotRunning", rig.StatesText(), "state changes");

                // It can be tried again straight away.
                Scratch.ClearFakeOutputs(rig.DolphinDir);
                rig.Engine.LaunchGame(rig.NewLaunch(1));
                Check.IsNull(rig.Engine.LastGameProblem, "the old problem is cleared by a new launch");
                rig.WaitForFakePid("last-pid.txt");
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.ExitedUnexpectedly; }, 15000, 10), "ended again");
            }
        }

        private static void CrashAndClose()
        {
            using (Rig rig = Rig.Ready())
            {
                Scratch.SetFakeMode(rig.DolphinDir, "run");

                // A crash: the process dies with an error code while the game is running.
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                int pid = rig.WaitForFakePid("last-pid.txt");
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.Running; }, 20000, 25), "running");
                rig.Clock.Advance(60000);
                Rig.KillStandIn(pid);
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.ExitedUnexpectedly; }, 10000, 10), "crash noticed");
                Check.Equal(EngineCore.CrashedText, rig.Engine.LastGameProblem, "crash text");
                rig.Engine.StopGame();
                Check.Equal(GameProcessState.NotRunning, rig.Engine.GameState, "acknowledged");

                // The player closes the game window: a normal end, said differently.
                Scratch.ClearFakeOutputs(rig.DolphinDir);
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                int pid2 = rig.WaitForFakePid("last-pid.txt");
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.Running; }, 20000, 25), "running again");
                rig.Clock.Advance(60000);
                Check.True(CloseWindowsOf(pid2) > 0, "the test closed the window like a player would");
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.ExitedUnexpectedly; }, 10000, 10), "close noticed");
                Check.Equal(EngineCore.ClosedText, rig.Engine.LastGameProblem, "closed text");
                Check.Contains(rig.AppLog(), "exit code 0", "the log has the exit code");
            }
        }

        private static void NoWindow()
        {
            using (Rig rig = Rig.Ready())
            {
                Scratch.SetFakeMode(rig.DolphinDir, "nowindow");
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                int pid = rig.WaitForFakePid("last-pid.txt");
                // Most of a minute passes with no window: still only "starting".
                for (int i = 0; i < 50; i++)
                {
                    rig.Clock.Advance(1000);
                    rig.Engine.Tick();
                }
                Check.Equal(GameProcessState.Starting, rig.Engine.GameState, "still starting after 50 seconds");
                Check.False(Scratch.ProcessIsGone(pid), "and still alive");

                rig.Clock.Advance(Proto.GameStartTimeoutMs);
                rig.Engine.Tick();
                Check.Equal(GameProcessState.ExitedUnexpectedly, rig.Engine.GameState, "given up after the start time-out");
                Check.Equal(EngineCore.NoWindowText, rig.Engine.LastGameProblem, "reason");
                Check.True(Gone(pid, 5000), "the windowless process was ended");

                // Stopping a game that has no window yet does not wait: there is nobody to ask.
                Scratch.ClearFakeOutputs(rig.DolphinDir);
                rig.Engine.StopGame();
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                int pid2 = rig.WaitForFakePid("last-pid.txt");
                rig.Engine.StopGame();
                Check.True(rig.TickUntil(delegate() { return rig.Engine.GameState == GameProcessState.NotRunning; }, 5000, 1), "stopped at once");
                Check.True(Gone(pid2, 5000), "process gone");
            }
        }

        private static void DisposeKills()
        {
            int parent;
            int child;
            using (Rig rig = Rig.Ready())
            {
                Scratch.SetFakeMode(rig.DolphinDir, "spawn");
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                parent = rig.WaitForFakePid("last-pid.txt");
                child = rig.WaitForFakePid("child-pid.txt");
                Check.False(Scratch.ProcessIsGone(parent), "game alive");
                Check.False(Scratch.ProcessIsGone(child), "its helper process alive");

                Stopwatch watch = Stopwatch.StartNew();
                rig.Engine.Dispose();
                Check.True(watch.ElapsedMilliseconds < 10000, "closing does not hang");
                Check.True(Gone(parent, 5000), "game ended with the app");
                Check.True(Gone(child, 5000), "and so did the process it had started");
                Check.Equal(GameProcessState.NotRunning, rig.Engine.GameState, "state after closing");
                Check.Throws<ObjectDisposedException>(delegate() { rig.Engine.LaunchGame(rig.NewLaunch(0)); }, "no launch after closing");
                rig.Engine.Dispose();
                rig.Engine.StopGame();
                rig.Engine.Tick();
            }
        }

        private static void PortHeldRefusesLaunch()
        {
            using (Rig rig = Rig.Ready())
            {
                string holderOut = Scratch.NewDir("holder");
                Process holder = StartStandIn("udp:127.0.0.1:" + rig.Options.DolphinUdpPort, holderOut);
                try
                {
                    Check.True(Scratch.WaitUntil(delegate() { return File.Exists(Path.Combine(holderOut, "udp-ready.txt")); }, 15000), "another program holds the port");
                    Scratch.SetFakeMode(rig.DolphinDir, "run");
                    rig.Engine.LaunchGame(rig.NewLaunch(0));
                    Check.Equal(GameProcessState.ExitedUnexpectedly, rig.Engine.GameState, "the launch did not go ahead");
                    Check.Equal(Texts.XlinkRunning, rig.Engine.LastGameProblem, "the agreed message");
                    Check.Equal(0, rig.Engine.GameProcessId, "no process");
                    Thread.Sleep(300);
                    Check.False(File.Exists(Path.Combine(rig.DolphinDir, "last-args.txt")), "Dolphin was never started");
                    string log = rig.AppLog();
                    Check.Contains(log, "another program", "the log says why");
                    Check.True(log.IndexOf("127.0.0.1", StringComparison.Ordinal) < 0, "and holds no address");
                }
                finally
                {
                    EndStandIn(holder);
                }

                // Once the other program is gone the same launch works.
                rig.Engine.StopGame();
                Check.Equal(GameProcessState.NotRunning, rig.Engine.GameState, "acknowledged");
                rig.Engine.LaunchGame(rig.NewLaunch(0));
                Check.Equal(GameProcessState.Starting, rig.Engine.GameState, "starts once the port is free");
                rig.WaitForFakePid("last-pid.txt");
            }
        }

        // ---- job object -------------------------------------------------------------------------

        private static Process StartStandIn(string mode, string outDir)
        {
            ProcessStartInfo si = new ProcessStartInfo(Scratch.FakeDolphinExe, "--fake-mode " + mode + " --fake-out \"" + outDir + "\"");
            si.UseShellExecute = false;
            si.CreateNoWindow = true;
            return Process.Start(si);
        }

        private static void EndStandIn(Process p)
        {
            if (p == null) return;
            try
            {
                if (!p.HasExited) p.Kill();
                p.WaitForExit(3000);
            }
            catch (Exception) { }
            p.Dispose();
        }

        private static int ReadPidFile(string file, int timeoutMs)
        {
            int pid = 0;
            Scratch.WaitUntil(delegate()
            {
                try { return File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out pid) && pid > 0; }
                catch (IOException) { return false; }
            }, timeoutMs);
            return pid;
        }

        /// <summary>
        /// The promise that matters most: if this app dies - crash, Task Manager, power-saving kill -
        /// Dolphin does not stay behind holding the controller and the screen. A second copy of this
        /// test program plays "the app": it starts a child in a job object and is then killed.
        /// </summary>
        private static void JobKillOnParentDeath()
        {
            string outDir = Scratch.NewDir("jobhost");
            string self = Assembly.GetExecutingAssembly().Location;
            ProcessStartInfo si = new ProcessStartInfo(self, "--jobhost \"" + Scratch.FakeDolphinExe + "\" \"" + outDir + "\"");
            si.UseShellExecute = false;
            si.CreateNoWindow = true;
            Process host = Process.Start(si);
            int childPid = 0;
            try
            {
                string ready = Path.Combine(outDir, "host-ready.txt");
                Check.True(Scratch.WaitUntil(delegate() { return File.Exists(ready); }, 20000), "the stand-in app started its child");
                Check.Equal("in-job", File.ReadAllText(ready), "the child was put in the job");
                childPid = ReadPidFile(Path.Combine(outDir, "last-pid.txt"), 15000);
                Check.True(childPid > 0, "the child is running");
                Check.False(Scratch.ProcessIsGone(childPid), "child alive while its parent lives");
                Thread.Sleep(300);
                Check.False(Scratch.ProcessIsGone(childPid), "child still alive");

                host.Kill();
                host.WaitForExit(5000);
                Check.True(Gone(childPid, 10000), "the child ended when its parent was killed");
            }
            finally
            {
                EndStandIn(host);
                Rig.KillStandIn(childPid);
            }
        }

        /// <summary>Run as "Engine.SelfTest.exe --jobhost fakeExe outDir": the stand-in app of the test above.</summary>
        public static int JobHost(string fakeExe, string outDir)
        {
            JobObject job = new JobObject();
            GameProcess p = GameProcess.Start(fakeExe, new string[] { "--fake-mode", "nowindow", "--fake-out", outDir }, null, job, true);
            File.WriteAllText(Path.Combine(outDir, "host-ready.txt"), p.InJob ? "in-job" : "not-in-job:" + p.JobError);
            Thread.Sleep(Timeout.Infinite);
            GC.KeepAlive(job);
            return 0;
        }

        private static void JobTerminateAll()
        {
            string outDir = Scratch.NewDir("jobtree");
            int parent = 0;
            int child = 0;
            JobObject job = new JobObject();
            GameProcess p = null;
            try
            {
                p = GameProcess.Start(Scratch.FakeDolphinExe, new string[] { "--fake-mode", "spawn", "--fake-out", outDir }, null, job, true);
                Check.True(p.InJob, "in the job (Windows error " + p.JobError + ")");
                parent = ReadPidFile(Path.Combine(outDir, "last-pid.txt"), 15000);
                child = ReadPidFile(Path.Combine(outDir, "child-pid.txt"), 15000);
                Check.Equal(p.Id, parent, "process id");
                Check.True(child > 0, "it started a child of its own");
                Check.False(p.HasExited, "running");
                Check.False(p.HasWindow, "no window");
                Check.Equal(0, p.RequestClose(), "nobody to ask to close");

                job.TerminateAll();
                Check.True(p.WaitForExit(5000), "the process ended");
                Check.True(p.HasExited, "has exited");
                Check.True(Gone(child, 5000), "and the child it had started ended too");
                p.Kill();
            }
            finally
            {
                if (p != null) p.Dispose();
                job.Dispose();
                Rig.KillStandIn(parent);
                Rig.KillStandIn(child);
            }

            // Closing the job handle alone is enough (this is what happens when the app dies).
            string outDir2 = Scratch.NewDir("jobtree");
            JobObject job2 = new JobObject();
            GameProcess p2 = GameProcess.Start(Scratch.FakeDolphinExe, new string[] { "--fake-mode", "nowindow", "--fake-out", outDir2 }, null, job2, true);
            int pid2 = p2.Id;
            try
            {
                Check.True(ReadPidFile(Path.Combine(outDir2, "last-pid.txt"), 15000) == pid2, "second process running");
                job2.Dispose();
                Check.True(Gone(pid2, 5000), "ended when the job was closed");
            }
            finally
            {
                p2.Dispose();
                job2.Dispose();
                Rig.KillStandIn(pid2);
            }
        }

        private static void ProcessHelpers()
        {
            // Exit codes come through, with and without a job.
            string outDir = Scratch.NewDir("proc");
            using (GameProcess p = GameProcess.Start(Scratch.FakeDolphinExe, new string[] { "--fake-mode", "exit:7", "--fake-out", outDir }, null, null, true))
            {
                Check.False(p.InJob, "no job asked for");
                Check.True(p.WaitForExit(15000), "ended");
                Check.Equal(7, p.ExitCode, "exit code");
                Check.False(p.HasWindow, "no window after exit");
                Check.Equal(0, p.RequestClose(), "nothing to close after exit");
                p.Kill();
            }

            // Something that is not a program: a clear exception, no dialog.
            string notProgram = Path.Combine(outDir, "NotAProgram.exe");
            File.WriteAllText(notProgram, "just text");
            Check.Throws<Win32Exception>(delegate() { GameProcess.Start(notProgram, new string[0], null, null, true); }, "not a program");
            Check.Throws<Win32Exception>(delegate() { GameProcess.Start(Path.Combine(outDir, "Missing.exe"), new string[0], null, null, true); }, "missing program");

            // Opting out of Windows' power throttling never throws, whatever Windows answers.
            ProcessTuning.DisablePowerThrottlingForThisProcess();
        }

        // ---- busy port --------------------------------------------------------------------------

        private static void PortBusyDetection()
        {
            const string address = "127.0.0.77";
            int port = Rig.FreeUdpPort(address);
            PortHolder free = PortProbe.Find(address, port);
            Check.True(free.Free && !free.Ours && !free.Other, "free port");

            // Held by this program (as the app's own Dolphin port will be).
            using (Socket ours = Rig.BindUdp(address, port))
            {
                PortHolder mine = PortProbe.Find(address, port);
                Check.True(mine.Ours, "held by us");
                Check.False(mine.Other, "nobody else");
                Check.False(mine.Free, "not free");
                Check.True(PortProbe.Find("127.0.0.78", port).Free, "another loopback address is a different listener");
                Check.True(PortProbe.Find(address, port + 1 > 65535 ? port - 1 : port + 1).Free, "another port is free");
            }
            Check.True(PortProbe.Find(address, port).Free, "free again once closed");

            // Held by another program (as the real XLink Kai would).
            string outDir = Scratch.NewDir("holder");
            Process holder = StartStandIn("udp:" + address + ":" + port, outDir);
            try
            {
                Check.True(Scratch.WaitUntil(delegate() { return File.Exists(Path.Combine(outDir, "udp-ready.txt")); }, 15000), "the other program is listening");
                PortHolder other = PortProbe.Find(address, port);
                Check.True(other.Other, "held by another program");
                Check.False(other.Ours, "not us");
                Check.False(other.Free, "not free");
                Check.Equal(holder.Id, other.OtherProcessId, "which program");
                Check.Contains(other.OtherProcessName, "FakeDolphin", "its name, for the log");
            }
            finally
            {
                EndStandIn(holder);
            }
            Check.True(Scratch.WaitUntil(delegate() { return PortProbe.Find(address, port).Free; }, 5000), "free again once that program is gone");

            Check.True(PortProbe.Find("not an address", port).Free, "nonsense in: free, no exception");
            Check.True(PortProbe.Find("::1", port).Free, "IPv6 in: free, no exception");
            Check.True(PortProbe.Find(null, port).Free, "null in: free, no exception");
        }

        private static byte[] Table(params int[][] rows)
        {
            byte[] t = new byte[4 + rows.Length * 12 + 8];
            BitConverter.GetBytes(rows.Length).CopyTo(t, 0);
            for (int i = 0; i < rows.Length; i++)
            {
                int at = 4 + i * 12;
                t[at] = (byte)rows[i][0];
                t[at + 1] = (byte)rows[i][1];
                t[at + 2] = (byte)rows[i][2];
                t[at + 3] = (byte)rows[i][3];
                t[at + 4] = (byte)(rows[i][4] >> 8);
                t[at + 5] = (byte)(rows[i][4] & 0xFF);
                BitConverter.GetBytes(rows[i][5]).CopyTo(t, at + 8);
            }
            return t;
        }

        private static void PortTableScan()
        {
            byte[] loopback = new byte[] { 127, 0, 0, 1 };
            const int me = 4000;

            PortHolder none = PortProbe.Scan(Table(new int[] { 127, 0, 0, 1, 34524, 77 }, new int[] { 192, 168, 1, 5, 34523, 78 }, new int[] { 127, 0, 0, 2, 34523, 79 }), loopback, 34523, me);
            Check.True(none.Free, "other ports, other addresses: free");

            PortHolder exact = PortProbe.Scan(Table(new int[] { 127, 0, 0, 1, 34523, 77 }), loopback, 34523, me);
            Check.True(exact.Other && !exact.Free && !exact.Ours, "exact address held by another program");
            Check.Equal(77, exact.OtherProcessId, "owner");

            // XLink Kai listens on every address: that blocks the loopback one too.
            PortHolder any = PortProbe.Scan(Table(new int[] { 0, 0, 0, 0, 34523, 912 }), loopback, 34523, me);
            Check.True(any.Other, "a listener on every address counts");
            Check.Equal(912, any.OtherProcessId, "owner");

            PortHolder mine = PortProbe.Scan(Table(new int[] { 127, 0, 0, 1, 34523, me }), loopback, 34523, me);
            Check.True(mine.Ours && !mine.Other && !mine.Free, "our own listener");

            PortHolder both = PortProbe.Scan(Table(new int[] { 127, 0, 0, 1, 34523, me }, new int[] { 0, 0, 0, 0, 34523, 55 }), loopback, 34523, me);
            Check.True(both.Ours && both.Other, "ours and someone else's at once are both seen");

            // The port is stored high byte first.
            PortHolder swapped = PortProbe.Scan(Table(new int[] { 127, 0, 0, 1, 0xDB86, 77 }), loopback, 0x86DB, me);
            Check.True(swapped.Free, "byte order is not confused (34523 is 0x86DB)");
            Check.Equal(0x86DB, Proto.DolphinPort, "the port Dolphin's adapter uses");

            // Damaged or odd tables never throw.
            Check.True(PortProbe.Scan(null, loopback, 34523, me).Free, "no table");
            Check.True(PortProbe.Scan(new byte[2], loopback, 34523, me).Free, "table too short");
            byte[] lying = Table(new int[] { 127, 0, 0, 1, 34523, 77 });
            BitConverter.GetBytes(1000).CopyTo(lying, 0);
            Check.True(PortProbe.Scan(lying, loopback, 34523, me).Free, "row count larger than the table");
            Check.True(PortProbe.Scan(Table(), loopback, 34523, me).Free, "empty table");
            Check.True(PortProbe.Scan(Table(new int[] { 127, 0, 0, 1, 34523, 77 }), new byte[16], 34523, me).Free, "not an IPv4 address");
        }
    }
}
