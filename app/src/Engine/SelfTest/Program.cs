using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Ddo.Engine.SelfTest
{
    /// <summary>
    /// Engine.SelfTest.exe. Everything runs in a scratch folder under %TEMP% against stand-in
    /// programs compiled on the spot; the real Dolphin is never started.
    ///
    ///   Engine.SelfTest.exe            run everything
    ///   Engine.SelfTest.exe patch.     run the tests whose name contains "patch."
    ///   Engine.SelfTest.exe -list      print the test names
    ///
    /// Extra tests appear when their inputs exist (see RealTests): "project.*" when the project's
    /// own patch file and unpacked game are found, "real.*" when DDO_REAL_DOLPHIN_DIR, DDO_REAL_DISC
    /// and DDO_REAL_SCRATCH are set.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            // A second copy of this program plays "the app that gets killed" in the job-object test.
            if (args != null && args.Length >= 3 && args[0] == "--jobhost") return GameTests.JobHost(args[1], args[2]);

            TestRunner t = new TestRunner("Engine");
            BasicTests.Register(t);
            PatchTests.Register(t);
            DolphinTests.Register(t);
            SetupTests.Register(t);
            GameTests.Register(t);
            RealTests.Register(t);
            try
            {
                return t.Run(args);
            }
            finally
            {
                Scratch.CleanUp();
            }
        }
    }

    /// <summary>
    /// Tests that need things from outside this package. Each is registered only when its inputs
    /// are there; when they are not, a NOTE line says so and the test is simply not part of the run
    /// (it is never counted as passed).
    /// </summary>
    internal static class RealTests
    {
        public static void Register(TestRunner t)
        {
            string root = FindProjectRoot();
            string patchFile = root == null ? null : FindProjectPatch(Path.Combine(Path.Combine(root, "gamepatch"), "out"));
            string extracted = root == null ? null : Path.Combine(root, "extracted");

            if (patchFile == null)
            {
                Note("project.* tests not run: no gamepatch/out/onlinerace-*.mkddpatch was found.");
            }
            else
            {
                t.Add("project.patch_file_is_readable", delegate() { ProjectPatchReadable(patchFile); });
                if (extracted != null && File.Exists(PathLayout.MainDol(extracted)))
                {
                    t.Add("project.patch_applies_to_the_stock_files", delegate() { ProjectPatchApplies(patchFile, extracted); });
                }
                else
                {
                    Note("project.patch_applies_to_the_stock_files not run: no unpacked game in extracted/.");
                }
            }

            string realDolphin = Environment.GetEnvironmentVariable("DDO_REAL_DOLPHIN_DIR");
            string realDisc = Environment.GetEnvironmentVariable("DDO_REAL_DISC");
            string realScratch = Environment.GetEnvironmentVariable("DDO_REAL_SCRATCH");
            if (string.IsNullOrEmpty(realDolphin))
            {
                Note("real.* tests not run: DDO_REAL_DOLPHIN_DIR is not set (they read the real Dolphin.exe and disc image; Dolphin itself is never started).");
                return;
            }
            t.Add("real.dolphin_is_accepted_and_fingerprinted", delegate() { RealDolphin(realDolphin); });
            if (string.IsNullOrEmpty(realDisc))
            {
                Note("real.disc_* tests not run: DDO_REAL_DISC is not set.");
                return;
            }
            t.Add("real.disc_image_is_accepted", delegate() { RealDisc(realDolphin, realDisc); });
            if (string.IsNullOrEmpty(realScratch) || patchFile == null)
            {
                Note("real.full_setup not run: DDO_REAL_SCRATCH is not set or there is no patch file.");
                return;
            }
            t.Add("real.full_setup_from_the_disc_image", delegate() { RealSetup(realDolphin, realDisc, realScratch, patchFile); });
        }

        private static void Note(string text)
        {
            Console.WriteLine("NOTE Engine: " + text);
        }

        private static string FindProjectRoot()
        {
            try
            {
                string given = Environment.GetEnvironmentVariable("DDO_PROJECT_ROOT");
                if (!string.IsNullOrEmpty(given) && Directory.Exists(given)) return given;
                string dir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\', '/');
                for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
                {
                    if (Directory.Exists(Path.Combine(dir, "gamepatch")) && Directory.Exists(Path.Combine(dir, "app"))) return dir;
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch (Exception) { }
            return null;
        }

        private static string FindProjectPatch(string outDir)
        {
            try
            {
                if (!Directory.Exists(outDir)) return null;
                string[] files = Directory.GetFiles(outDir, PatchPackage.FilePrefix + "*" + PatchPackage.FileSuffix);
                string best = null;
                for (int i = 0; i < files.Length; i++)
                {
                    if (best == null || PatchPackage.CompareVersions(VersionOf(files[i]), VersionOf(best)) > 0) best = files[i];
                }
                return best;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string VersionOf(string patchFile)
        {
            string name = Path.GetFileName(patchFile);
            return name.Substring(PatchPackage.FilePrefix.Length, name.Length - PatchPackage.FilePrefix.Length - PatchPackage.FileSuffix.Length);
        }

        // ---- the project's own patch file -------------------------------------------------------

        private static void ProjectPatchReadable(string patchFile)
        {
            PatchPackage p = PatchPackage.Load(patchFile);
            Check.Equal(VersionOf(patchFile), p.Version, "the version inside matches the file name");
            Check.Equal("GM4E01", p.BaseGame, "game");
            Check.Equal(0, p.BaseRev, "revision");
            Check.True(p.Ops.Count > 0, "it has ops");
            Check.True(Hashing.IsSha1Hex(p.BaseDolSha1), "base program hash");
            Check.True(Hashing.IsSha1Hex(p.ResultDolSha1), "result program hash");
            Check.True(p.Files.Count > 0, "it lists the files it changes");
            Check.NotNull(p.FileRow("sys/main.dol"), "the program file is listed");
            for (int i = 0; i < p.Ops.Count; i++) Check.NotNull(p.FileRow(p.Ops[i].Path), "op " + i + " has a file row");
            Console.WriteLine("NOTE Engine: project patch " + p.Version + ": " + p.Ops.Count + " ops in " + p.Files.Count + " files, result main.dol " + p.ResultDolSha1);
        }

        private static string CopyStockFiles(PatchPackage p, string extracted)
        {
            string root = Scratch.NewDir("stock");
            List<string> paths = new List<string>();
            paths.Add("sys/boot.bin");
            paths.Add("sys/main.dol");
            for (int i = 0; i < p.Files.Count; i++) if (!paths.Contains(p.Files[i].Path)) paths.Add(p.Files[i].Path);
            for (int i = 0; i < p.Ops.Count; i++) if (!paths.Contains(p.Ops[i].Path)) paths.Add(p.Ops[i].Path);
            for (int i = 0; i < paths.Count; i++)
            {
                string from = Path.Combine(extracted, paths[i].Replace('/', Path.DirectorySeparatorChar));
                string to = Path.Combine(root, paths[i].Replace('/', Path.DirectorySeparatorChar));
                Check.True(File.Exists(from), "the unpacked game has " + paths[i]);
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                File.Copy(from, to, true);
                File.SetAttributes(to, FileAttributes.Normal);
            }
            return root;
        }

        private static void CheckAllNew(PatchPackage p, string root, string what)
        {
            for (int i = 0; i < p.Files.Count; i++)
            {
                string file = Path.Combine(root, p.Files[i].Path.Replace('/', Path.DirectorySeparatorChar));
                Check.Equal(p.Files[i].NewSha1, Hashing.Sha1HexOfFile(file), what + ": " + p.Files[i].Path);
                // "size" is the stock size; a patched main.dol is longer when the patch adds code to it.
                bool grows = file.EndsWith("main.dol", StringComparison.OrdinalIgnoreCase) && p.Ops.Exists(delegate(PatchOp o) { return o.Kind == PatchOp.DolAddText; });
                if (p.Files[i].Size >= 0 && !(grows && new FileInfo(file).Length > p.Files[i].Size)) Check.Equal(p.Files[i].Size, new FileInfo(file).Length, what + ": size of " + p.Files[i].Path);
            }
        }

        private static void ProjectPatchApplies(string patchFile, string extracted)
        {
            PatchPackage p = PatchPackage.Load(patchFile);
            string root = CopyStockFiles(p, extracted);
            Check.Equal(p.BaseDolSha1, Hashing.Sha1HexOfFile(PathLayout.MainDol(root)), "the unpacked game's program file is the one the patch was made for");

            PatchOutcome o = PatchApplier.Apply(root, p, null, null, null);
            Check.True(o.Ok, "applied: " + o.Problem + " / " + o.Detail);
            Check.Equal(p.Ops.Count, o.OpsApplied, "every op applied");
            Check.Equal(p.ResultDolSha1, o.DolSha1, "patched program file is the promised one");
            CheckAllNew(p, root, "after apply");
            Check.Equal(0, Scratch.CountWorkFiles(root), "no work files");

            PatchOutcome again = PatchApplier.Apply(root, p, null, null, null);
            Check.True(again.Ok, "second apply: " + again.Detail);
            Check.Equal(0, again.OpsApplied, "nothing left to do");
            Check.Equal(p.Ops.Count, again.OpsAlreadyApplied, "all seen as done");

            // A stopped apply on a fresh copy, then finished.
            if (p.Files.Count > 1)
            {
                string root2 = CopyStockFiles(p, extracted);
                bool died = false;
                try
                {
                    PatchApplier.Apply(root2, p, null, null, delegate(int swapped) { if (swapped == 1) throw new PatchFaultException(); });
                }
                catch (PatchFaultException)
                {
                    died = true;
                }
                Check.True(died, "cut short after one file");
                PatchOutcome resumed = PatchApplier.Apply(root2, p, null, null, null);
                Check.True(resumed.Ok, "finished on the second run: " + resumed.Detail);
                Check.Equal(p.ResultDolSha1, resumed.DolSha1, "same result");
                CheckAllNew(p, root2, "after resume");
            }

            // One changed byte in a stock file: refused, nothing written.
            string root3 = CopyStockFiles(p, extracted);
            string victim = Path.Combine(root3, p.Files[0].Path.Replace('/', Path.DirectorySeparatorChar));
            byte[] bytes = File.ReadAllBytes(victim);
            bytes[bytes.Length / 2] ^= 0x10;
            File.WriteAllBytes(victim, bytes);
            string before = Scratch.Snapshot(root3);
            PatchOutcome refused = PatchApplier.Apply(root3, p, null, null, null);
            Check.False(refused.Ok, "a modified game is refused");
            Check.Equal(PatchApplier.WrongDiscText, refused.Problem, "with the wrong-disc message");
            Check.Equal(before, Scratch.Snapshot(root3), "and nothing was changed");
        }

        // ---- the real Dolphin and disc image (opt-in, read-only, Dolphin is never started) ------

        private static string Stamp(string file)
        {
            FileInfo info = new FileInfo(file);
            return info.Length + "|" + info.LastWriteTimeUtc.Ticks;
        }

        private static void RealDolphin(string dolphinDir)
        {
            DolphinFinder finder = new DolphinFinder(Scratch.NewDir("app"), new string[0], null);
            DolphinFinder.Details d = finder.Check(dolphinDir);
            Check.True(d.Info.Ok, "the real Dolphin is accepted: " + d.Info.Problem);
            Check.True(d.Info.HasXlinkAdapter, "it has the XLink adapter option");
            Check.True(d.Info.Version.Length > 0, "its version could be read");
            Check.Equal(40, d.Info.Sha1.Length, "fingerprint");
            Check.True(File.Exists(d.Info.ToolPath), "DolphinTool.exe is beside it");
            List<string> overrides = DolphinFinder.FindBundledOverrides(d.Info.ExePath);
            Check.Equal(0, overrides.Count, "its bundled per-game settings force nothing the mod needs (" + string.Join("; ", overrides.ToArray()) + ")");
            Console.WriteLine("NOTE Engine: real Dolphin version " + d.Info.Version + ", SHA-1 " + d.Info.Sha1
                + ", setting names not found in it: " + (d.UnknownSettings.Length == 0 ? "none" : string.Join(", ", d.UnknownSettings)));
        }

        private static void RealDisc(string dolphinDir, string disc)
        {
            string tool = Path.Combine(dolphinDir, DolphinFinder.ToolName);
            string before = Stamp(disc);
            DiscInfo info = DiscChecker.Verify(tool, disc, 60000, null, null);
            Check.True(info.Ok, "the real disc image is accepted: " + info.Problem);
            Check.Equal("GM4E01", info.GameId, "game id");
            Check.Equal(0, info.Revision, "revision");
            Check.Equal(before, Stamp(disc), "the image was only read");

            // The real tool on something that is not a disc image.
            string notDisc = Path.Combine(Scratch.NewDir("notdisc"), "letter.iso");
            File.WriteAllText(notDisc, "Dear all, this is not a GameCube disc.");
            Check.Equal(DiscChecker.NotADiscText, DiscChecker.Verify(tool, notDisc, 60000, null, null).Problem, "a non-disc file gets the not-a-disc message from the real tool");
        }

        private static string ListStamp(string dir)
        {
            if (!Directory.Exists(dir)) return "(absent)";
            StringBuilder sb = new StringBuilder();
            string[] files = Directory.GetFiles(dir, "*", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++) sb.Append(Path.GetFileName(files[i])).Append('|').Append(Stamp(files[i])).Append('\n');
            return sb.ToString();
        }

        private static void RealSetup(string dolphinDir, string disc, string scratch, string patchFile)
        {
            string work = Path.Combine(scratch, "real-setup-" + Process.GetCurrentProcess().Id);
            PathLayout.DeleteTree(work);
            string exeDir = Path.Combine(work, "app");
            string appData = Path.Combine(work, "appdata");
            Directory.CreateDirectory(Path.Combine(exeDir, "patch"));
            Directory.CreateDirectory(appData);
            File.Copy(patchFile, Path.Combine(Path.Combine(exeDir, "patch"), Path.GetFileName(patchFile)));
            PatchPackage patch = PatchPackage.Load(patchFile);

            string discBefore = Stamp(disc);
            string normalConfig = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dolphin Emulator"), "Config");
            string normalBefore = ListStamp(normalConfig);

            EngineOptions options = new EngineOptions();
            options.AppDataRoot = appData;
            options.DolphinSearchDirs = new string[0];
            EngineCore engine = new EngineCore(exeDir, new SystemClock(), options);
            try
            {
                List<SetupProgress> progress = new List<SetupProgress>();
                engine.SetupProgressChanged += delegate(SetupProgress p) { lock (progress) { progress.Add(p); } };
                Stopwatch watch = Stopwatch.StartNew();
                engine.BeginSetup(Path.Combine(dolphinDir, DolphinFinder.ExeName), disc);
                bool ended = Scratch.WaitUntil(delegate()
                {
                    lock (progress)
                    {
                        if (progress.Count == 0) return false;
                        SetupStep s = progress[progress.Count - 1].Step;
                        return s == SetupStep.Done || s == SetupStep.Failed || s == SetupStep.Cancelled;
                    }
                }, 10 * 60 * 1000);
                Check.True(ended, "setup ended within ten minutes");
                SetupProgress last;
                lock (progress) { last = progress[progress.Count - 1]; }
                Check.Equal(SetupStep.Done, last.Step, "setup from the real disc image: " + last.Text);
                long seconds = watch.ElapsedMilliseconds / 1000;

                SetupStatus status = engine.GetSetupStatus();
                Check.True(status.Complete, "complete: " + status.Problem);
                BuildFingerprint f = engine.GetFingerprint();
                Check.NotNull(f, "fingerprint");
                Check.Equal(patch.ResultDolSha1, f.DolSha1, "the patched program file is the one the patch promises");
                Check.Equal(patch.Version, f.PatchVersion, "patch version");
                Check.Equal("GM4E01", f.Game, "game");
                Check.True(f.DolphinVersion.Length > 0, "Dolphin version");
                for (int i = 0; i < patch.Files.Count; i++)
                {
                    string file = Path.Combine(engine.Paths.GameDir, patch.Files[i].Path.Replace('/', Path.DirectorySeparatorChar));
                    Check.Equal(patch.Files[i].NewSha1, Hashing.Sha1HexOfFile(file), "patched " + patch.Files[i].Path);
                }
                int files = Directory.GetFiles(engine.Paths.GameDir, "*", SearchOption.AllDirectories).Length;
                Check.True(files > 100, "the whole game was unpacked (" + files + " files)");
                Check.True(File.Exists(Path.Combine(Path.Combine(engine.Paths.DolphinUserDir, "Config"), "Dolphin.ini")), "private Dolphin.ini written");
                Check.Equal(discBefore, Stamp(disc), "the disc image was only read");
                Check.Equal(normalBefore, ListStamp(normalConfig), "the normal Dolphin settings folder was only read");
                Console.WriteLine("NOTE Engine: real setup took " + seconds + " s, " + files + " files in the game folder, controller settings copied: "
                    + File.Exists(Path.Combine(Path.Combine(engine.Paths.DolphinUserDir, "Config"), "GCPadNew.ini")));
            }
            finally
            {
                engine.Dispose();
                // The unpacked game is the owner's own copy; it does not stay in the scratch folder.
                PathLayout.DeleteTree(work);
            }
            Check.False(Directory.Exists(work), "scratch folder removed");
        }
    }
}
