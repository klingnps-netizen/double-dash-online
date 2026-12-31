using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace Ddo.Engine.SelfTest
{
    /// <summary>
    /// A whole pretend install in a scratch folder: an app folder with a patch file, an app-data
    /// folder, a stand-in Dolphin with its stand-in disc tool, a pretend "normal" Dolphin settings
    /// folder and a pretend disc image. Nothing real is touched.
    /// </summary>
    internal sealed class Rig : IDisposable
    {
        public const int Seed = 50;

        public readonly string ExeDir;
        public readonly string AppData;
        public readonly string DolphinDir;
        public readonly string DolphinExe;
        public readonly string NormalUserDir;
        public readonly string ImageDir;
        public readonly string Image;
        public readonly EngineOptions Options = new EngineOptions();
        public readonly FakeClock Clock = new FakeClock();
        public readonly List<SetupProgress> Progress = new List<SetupProgress>();
        public readonly List<GameProcessState> States = new List<GameProcessState>();
        public Scratch.SyntheticPatch Patch;
        public EngineCore Engine;

        public Rig(bool writePatch, bool patchWithRows)
        {
            ExeDir = Scratch.NewDir("app");
            AppData = Scratch.NewDir("appdata");
            DolphinDir = Scratch.MakeDolphinFolder("dolphin", true, true, "9999");
            DolphinExe = Path.Combine(DolphinDir, "Dolphin.exe");
            NormalUserDir = Scratch.NewDir("normal dolphin");
            Directory.CreateDirectory(Path.Combine(NormalUserDir, "Config"));
            File.WriteAllText(Path.Combine(Path.Combine(NormalUserDir, "Config"), "GCPadNew.ini"), "[GCPad1]\r\nDevice = DInput/0/Keyboard Mouse\r\n");
            ImageDir = Scratch.NewDir("discs");
            Image = Scratch.MakeFakeImage(ImageDir, "Mario Kart - Double Dash!! (USA).rvz", Scratch.GoodHeader, Seed);
            Patch = new Scratch.SyntheticPatch(Seed, "1.0.0", patchWithRows, 0);
            if (writePatch) Patch.Builder.WriteFile(ExeDir);

            Options.AppDataRoot = AppData;
            Options.DolphinSearchDirs = new string[0];
            Options.NormalDolphinUserDirs = new string[] { NormalUserDir };
            Options.DolphinUdpPort = FreeUdpPort("127.0.0.1");
            Open();
        }

        /// <summary>A rig whose setup has already run to the end.</summary>
        public static Rig Ready()
        {
            Rig rig = new Rig(true, true);
            SetupProgress last = rig.RunSetup(rig.DolphinExe, rig.Image);
            Check.Equal(SetupStep.Done, last.Step, "setup of the test rig: " + last.Text);
            return rig;
        }

        public void Open()
        {
            Engine = new EngineCore(ExeDir, Clock, Options);
            Engine.SetupProgressChanged += delegate(SetupProgress p) { lock (Progress) { Progress.Add(p); } };
            Engine.GameStateChanged += delegate(GameProcessState s) { lock (States) { States.Add(s); } };
        }

        /// <summary>Closes the engine and starts a new one on the same folders, like restarting the app.</summary>
        public void Reopen()
        {
            Engine.Dispose();
            Open();
        }

        public string DataDir { get { return Engine.Paths.DataDir; } }
        public string GameDir { get { return Engine.Paths.GameDir; } }
        public string BuildDir { get { return Path.Combine(Engine.Paths.TempDir, PathLayout.BuildFolderName); } }

        public int ProgressCount()
        {
            lock (Progress) { return Progress.Count; }
        }

        private SetupProgress TerminalSince(int start)
        {
            lock (Progress)
            {
                for (int i = start; i < Progress.Count; i++)
                {
                    SetupStep s = Progress[i].Step;
                    if (s == SetupStep.Done || s == SetupStep.Failed || s == SetupStep.Cancelled) return Progress[i];
                }
            }
            return null;
        }

        public SetupProgress WaitForEnd(int start)
        {
            bool ended = Scratch.WaitUntil(delegate() { return TerminalSince(start) != null; }, 60000);
            Check.True(ended, "setup came to an end within a minute");
            Check.True(Scratch.WaitUntil(delegate() { return !Engine.IsSetupRunning; }, 5000), "setup is no longer marked as running");
            return TerminalSince(start);
        }

        /// <summary>Runs setup to its end and returns the last progress report (Done, Failed or Cancelled).</summary>
        public SetupProgress RunSetup(string dolphinExe, string image)
        {
            int start = ProgressCount();
            Engine.BeginSetup(dolphinExe, image);
            return WaitForEnd(start);
        }

        /// <summary>The steps reported since 'start', without repeats, e.g. "CheckingDolphin,CheckingDisc,Failed".</summary>
        public string StepsSince(int start)
        {
            StringBuilder sb = new StringBuilder();
            lock (Progress)
            {
                SetupStep last = SetupStep.NotStarted;
                for (int i = start; i < Progress.Count; i++)
                {
                    if (i > start && Progress[i].Step == last) continue;
                    last = Progress[i].Step;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(last.ToString());
                }
            }
            return sb.ToString();
        }

        public bool SawStep(int start, SetupStep step)
        {
            lock (Progress)
            {
                for (int i = start; i < Progress.Count; i++) if (Progress[i].Step == step) return true;
            }
            return false;
        }

        /// <summary>What the stand-in disc tool was asked to do with the image, e.g. "header,extract".</summary>
        public string ToolCalls(string image)
        {
            string file = image + ".calls";
            if (!File.Exists(file)) return "";
            return File.ReadAllText(file).Trim().Replace("\n", ",");
        }

        public string AppLog()
        {
            Engine.FileLog.Flush();
            return Scratch.ReadShared(Engine.FileLog.PathOf(LogChannel.App));
        }

        public string StatesText()
        {
            lock (States)
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < States.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(States[i].ToString());
                }
                return sb.ToString();
            }
        }

        // ---- the game ---------------------------------------------------------------------------

        public GameLaunch NewLaunch(int slot)
        {
            GameLaunch launch = new GameLaunch();
            launch.Slot = slot;
            launch.DolphinPortAddress = "127.0.0.1";
            launch.Fullscreen = false;
            return launch;
        }

        /// <summary>Moves the pretend clock on in small steps, ticking the engine, until the condition holds.</summary>
        public bool TickUntil(Func<bool> condition, int realTimeoutMs, int clockStepMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < realTimeoutMs)
            {
                Engine.Tick();
                if (condition()) return true;
                Clock.Advance(clockStepMs);
                Thread.Sleep(20);
            }
            Engine.Tick();
            return condition();
        }

        /// <summary>The process id the stand-in Dolphin wrote down when it started.</summary>
        public int WaitForFakePid(string fileName)
        {
            string file = Path.Combine(DolphinDir, fileName);
            int pid = 0;
            bool got = Scratch.WaitUntil(delegate()
            {
                try
                {
                    return File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out pid) && pid > 0;
                }
                catch (IOException) { return false; }
            }, 15000);
            Check.True(got, "the stand-in Dolphin started and wrote " + fileName);
            return pid;
        }

        public static int FreeUdpPort(string address)
        {
            using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Bind(new IPEndPoint(IPAddress.Parse(address), 0));
                return ((IPEndPoint)s.LocalEndPoint).Port;
            }
        }

        public static Socket BindUdp(string address, int port)
        {
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Bind(new IPEndPoint(IPAddress.Parse(address), port));
            return s;
        }

        /// <summary>Ends a stand-in process this test run started (known by the id it wrote down), if it still runs.</summary>
        public static void KillStandIn(int pid)
        {
            if (pid <= 0) return;
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    string name = p.ProcessName;
                    if (name.IndexOf("Dolphin", StringComparison.OrdinalIgnoreCase) < 0 && name.IndexOf("Engine.SelfTest", StringComparison.OrdinalIgnoreCase) < 0) return;
                    if (!p.HasExited) p.Kill();
                    p.WaitForExit(3000);
                }
            }
            catch (Exception) { }
        }

        private static int ReadPid(string file)
        {
            try
            {
                int pid;
                if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), out pid)) return pid;
            }
            catch (Exception) { }
            return 0;
        }

        public void Dispose()
        {
            try { Engine.Dispose(); } catch (Exception) { }
            // Belt and braces: nothing this rig started may outlive the test.
            KillStandIn(ReadPid(Path.Combine(DolphinDir, "last-pid.txt")));
            KillStandIn(ReadPid(Path.Combine(DolphinDir, "child-pid.txt")));
        }
    }

    /// <summary>First-run setup, end to end, against the stand-in Dolphin and disc tool.</summary>
    internal static class SetupTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("setup.full_run_makes_a_ready_game", FullRun);
            t.Add("setup.survives_an_app_restart", SurvivesRestart);
            t.Add("setup.missing_or_damaged_patch_file", MissingPatch);
            t.Add("setup.wrong_disc_is_refused_with_a_clear_message", WrongDisc);
            t.Add("setup.bad_dolphin_is_refused", BadDolphin);
            t.Add("setup.not_enough_disk_space", NoSpace);
            t.Add("setup.unpack_failure_leaves_nothing", UnpackFailure);
            t.Add("setup.patch_refusal_leaves_no_game", PatchRefused);
            t.Add("setup.cancel_during_unpack", CancelDuringUnpack);
            t.Add("setup.interrupted_patch_resumes_without_unpacking_again", InterruptedPatch);
            t.Add("setup.new_patch_version_needs_and_gets_a_rebuild", NewPatchVersion);
            t.Add("setup.failed_rerun_keeps_the_working_game", FailedRerun);
            t.Add("setup.changed_game_files_are_noticed", Tampering);
            t.Add("setup.second_begin_is_ignored_and_listeners_cannot_break_it", BeginTwice);
            t.Add("setup.log_has_no_profile_path", LogPrivacy);
            t.Add("setup.says_when_no_controller_is_set_up", NoController);
        }

        /// <summary>
        /// A Dolphin without a controller works, but the race would be driven with the keyboard or not
        /// at all. The Dolphin check has to say so (it used to be one line in app.log), and has to
        /// notice when the player has set one up, without a restart of the app.
        /// </summary>
        private static void NoController()
        {
            using (Rig rig = new Rig(true, true))
            {
                string pad = Path.Combine(Path.Combine(rig.NormalUserDir, "Config"), "GCPadNew.ini");
                File.WriteAllText(pad, "[GCPad1]\r\nDevice = DInput/0/Keyboard Mouse\r\nButtons/A = X\r\nMain Stick/Up = UP\r\n");
                DolphinInfo keyboard = rig.Engine.LocateDolphin(rig.DolphinExe);
                Check.True(keyboard.Ok, "this Dolphin can be used");
                Check.Contains(keyboard.Problem ?? "(nothing)", "No controller is set up in Dolphin", "but the player is told");
                Check.Contains(keyboard.Problem, "keyboard", "what the game would use instead");
                Check.Contains(keyboard.Problem, "choose Controllers and set up Port 1", "and what to do");
                Check.Equal(keyboard.Problem, rig.Engine.LocateDolphin(null).Problem, "the same for the Dolphin already in use");
                Check.Equal(EngineCore.ChooseDiscText, rig.Engine.GetSetupStatus().Problem, "it does not hold up setup: next is the disc");

                File.WriteAllText(pad, "[GCPad1]\r\nDevice = SDL/0/XInput Controller #1\r\nButtons/A = `Button A`\r\nMain Stick/Up = `Left Y+`\r\n");
                Check.IsNull(rig.Engine.LocateDolphin(null).Problem, "set up in the meantime: nothing to say any more");
                File.Delete(pad);
                Check.Contains(rig.Engine.LocateDolphin(null).Problem ?? "(nothing)", "keyboard", "Dolphin never set up at all: its keyboard controls");
                Check.Contains(rig.AppLog(), "No controller is set up in Dolphin", "the log has it too");
            }
        }

        private static string FileStamp(string path)
        {
            FileInfo info = new FileInfo(path);
            return info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + Hashing.Sha1HexOfFile(path);
        }

        private static void FullRun()
        {
            using (Rig rig = new Rig(true, true))
            {
                // Before anything: nothing is ready, and the status says what to do first.
                SetupStatus s0 = rig.Engine.GetSetupStatus();
                Check.False(s0.DolphinOk, "no Dolphin yet");
                Check.False(s0.Complete, "not complete");
                Check.Equal(DolphinFinder.NotFoundText, s0.Problem, "first problem is Dolphin");
                Check.IsNull(rig.Engine.GetFingerprint(), "no fingerprint before setup");
                Check.Throws<InvalidOperationException>(delegate() { rig.Engine.LaunchGame(rig.NewLaunch(0)); }, "launch before setup");
                Check.Equal(DiscChecker.NeedDolphinText, rig.Engine.VerifyDisc(rig.Image).Problem, "disc check needs Dolphin's tool");

                // The player points at Dolphin, then at the disc image.
                DolphinInfo dolphin = rig.Engine.LocateDolphin(rig.DolphinExe);
                Check.True(dolphin.Ok, "Dolphin accepted: " + dolphin.Problem);
                DiscInfo disc = rig.Engine.VerifyDisc(rig.Image);
                Check.True(disc.Ok, "disc accepted: " + disc.Problem);
                SetupStatus s1 = rig.Engine.GetSetupStatus();
                Check.True(s1.DolphinOk, "Dolphin ok after the pick");
                Check.False(s1.DiscChosen, "no disc remembered yet");
                Check.Equal(EngineCore.ChooseDiscText, s1.Problem, "next problem is the disc");

                string imageBefore = FileStamp(rig.Image);
                string normalBefore = Scratch.Snapshot(rig.NormalUserDir);
                int start = rig.ProgressCount();
                SetupProgress last = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(SetupStep.Done, last.Step, "ended with Done: " + last.Text);
                Check.Equal(100, last.Percent, "100 percent");
                Check.Equal(EngineCore.DoneText, last.Text, "last text");
                Check.Equal("CheckingDolphin,CheckingDisc,Extracting,Patching,PreparingProfile,Done", rig.StepsSince(start), "steps in order");
                lock (rig.Progress)
                {
                    for (int i = start + 1; i < rig.Progress.Count; i++)
                    {
                        Check.True(rig.Progress[i].Percent >= rig.Progress[i - 1].Percent, "percent never goes back");
                        Check.True(rig.Progress[i].Text.Length > 0, "every report has a sentence");
                    }
                }

                SetupStatus s2 = rig.Engine.GetSetupStatus();
                Check.True(s2.DolphinOk && s2.DiscChosen && s2.GameReady && s2.Complete, "everything ready");
                Check.IsNull(s2.Problem, "no problem");

                // The private copy is the patched game, and only that.
                rig.Patch.CheckPatched(rig.GameDir, "game folder");
                Check.True(File.Exists(Path.Combine(Path.Combine(rig.GameDir, "sys"), "boot.bin")), "disc header copied");
                Check.True(File.Exists(Path.Combine(rig.GameDir, PathLayout.GameMarkerName)), "marker written");
                Check.False(File.Exists(Path.Combine(rig.GameDir, PathLayout.ExtractMarkerName)), "unpack marker not left in the game");
                Check.Equal(0, Scratch.CountWorkFiles(rig.GameDir), "no work files in the game");
                Check.False(Directory.Exists(rig.BuildDir), "build folder gone");
                Check.False(Directory.Exists(Path.Combine(rig.Engine.Paths.TempDir, PathLayout.OldGameFolderName)), "no old game folder");

                // The disc image was only read: same bytes, same time stamp.
                Check.Equal(imageBefore, FileStamp(rig.Image), "disc image untouched");
                Check.Equal("header,header,extract", rig.ToolCalls(rig.Image), "what the disc tool was asked to do");
                Check.Equal(normalBefore, Scratch.Snapshot(rig.NormalUserDir), "the normal Dolphin folder was only read");

                // Settings remembered.
                AppSettings saved = rig.Engine.SettingsStore.Load();
                Check.Equal(rig.DolphinExe, saved.DolphinPath, "Dolphin path remembered");
                Check.Equal(rig.Image, saved.DiscImagePath, "disc image path remembered");

                // Private Dolphin profile.
                string config = Path.Combine(rig.Engine.Paths.DolphinUserDir, "Config");
                Check.True(File.Exists(Path.Combine(config, "Dolphin.ini")), "Dolphin.ini");
                Check.True(File.Exists(Path.Combine(config, "GFX.ini")), "GFX.ini");
                Check.True(File.Exists(Path.Combine(config, "Hotkeys.ini")), "Hotkeys.ini");
                Check.True(File.Exists(Path.Combine(config, "GCPadNew.ini")), "controller settings copied");
                Check.True(PathLayout.IsInside(rig.AppData, rig.Engine.Paths.DolphinUserDir), "profile is inside our data folder");

                // The fingerprint players are matched on.
                BuildFingerprint f = rig.Engine.GetFingerprint();
                Check.NotNull(f, "fingerprint");
                Check.Equal(Proto.ProtocolVersion, f.Protocol, "protocol");
                Check.Equal(Proto.AppVersion, f.AppVersion, "app version");
                Check.Equal("GM4E01", f.Game, "game");
                Check.Equal(0, f.Rev, "revision");
                Check.Equal("1.0.0", f.PatchVersion, "patch version");
                Check.Equal(rig.Patch.ResultDolSha1, f.DolSha1, "patched program hash");
                Check.Equal(Hashing.Sha1HexOfFile(rig.DolphinExe), f.DolphinSha1, "Dolphin hash");
                Check.Equal("9999", f.DolphinVersion, "Dolphin version");

                string log = rig.AppLog();
                Check.Contains(log, "Setup finished.", "log: end");
                Check.Contains(log, "Patch 1.0.0 applied", "log: patch");
                Check.Contains(log, "AudioStretch", "log: the unknown setting is named");
            }
        }

        private static void SurvivesRestart()
        {
            using (Rig rig = Rig.Ready())
            {
                BuildFingerprint before = rig.Engine.GetFingerprint();
                rig.Reopen();
                SetupStatus s = rig.Engine.GetSetupStatus();
                Check.True(s.Complete, "still complete after a restart: " + s.Problem);
                BuildFingerprint after = rig.Engine.GetFingerprint();
                Check.NotNull(after, "fingerprint after restart");
                Check.Equal(before.DolSha1, after.DolSha1, "same game hash");
                Check.Equal(before.DolphinSha1, after.DolphinSha1, "same Dolphin hash");
                Check.Equal(before.PatchVersion, after.PatchVersion, "same patch");
                Check.True(rig.Engine.LocateDolphin(null).Ok, "Dolphin is found again from the remembered path");
                // The previous session's log was kept.
                Check.True(File.Exists(Path.Combine(rig.Engine.Paths.LogsDir, "app.previous.log")), "previous log kept");
                Check.Contains(File.ReadAllText(Path.Combine(rig.Engine.Paths.LogsDir, "app.previous.log")), "Setup finished.", "and it is the last session's");
            }
        }

        private static void MissingPatch()
        {
            using (Rig rig = new Rig(false, false))
            {
                int start = rig.ProgressCount();
                SetupProgress last = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(SetupStep.Failed, last.Step, "failed");
                Check.Equal("The online patch file is missing. Unzip the whole Double Dash Online folder again.", last.Text, "the agreed sentence");
                Check.Equal("CheckingDolphin,CheckingDisc,Failed", rig.StepsSince(start), "stopped before unpacking");
                Check.Equal("header", rig.ToolCalls(rig.Image), "nothing was unpacked");
                Check.False(Directory.Exists(rig.GameDir), "no game folder");
                Check.Equal(PatchPackage.MissingText, rig.Engine.GetSetupStatus().Problem, "status says the same");

                // A patch file that is not a patch file.
                Directory.CreateDirectory(Path.Combine(rig.ExeDir, "patch"));
                File.WriteAllText(Path.Combine(Path.Combine(rig.ExeDir, "patch"), "onlinerace-1.0.0.mkddpatch"), "broken download");
                SetupProgress damaged = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(SetupStep.Failed, damaged.Step, "failed");
                Check.Equal(PatchPackage.DamagedText, damaged.Text, "damaged text");
                Check.False(Directory.Exists(rig.GameDir), "still no game folder");

                // Put a good one there: setup now goes through.
                rig.Patch.Builder.WriteFile(rig.ExeDir);
                Check.Equal(SetupStep.Done, rig.RunSetup(rig.DolphinExe, rig.Image).Step, "works once the patch file is there");
            }
        }

        private static void WrongDisc()
        {
            using (Rig rig = new Rig(true, true))
            {
                string europe = Scratch.MakeFakeImage(rig.ImageDir, "europe.iso", "{\"game_id\":\"GM4P01\",\"revision\":0}", Rig.Seed);
                string japan = Scratch.MakeFakeImage(rig.ImageDir, "japan.iso", "{\"game_id\":\"GM4J01\",\"revision\":0}", Rig.Seed);
                string rev1 = Scratch.MakeFakeImage(rig.ImageDir, "rev1.iso", "{\"game_id\":\"GM4E01\",\"revision\":1}", Rig.Seed);
                string other = Scratch.MakeFakeImage(rig.ImageDir, "melee.iso", "{\"game_id\":\"GALE01\",\"revision\":2}", Rig.Seed);
                string notDisc = Path.Combine(rig.ImageDir, "notes.txt");
                File.WriteAllText(notDisc, "shopping list");

                string[] images = new string[] { europe, japan, rev1, other, notDisc, Path.Combine(rig.ImageDir, "gone.iso") };
                string[] texts = new string[] { DiscChecker.EuropeText, DiscChecker.JapanText, DiscChecker.WrongRevisionText(1), DiscChecker.OtherGameText, DiscChecker.NotADiscText, DiscChecker.NoFileText };
                for (int i = 0; i < images.Length; i++)
                {
                    int start = rig.ProgressCount();
                    SetupProgress last = rig.RunSetup(rig.DolphinExe, images[i]);
                    Check.Equal(SetupStep.Failed, last.Step, "failed for " + Path.GetFileName(images[i]));
                    Check.Equal(texts[i], last.Text, "message for " + Path.GetFileName(images[i]));
                    Check.Equal("CheckingDolphin,CheckingDisc,Failed", rig.StepsSince(start), "stopped at the disc check");
                    Check.False(Directory.Exists(rig.GameDir), "no game folder");
                    Check.False(Directory.Exists(rig.BuildDir), "no build folder");
                    Check.True(rig.ToolCalls(images[i]).IndexOf("extract", StringComparison.Ordinal) < 0, "a refused image is never unpacked");
                }
                Check.Equal("", rig.Engine.SettingsStore.Load().DiscImagePath, "a refused image is not remembered");
                Check.Contains(DiscChecker.EuropeText, "USA", "the message says which version is needed");
            }
        }

        private static void BadDolphin()
        {
            using (Rig rig = new Rig(true, true))
            {
                SetupProgress none = rig.RunSetup(null, rig.Image);
                Check.Equal(SetupStep.Failed, none.Step, "no Dolphin anywhere");
                Check.Equal(DolphinFinder.NotFoundText, none.Text, "not found text");

                string old = Scratch.MakeDolphinFolder("dolphin", false, true, "5.0");
                SetupProgress tooOld = rig.RunSetup(Path.Combine(old, "Dolphin.exe"), rig.Image);
                Check.Equal(DolphinFinder.TooOldText, tooOld.Text, "too old text");

                string noTool = Scratch.MakeDolphinFolder("dolphin", true, false, "9999");
                Check.Equal(DolphinFinder.NoToolText, rig.RunSetup(Path.Combine(noTool, "Dolphin.exe"), rig.Image).Text, "no tool text");
                Check.Equal(DolphinFinder.NoFileText, rig.RunSetup(Path.Combine(noTool, "Elsewhere.exe"), rig.Image).Text, "missing exe text");

                Check.Equal("", rig.Engine.SettingsStore.Load().DolphinPath, "a refused Dolphin is not remembered");
                Check.Equal("", rig.ToolCalls(rig.Image), "the disc was never looked at");
                Check.False(Directory.Exists(rig.GameDir), "no game folder");

                // With the path remembered from a good run, null means "the one you know".
                Check.Equal(SetupStep.Done, rig.RunSetup(rig.DolphinExe, rig.Image).Step, "good Dolphin");
                Check.Equal(SetupStep.Done, rig.RunSetup(null, rig.Image).Step, "null uses the remembered Dolphin");
            }
        }

        private static void NoSpace()
        {
            using (Rig rig = new Rig(true, true))
            {
                long free = 10L * 1024 * 1024;
                string askedAbout = null;
                rig.Options.FreeSpace = delegate(string dir) { askedAbout = dir; return free; };
                int start = rig.ProgressCount();
                SetupProgress last = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(SetupStep.Failed, last.Step, "failed");
                Check.Contains(last.Text, "Not enough free disk space", "message");
                Check.Contains(last.Text, "700 MB", "says how much is needed");
                Check.Equal(rig.DataDir, askedAbout, "the drive that is checked is the data folder's");
                Check.Equal("header", rig.ToolCalls(rig.Image), "nothing was unpacked");
                Check.False(Directory.Exists(rig.GameDir), "no game folder");
                Check.True(rig.SawStep(start, SetupStep.Extracting), "it got as far as the unpack step");

                free = 5L * 1024 * 1024 * 1024;
                Check.Equal(SetupStep.Done, rig.RunSetup(rig.DolphinExe, rig.Image).Step, "works with enough space");

                Check.Contains(EngineCore.NotEnoughSpaceText(700L * 1024 * 1024, "D:\\Data\\DoubleDashOnline"), "on drive D:", "names the drive");
            }
        }

        private static void UnpackFailure()
        {
            using (Rig rig = new Rig(true, true))
            {
                File.WriteAllText(rig.Image + ".failextract", "");
                SetupProgress last = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(SetupStep.Failed, last.Step, "failed");
                Check.Equal(EngineCore.UnpackFailedText, last.Text, "message");
                Check.False(Directory.Exists(rig.GameDir), "no game folder");
                Check.False(Directory.Exists(rig.BuildDir), "half-made build folder removed");
                File.Delete(rig.Image + ".failextract");

                // The tool says it worked, but a part of the game is not there.
                File.Delete(Path.Combine(Path.Combine(rig.Image + ".tree", "sys"), "apploader.img"));
                SetupProgress incomplete = rig.RunSetup(rig.DolphinExe, rig.Image);
                Check.Equal(EngineCore.UnpackFailedText, incomplete.Text, "an incomplete unpack is a failed unpack");
                Check.False(Directory.Exists(rig.GameDir), "no game folder");
                Check.False(Directory.Exists(rig.BuildDir), "build folder removed");
            }
        }

        private static void PatchRefused()
        {
            using (Rig rig = new Rig(true, true))
            {
                // A disc with the right name on it but other contents (a modified image).
                string modded = Scratch.MakeFakeImage(rig.ImageDir, "modded.iso", Scratch.GoodHeader, Rig.Seed + 1);
                int start = rig.ProgressCount();
                SetupProgress last = rig.RunSetup(rig.DolphinExe, modded);
                Check.Equal(SetupStep.Failed, last.Step, "failed");
                Check.Equal(PatchApplier.WrongDiscText, last.Text, "message");
                Check.Equal("CheckingDolphin,CheckingDisc,Extracting,Patching,Failed", rig.StepsSince(start), "stopped at the patch step");
                Check.False(Directory.Exists(rig.GameDir), "no game folder - nothing half-made");
                Check.False(Directory.Exists(rig.BuildDir), "the useless copy was removed");
                Check.False(rig.Engine.GetSetupStatus().GameReady, "not ready");
                Check.IsNull(rig.Engine.GetFingerprint(), "no fingerprint");
            }
        }

        private static void CancelDuringUnpack()
        {
            using (Rig rig = new Rig(true, true))
            {
                File.WriteAllText(rig.Image + ".slow", "60000");
                int start = rig.ProgressCount();
                rig.Engine.BeginSetup(rig.DolphinExe, rig.Image);
                Check.True(rig.Engine.IsSetupRunning, "running");
                string partial = Path.Combine(Path.Combine(rig.BuildDir, "sys"), "partial.tmp");
                Check.True(Scratch.WaitUntil(delegate() { return File.Exists(partial); }, 20000), "the unpack is under way");

                Stopwatch watch = Stopwatch.StartNew();
                rig.Engine.CancelSetup();
                SetupProgress last = rig.WaitForEnd(start);
                Check.Equal(SetupStep.Cancelled, last.Step, "cancelled");
                Check.Equal(EngineCore.CancelledText, last.Text, "message");
                Check.True(watch.ElapsedMilliseconds < 15000, "cancel does not wait for the unpack to finish");
                Check.False(rig.Engine.IsSetupRunning, "not running");
                Check.False(Directory.Exists(rig.GameDir), "no game folder");
                Check.False(Directory.Exists(rig.BuildDir), "half-unpacked folder removed");
                Check.Equal(rig.DolphinExe, rig.Engine.SettingsStore.Load().DolphinPath, "what was already checked stays remembered");

                // Cancelling when nothing runs does nothing, and setup can simply be started again.
                rig.Engine.CancelSetup();
                File.Delete(rig.Image + ".slow");
                Check.Equal(SetupStep.Done, rig.RunSetup(rig.DolphinExe, rig.Image).Step, "a later run works");
            }
        }

        private static void InterruptedPatch()
        {
            for (int mode = 0; mode < 2; mode++)
            {
                using (Rig rig = new Rig(true, mode == 1))
                {
                    bool armed = true;
                    rig.Options.PatchFaultHook = delegate(int swapped)
                    {
                        if (armed && swapped == 1) throw new PatchFaultException();
                    };
                    SetupProgress first = rig.RunSetup(rig.DolphinExe, rig.Image);
                    Check.Equal(SetupStep.Failed, first.Step, "the first run died in the patch step");
                    Check.False(Directory.Exists(rig.GameDir), "no game folder after the crash");
                    Check.False(rig.Engine.GetSetupStatus().GameReady, "not ready");
                    Check.True(File.Exists(Path.Combine(rig.BuildDir, PathLayout.ExtractMarkerName)), "the unpacked copy is still there, marked as complete");
                    Check.Equal("header,extract", rig.ToolCalls(rig.Image), "unpacked once");

                    armed = false;
                    int start = rig.ProgressCount();
                    SetupProgress second = rig.RunSetup(rig.DolphinExe, rig.Image);
                    Check.Equal(SetupStep.Done, second.Step, "the second run finished: " + second.Text);
                    Check.Equal("header,extract,header", rig.ToolCalls(rig.Image), "the disc was not unpacked a second time");
                    rig.Patch.CheckPatched(rig.GameDir, "game after resume");
                    Check.Equal(rig.Patch.ResultDolSha1, rig.Engine.GetFingerprint().DolSha1, "fingerprint after resume");
                    Check.Equal(0, Scratch.CountWorkFiles(rig.GameDir), "no work files");
                    Check.Contains(rig.AppLog(), "already unpacked", "the log says it carried on");
                }
            }
        }

        private static void NewPatchVersion()
        {
            using (Rig rig = Rig.Ready())
            {
                Scratch.SyntheticPatch next = new Scratch.SyntheticPatch(Rig.Seed, "1.1.0", true, 1);
                next.Builder.WriteFile(rig.ExeDir);
                SetupStatus s = rig.Engine.GetSetupStatus();
                Check.False(s.GameReady, "the game made with the old patch is not ready for the new app");
                Check.False(s.Complete, "not complete");
                Check.Equal(EngineCore.NeedsRebuildText, s.Problem, "says a rebuild is needed");
                Check.IsNull(rig.Engine.GetFingerprint(), "no fingerprint meanwhile");
                Check.True(s.DiscChosen, "the disc image is still known");

                SetupProgress last = rig.RunSetup(null, rig.Engine.SettingsStore.Load().DiscImagePath);
                Check.Equal(SetupStep.Done, last.Step, "rebuilt: " + last.Text);
                next.CheckPatched(rig.GameDir, "game after the rebuild");
                BuildFingerprint f = rig.Engine.GetFingerprint();
                Check.Equal("1.1.0", f.PatchVersion, "new patch version");
                Check.Equal(next.ResultDolSha1, f.DolSha1, "new game hash");
                Check.NotEqual(rig.Patch.ResultDolSha1, f.DolSha1, "which differs from the old one");
                Check.False(Directory.Exists(Path.Combine(rig.Engine.Paths.TempDir, PathLayout.OldGameFolderName)), "the old game was cleared away");
                Check.False(Directory.Exists(rig.BuildDir), "build folder gone");
            }
        }

        private static void FailedRerun()
        {
            using (Rig rig = Rig.Ready())
            {
                string gameBefore = Scratch.Snapshot(rig.GameDir);
                string europe = Scratch.MakeFakeImage(rig.ImageDir, "europe.iso", "{\"game_id\":\"GM4P01\",\"revision\":0}", Rig.Seed);
                Check.Equal(SetupStep.Failed, rig.RunSetup(rig.DolphinExe, europe).Step, "refused at the disc check");
                Check.Equal(gameBefore, Scratch.Snapshot(rig.GameDir), "the working game is untouched");

                string modded = Scratch.MakeFakeImage(rig.ImageDir, "modded.iso", Scratch.GoodHeader, Rig.Seed + 3);
                Check.Equal(SetupStep.Failed, rig.RunSetup(rig.DolphinExe, modded).Step, "refused at the patch step");
                Check.Equal(gameBefore, Scratch.Snapshot(rig.GameDir), "the working game is still untouched");

                File.WriteAllText(rig.Image + ".slow", "60000");
                int start = rig.ProgressCount();
                rig.Engine.BeginSetup(rig.DolphinExe, rig.Image);
                Check.True(Scratch.WaitUntil(delegate() { return File.Exists(Path.Combine(Path.Combine(rig.BuildDir, "sys"), "partial.tmp")); }, 20000), "unpacking again");
                rig.Engine.CancelSetup();
                Check.Equal(SetupStep.Cancelled, rig.WaitForEnd(start).Step, "cancelled");
                File.Delete(rig.Image + ".slow");
                Check.Equal(gameBefore, Scratch.Snapshot(rig.GameDir), "and untouched by a cancelled rebuild");

                Check.True(rig.Engine.GetSetupStatus().Complete, "still complete");
                Check.NotNull(rig.Engine.GetFingerprint(), "still has its fingerprint");
            }
        }

        private static void Tampering()
        {
            using (Rig rig = Rig.Ready())
            {
                Check.True(rig.Engine.GetSetupStatus().Complete, "complete to begin with");

                string dol = PathLayout.MainDol(rig.GameDir);
                byte[] good = File.ReadAllBytes(dol);
                byte[] bad = (byte[])good.Clone();
                bad[0x200] ^= 1;
                Thread.Sleep(40);
                File.WriteAllBytes(dol, bad);
                SetupStatus s = rig.Engine.GetSetupStatus();
                Check.False(s.GameReady, "a changed program file is noticed");
                Check.Equal(EngineCore.NeedsRebuildText, s.Problem, "says a rebuild is needed");
                Check.IsNull(rig.Engine.GetFingerprint(), "no fingerprint for a changed game");
                Check.Throws<InvalidOperationException>(delegate() { rig.Engine.LaunchGame(rig.NewLaunch(0)); }, "a changed game is not started");
                Thread.Sleep(40);
                File.WriteAllBytes(dol, good);
                Check.True(rig.Engine.GetSetupStatus().Complete, "complete again once restored");

                // Not only the program file: the patch lists every file it changes.
                string arc = Scratch.SyntheticPatch.FileOf(rig.GameDir, Scratch.SyntheticPatch.ArcPath);
                byte[] arcGood = File.ReadAllBytes(arc);
                Thread.Sleep(40);
                File.WriteAllBytes(arc, rig.Patch.Stock[Scratch.SyntheticPatch.ArcPath]);
                Check.False(rig.Engine.GetSetupStatus().GameReady, "an unpatched data file is noticed too");
                Thread.Sleep(40);
                File.WriteAllBytes(arc, arcGood);
                Check.True(rig.Engine.GetSetupStatus().Complete, "complete again");

                File.Delete(Path.Combine(rig.GameDir, PathLayout.GameMarkerName));
                SetupStatus noMarker = rig.Engine.GetSetupStatus();
                Check.False(noMarker.GameReady, "no marker, no game");
                Check.Equal(EngineCore.NotSetUpText, noMarker.Problem, "says it is not set up");

                // Setup puts it right again.
                Check.Equal(SetupStep.Done, rig.RunSetup(null, rig.Image).Step, "setup repairs it");
                Check.True(rig.Engine.GetSetupStatus().Complete, "complete after the repair");
            }
        }

        private static void BeginTwice()
        {
            using (Rig rig = new Rig(true, true))
            {
                rig.Engine.SetupProgressChanged += delegate(SetupProgress p) { throw new InvalidOperationException("a listener with a bug"); };
                File.WriteAllText(rig.Image + ".slow", "1500");
                int start = rig.ProgressCount();
                rig.Engine.BeginSetup(rig.DolphinExe, rig.Image);
                rig.Engine.BeginSetup(rig.DolphinExe, rig.Image);
                rig.Engine.BeginSetup(null, null);
                SetupProgress last = rig.WaitForEnd(start);
                Check.Equal(SetupStep.Done, last.Step, "done in spite of the faulty listener: " + last.Text);
                Thread.Sleep(300);
                Check.Equal("CheckingDolphin,CheckingDisc,Extracting,Patching,PreparingProfile,Done", rig.StepsSince(start), "one run only");
                Check.Equal("header,extract", rig.ToolCalls(rig.Image), "one unpack only");
            }
        }

        private static void LogPrivacy()
        {
            using (Rig rig = Rig.Ready())
            {
                rig.Engine.LocateDolphin(null);
                rig.Engine.VerifyDisc(Path.Combine(rig.ImageDir, "gone.iso"));
                rig.RunSetup(Path.Combine(rig.DolphinDir, "Missing.exe"), rig.Image);
                string log = rig.AppLog();
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                Check.True(profile.Length > 3, "there is a profile folder to look for");
                Check.True(log.IndexOf(profile, StringComparison.OrdinalIgnoreCase) < 0, "the player's profile folder (and so their Windows name) is not in app.log");
                if (PathLayout.IsInside(profile, Scratch.Root))
                {
                    Check.Contains(log, "%USERPROFILE%", "paths are shown shortened instead");
                }
                string[] lines = log.Split(new char[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
                Check.True(lines.Length > 10, "the log has lines");
                Check.Contains(lines[0], "Double Dash Online", "first line names the app");
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i].TrimEnd('\r');
                    Check.True(line.Length > 14 && line[2] == ':' && line[12] == ' ' && line[13] == '[', "every line is 'time [source] sentence': " + line);
                }
            }
        }
    }
}
