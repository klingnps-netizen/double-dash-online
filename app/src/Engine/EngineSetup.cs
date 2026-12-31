using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Ddo.Engine
{
    /// <summary>
    /// First-run setup (CONTRACTS.md 11.4): check Dolphin -> check the disc image -> unpack it into
    /// temp\game-build -> patch that copy -> move it to game\ in one step -> write the private
    /// Dolphin profile. The disc image is only ever read. game\ is either absent or complete:
    /// everything half-made lives in temp\.
    ///
    /// Resumable: a finished unpack is remembered by a marker file, so a retry after a failed or
    /// interrupted patch step does not unpack again; the patch step itself can be re-run safely
    /// (see PatchApplier). Cancellable between and inside the long steps.
    /// </summary>
    internal sealed partial class EngineCore
    {
        public const string CancelledText = "Setup was cancelled.";
        public const string UnpackFailedText = "Couldn't unpack your disc image. Check the file isn't damaged and that there is free disk space, then try again.";
        public const string UnexpectedText = "Setup hit an unexpected problem. Try again; if it keeps happening, send the developers the file logs\\app.log.";
        public const string CouldNotMoveText = "Couldn't put the game files in place. Close anything that has the Double Dash Online folder open, then try again.";
        public const string DoneText = "All set. The game is ready.";

        private Thread setupThread;
        private volatile bool setupCancel;
        private bool setupRunning;

        public bool IsSetupRunning
        {
            get { lock (gate) { return setupRunning; } }
        }

        public void BeginSetup(string dolphinExePath, string discImagePath)
        {
            Thread t;
            lock (gate)
            {
                if (disposed || setupRunning) return;
                setupRunning = true;
                setupCancel = false;
                t = new Thread(delegate() { RunSetup(dolphinExePath, discImagePath); });
                t.IsBackground = true;
                t.Name = "ddo-setup";
                setupThread = t;
            }
            t.Start();
        }

        public void CancelSetup()
        {
            setupCancel = true;
        }

        private bool SetupCancelled()
        {
            return setupCancel;
        }

        private void Report(SetupStep step, int percent, string text)
        {
            SetupProgress p = new SetupProgress();
            p.Step = step;
            p.Percent = percent < 0 ? 0 : (percent > 100 ? 100 : percent);
            p.Text = text ?? "";
            Action<SetupProgress> handler = SetupProgressChanged;
            if (handler == null) return;
            try
            {
                handler(p);
            }
            catch (Exception e)
            {
                fileLog.App("engine", "A listener failed while handling setup progress (" + LogSafe.Error(e) + ").");
            }
        }

        private void FinishSetup(SetupStep step, int percent, string text)
        {
            lock (gate)
            {
                setupRunning = false;
                setupThread = null;
            }
            if (step == SetupStep.Failed) fileLog.App("engine", "Setup failed: " + text);
            else if (step == SetupStep.Cancelled) fileLog.App("engine", "Setup was cancelled.");
            else fileLog.App("engine", "Setup finished.");
            Report(step, percent, text);
        }

        private void RunSetup(string dolphinExePath, string discImagePath)
        {
            int percent = 0;
            try
            {
                lock (gate)
                {
                    if (IsGameAlive())
                    {
                        // Never swap the game folder out from under a running game.
                        percent = -1;
                    }
                }
                if (percent < 0)
                {
                    FinishSetup(SetupStep.Failed, 0, GameRunningText);
                    return;
                }

                // ---- 1. Dolphin -----------------------------------------------------------------
                Report(SetupStep.CheckingDolphin, 1, "Checking Dolphin...");
                fileLog.App("engine", "Setup started.");
                DolphinFinder.Details details;
                if (string.IsNullOrEmpty(dolphinExePath))
                {
                    DolphinInfo found = CurrentDolphin();
                    details = found.Ok ? finder.Check(found.ExePath) : null;
                    if (details == null)
                    {
                        FinishSetup(SetupStep.Failed, 1, found.Problem ?? DolphinFinder.NotFoundText);
                        return;
                    }
                }
                else
                {
                    details = finder.Check(dolphinExePath);
                }
                DolphinInfo dolphin = details.Info;
                if (!dolphin.Ok)
                {
                    FinishSetup(SetupStep.Failed, 1, dolphin.Problem ?? DolphinFinder.NotFoundText);
                    return;
                }
                fileLog.App("engine", "Dolphin: " + LogSafe.PathText(dolphin.ExePath) + ", version "
                    + (dolphin.Version.Length > 0 ? dolphin.Version : "unknown") + ", fingerprint " + dolphin.Sha1 + ".");
                if (details.UnknownSettings.Length > 0)
                {
                    fileLog.App("engine", "Note: this Dolphin does not seem to know these settings, so they will have no effect: "
                        + string.Join(", ", details.UnknownSettings) + ".");
                }
                List<string> overrides = DolphinFinder.FindBundledOverrides(dolphin.ExePath);
                if (overrides.Count > 0)
                {
                    fileLog.App("engine", "Warning: Dolphin's own per-game settings override settings the online mod needs ("
                        + string.Join("; ", overrides.ToArray()) + "). Online play may not work with this Dolphin.");
                }
                string dolphinPath = dolphin.ExePath;
                settings.Update(delegate(AppSettings s) { s.DolphinPath = dolphinPath; });
                lock (gate) { lastLocatedDolphin = dolphinPath; }
                if (SetupCancelled()) { FinishSetup(SetupStep.Cancelled, 2, CancelledText); return; }

                // ---- 2. the disc image and the patch file ---------------------------------------
                percent = 5;
                Report(SetupStep.CheckingDisc, percent, "Checking your disc image...");
                DiscInfo disc = DiscChecker.Verify(dolphin.ToolPath, discImagePath, options.HeaderTimeoutMs, SetupCancelled, fileLog);
                if (SetupCancelled()) { FinishSetup(SetupStep.Cancelled, percent, CancelledText); return; }
                if (!disc.Ok)
                {
                    fileLog.App("engine", "Disc image refused: " + (disc.Problem ?? "unknown problem"));
                    FinishSetup(SetupStep.Failed, percent, disc.Problem ?? DiscChecker.NotADiscText);
                    return;
                }
                fileLog.App("engine", "Disc image is " + disc.GameId + " revision " + disc.Revision.ToString(CultureInfo.InvariantCulture) + ".");
                string imagePath = PathLayout.Full(discImagePath);
                settings.Update(delegate(AppSettings s) { s.DiscImagePath = imagePath; });

                string patchProblem;
                PatchPackage patch = LoadPatch(out patchProblem);
                if (patch == null)
                {
                    FinishSetup(SetupStep.Failed, percent, patchProblem ?? PatchPackage.MissingText);
                    return;
                }

                // ---- 3. unpack -------------------------------------------------------------------
                percent = 10;
                Report(SetupStep.Extracting, percent, "Copying the game from your disc image...");
                PathLayout.EnsureDir(paths.TempDir);
                string build = Path.Combine(paths.TempDir, PathLayout.BuildFolderName);
                string extractMarker = Path.Combine(build, PathLayout.ExtractMarkerName);
                string imageKey = ImageKey(imagePath);
                bool reuse = imageKey != null && ReadMarkerKey(extractMarker) == imageKey && File.Exists(PathLayout.MainDol(build));
                if (reuse)
                {
                    fileLog.App("engine", "The game was already unpacked by an earlier setup run; carrying on from there.");
                }
                else
                {
                    if (!PathLayout.DeleteTree(build))
                    {
                        FinishSetup(SetupStep.Failed, percent, CouldNotMoveText);
                        return;
                    }
                    long free = FreeBytes(paths.DataDir);
                    if (free >= 0 && free < options.RequiredFreeBytes)
                    {
                        FinishSetup(SetupStep.Failed, percent, NotEnoughSpaceText(options.RequiredFreeBytes, paths.DataDir));
                        return;
                    }
                    ToolResult r = ToolRunner.Run(dolphin.ToolPath, new string[] { "extract", "-i", imagePath, "-o", build, "-q" },
                        options.ExtractTimeoutMs, SetupCancelled,
                        delegate()
                        {
                            long size = FolderSize(build);
                            long expected = Math.Max(1, options.ExpectedExtractBytes);
                            int pct = 10 + (int)Math.Min(59, size * 60 / expected);
                            Report(SetupStep.Extracting, pct, "Copying the game from your disc image...");
                        });
                    if (r.Cancelled || SetupCancelled())
                    {
                        PathLayout.DeleteTree(build);
                        FinishSetup(SetupStep.Cancelled, percent, CancelledText);
                        return;
                    }
                    bool complete = r.Started && !r.TimedOut && r.ExitCode == 0
                        && File.Exists(PathLayout.MainDol(build))
                        && File.Exists(Path.Combine(Path.Combine(build, "sys"), "boot.bin"))
                        && File.Exists(Path.Combine(Path.Combine(build, "sys"), "bi2.bin"))
                        && File.Exists(Path.Combine(Path.Combine(build, "sys"), "apploader.img"))
                        && Directory.Exists(Path.Combine(build, "files"));
                    if (!complete)
                    {
                        fileLog.App("engine", "Unpacking failed (" + (r.TimedOut ? "took too long" : "exit code " + r.ExitCode.ToString(CultureInfo.InvariantCulture))
                            + "): " + LogSafe.Scrub(Shorten(r.StdErr.Length > 0 ? r.StdErr : r.StdOut)));
                        PathLayout.DeleteTree(build);
                        FinishSetup(SetupStep.Failed, percent, UnpackFailedText);
                        return;
                    }
                    File.WriteAllText(extractMarker, new JsonObject().Set("image", imageKey ?? "").ToString(), new UTF8Encoding(false));
                    fileLog.App("engine", "The game was unpacked (" + (FolderSize(build) / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB).");
                }
                if (SetupCancelled()) { FinishSetup(SetupStep.Cancelled, 70, CancelledText); return; }

                // ---- 4. patch --------------------------------------------------------------------
                percent = 70;
                Report(SetupStep.Patching, percent, "Adding Online Race to your copy of the game...");
                PatchOutcome outcome = PatchApplier.Apply(build, patch,
                    delegate(int pct) { Report(SetupStep.Patching, 70 + pct * 20 / 100, "Adding Online Race to your copy of the game..."); },
                    SetupCancelled, options.PatchFaultHook);
                if (outcome.Cancelled)
                {
                    FinishSetup(SetupStep.Cancelled, percent, CancelledText);
                    return;
                }
                if (!outcome.Ok)
                {
                    fileLog.App("engine", "Patching refused: " + LogFormat.Clean(outcome.Detail ?? "") + ".");
                    // A copy that does not take the patch is no use to keep.
                    PathLayout.DeleteTree(build);
                    FinishSetup(SetupStep.Failed, percent, outcome.Problem ?? PatchApplier.CouldNotWriteText);
                    return;
                }
                fileLog.App("engine", "Patch " + patch.Version + " applied: " + outcome.OpsApplied.ToString(CultureInfo.InvariantCulture) + " changes made, "
                    + outcome.OpsAlreadyApplied.ToString(CultureInfo.InvariantCulture) + " already in place. Game program fingerprint " + outcome.DolSha1 + ".");

                // ---- 5. put it in place (one rename) --------------------------------------------
                percent = 92;
                Report(SetupStep.Patching, percent, "Putting the game in place...");
                JsonObject marker = new JsonObject()
                    .Set("patch", patch.Version)
                    .Set("dol_sha1", outcome.DolSha1)
                    .Set("game", disc.GameId)
                    .Set("rev", disc.Revision)
                    .Set("app", Proto.AppVersion);
                File.WriteAllText(Path.Combine(build, PathLayout.GameMarkerName), marker.ToString(), new UTF8Encoding(false));
                try { File.Delete(extractMarker); } catch (Exception) { }
                bool gameAlive;
                lock (gate) { gameAlive = IsGameAlive(); }
                if (gameAlive)
                {
                    FinishSetup(SetupStep.Failed, percent, GameRunningText);
                    return;
                }
                if (!SwapIntoPlace(build))
                {
                    FinishSetup(SetupStep.Failed, percent, CouldNotMoveText);
                    return;
                }
                lock (gate)
                {
                    hashCache.Clear();
                }

                // ---- 6. the private Dolphin profile ---------------------------------------------
                percent = 95;
                Report(SetupStep.PreparingProfile, percent, "Getting the game's settings ready...");
                try
                {
                    AppSettings now = settings.Load();
                    ProfileResult profile = ProfileWriter.Write(BuildProfileRequest(dolphin.ExePath, SlotAddress.MacText(0), Proto.DolphinLoopbackAddress, now.Fullscreen));
                    LogProfile(profile);
                }
                catch (Exception e)
                {
                    fileLog.App("engine", "Couldn't write the private Dolphin settings (" + LogSafe.Error(e) + ").");
                    FinishSetup(SetupStep.Failed, percent, ProfileFailedText);
                    return;
                }

                FinishSetup(SetupStep.Done, 100, DoneText);
            }
            catch (PatchFaultException)
            {
                // Only a self-test throws this, to stand in for the app dying in the middle of the
                // patch step: nothing is cleaned up, exactly as after a real crash.
                FinishSetup(SetupStep.Failed, percent, UnexpectedText);
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Setup stopped on an error (" + LogSafe.Error(e) + ").");
                FinishSetup(SetupStep.Failed, percent, UnexpectedText);
            }
        }

        /// <summary>
        /// temp\game-build becomes game\. An existing game\ is first moved aside (and moved back if
        /// the second rename fails), so there is never a moment with a half-made game\.
        /// </summary>
        private bool SwapIntoPlace(string build)
        {
            string old = Path.Combine(paths.TempDir, PathLayout.OldGameFolderName);
            try
            {
                if (!PathLayout.DeleteTree(old)) return false;
                bool hadOld = Directory.Exists(paths.GameDir);
                if (hadOld) Directory.Move(paths.GameDir, old);
                try
                {
                    Directory.Move(build, paths.GameDir);
                }
                catch (Exception e)
                {
                    fileLog.App("engine", "Couldn't move the new game files into place (" + LogSafe.Error(e) + ").");
                    if (hadOld && !Directory.Exists(paths.GameDir))
                    {
                        try { Directory.Move(old, paths.GameDir); } catch (Exception) { }
                    }
                    return false;
                }
                PathLayout.DeleteTree(old);
                return true;
            }
            catch (Exception e)
            {
                fileLog.App("engine", "Couldn't move the old game files aside (" + LogSafe.Error(e) + ").");
                return false;
            }
        }

        // ---- small helpers ----------------------------------------------------------------------

        /// <summary>Identifies an image file without reading it: name, size and time of last change.</summary>
        private static string ImageKey(string imagePath)
        {
            try
            {
                FileInfo info = new FileInfo(imagePath);
                if (!info.Exists) return null;
                return info.Name + "|" + info.Length.ToString(CultureInfo.InvariantCulture) + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string ReadMarkerKey(string markerFile)
        {
            try
            {
                if (!File.Exists(markerFile)) return null;
                JsonObject obj;
                if (!Json.TryParseObject(File.ReadAllText(markerFile, Encoding.UTF8), out obj)) return null;
                string key = obj.GetString("image", null);
                return string.IsNullOrEmpty(key) ? null : key;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Free bytes on the drive holding the folder, or -1 when Windows will not say.</summary>
        private long FreeBytes(string dir)
        {
            try
            {
                if (options.FreeSpace != null) return options.FreeSpace(dir);
                ulong available, total, totalFree;
                if (NativeMethods.GetDiskFreeSpaceEx(dir, out available, out total, out totalFree))
                {
                    return available > long.MaxValue ? long.MaxValue : (long)available;
                }
            }
            catch (Exception) { }
            return -1;
        }

        internal static string NotEnoughSpaceText(long requiredBytes, string dataDir)
        {
            string drive = "";
            try
            {
                string root = Path.GetPathRoot(dataDir) ?? "";
                if (root.Length >= 2 && root[1] == ':') drive = " on drive " + root.Substring(0, 2).ToUpperInvariant();
            }
            catch (Exception) { }
            long mb = (requiredBytes + 1024 * 1024 - 1) / (1024 * 1024);
            return "Not enough free disk space. Double Dash Online needs about " + mb.ToString(CultureInfo.InvariantCulture)
                + " MB free" + drive + ". Free some space and try again.";
        }

        private static long FolderSize(string dir)
        {
            long total = 0;
            try
            {
                if (!Directory.Exists(dir)) return 0;
                foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { total += new FileInfo(f).Length; }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
            return total;
        }

        private static string Shorten(string text)
        {
            string t = (text ?? "").Trim();
            return t.Length > 300 ? t.Substring(0, 300) : t;
        }
    }
}
