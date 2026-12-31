using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Ddo.Engine
{
    internal sealed class PatchOutcome
    {
        public bool Ok;
        public bool Cancelled;
        /// <summary>Plain English for the screen when Ok is false.</summary>
        public string Problem;
        /// <summary>For app.log: what exactly went wrong.</summary>
        public string Detail;
        /// <summary>SHA-1 of sys/main.dol after the patch (40 hex).</summary>
        public string DolSha1 = "";
        public int FilesChanged;
        public int OpsApplied;
        public int OpsAlreadyApplied;
    }

    /// <summary>
    /// Applies a patch to an unpacked copy of the game (never to the disc image).
    ///
    /// Safety rules:
    ///  - An edit is made only where the bytes being replaced have the SHA-1 the patch expects. If
    ///    they already equal the new bytes the edit counts as done. Anything else refuses the whole
    ///    patch and nothing is changed.
    ///  - Every file is changed on a working copy ("name.ddo-new") and swapped in with one atomic
    ///    rename, and only after every op of every file has been checked. So after a crash or power
    ///    cut each file is either entirely old or entirely new, and running the patch again finishes
    ///    the job (an interrupted apply is resumable).
    ///  - Paths were validated when the patch was loaded and are checked again here to lie inside
    ///    the game folder.
    ///  - Where the manifest carries whole-file hashes ("files", gamepatch/PATCH-FORMAT.md) they
    ///    are used as well: a file must be the stock one or the patched one before anything is
    ///    written, the working copy must come out as the patched one before it is swapped in, and
    ///    every listed file is read back at the end.
    /// </summary>
    internal static class PatchApplier
    {
        public const string WorkSuffix = ".ddo-new";

        public const string WrongDiscText = "Your disc image doesn't match the one this patch was made for. Double Dash Online needs an unmodified Mario Kart: Double Dash!! (USA) disc.";
        public const string MissingFileText = "Part of the game is missing after unpacking. Check your disc image isn't damaged, then run setup again.";
        public const string ResultWrongText = "The patched game didn't come out as expected. Unzip the whole Double Dash Online folder again, then run setup again.";
        public const string CouldNotWriteText = "Couldn't change the game files. Check there is free disk space and that your antivirus isn't blocking Double Dash Online, then run setup again.";
        public const string CancelledText = "Setup was cancelled.";

        private sealed class Staged
        {
            public string RelativePath;
            public string Target;
            public string Work;
            public bool Changed;
        }

        /// <param name="gameRoot">Folder with sys\ and files\.</param>
        /// <param name="progress">Called with 0..100 as work proceeds. May be null.</param>
        /// <param name="cancel">True stops before anything is swapped in. May be null.</param>
        /// <param name="faultHook">Test hook: called with the number of files swapped in so far, just before each swap.</param>
        public static PatchOutcome Apply(string gameRoot, PatchPackage patch, Action<int> progress, Func<bool> cancel, Action<int> faultHook)
        {
            PatchOutcome outcome = new PatchOutcome();
            List<Staged> staged = new List<Staged>();
            bool committing = false;
            try
            {
                string root = PathLayout.Full(gameRoot);
                string dol = PathLayout.MainDol(root);
                if (!File.Exists(dol)) return Fail(outcome, MissingFileText, "sys/main.dol is missing");

                // Group the ops by file, keeping the manifest's order inside each file.
                List<string> order = new List<string>();
                Dictionary<string, List<PatchOp>> byFile = new Dictionary<string, List<PatchOp>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < patch.Ops.Count; i++)
                {
                    PatchOp op = patch.Ops[i];
                    List<PatchOp> list;
                    if (!byFile.TryGetValue(op.Path, out list))
                    {
                        list = new List<PatchOp>();
                        byFile[op.Path] = list;
                        order.Add(op.Path);
                    }
                    list.Add(op);
                }

                // Leftovers of an interrupted run are never trusted: they are thrown away and redone.
                for (int i = 0; i < order.Count; i++)
                {
                    string target = Resolve(root, order[i]);
                    if (target == null) return Fail(outcome, PatchPackage.DamagedText, "path leaves the game folder: " + order[i]);
                    DeleteQuietly(target + WorkSuffix);
                }

                // The copy must be of the disc the patch was made for (PATCH-FORMAT.md, step 2.1).
                if (patch.BaseGame.Length > 0)
                {
                    string boot = Path.Combine(Path.Combine(root, "sys"), "boot.bin");
                    if (!File.Exists(boot)) return Fail(outcome, MissingFileText, "sys/boot.bin is missing");
                    byte[] head = new byte[8];
                    int got;
                    using (FileStream bs = new FileStream(boot, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        got = bs.Read(head, 0, head.Length);
                    }
                    string id = got >= 6 ? LogFormat.Clean(Encoding.ASCII.GetString(head, 0, 6)) : "";
                    bool revOk = patch.BaseRev < 0 || (got >= 8 && head[7] == patch.BaseRev);
                    if (!string.Equals(id, patch.BaseGame, StringComparison.Ordinal) || !revOk)
                    {
                        return Fail(outcome, WrongDiscText, "sys/boot.bin is not " + patch.BaseGame + " revision " + patch.BaseRev);
                    }
                }

                // Files the patch lists but does not edit must still be the expected ones.
                for (int i = 0; i < patch.Files.Count; i++)
                {
                    PatchFileRow listed = patch.Files[i];
                    if (byFile.ContainsKey(listed.Path)) continue;
                    string listedTarget = Resolve(root, listed.Path);
                    if (listedTarget == null) return Fail(outcome, PatchPackage.DamagedText, "path leaves the game folder: " + listed.Path);
                    if (!File.Exists(listedTarget)) return Fail(outcome, MissingFileText, "game file is missing: " + listed.Path);
                    string listedNow = Hashing.Sha1HexOfFile(listedTarget);
                    if (!Hashing.SameHex(listedNow, listed.OldSha1) && !Hashing.SameHex(listedNow, listed.NewSha1))
                    {
                        return Fail(outcome, WrongDiscText, listed.Path + " has SHA-1 " + listedNow + ", expected " + listed.OldSha1);
                    }
                }

                // The program file must be the untouched one, or the fully patched one.
                // (Without a result hash in the manifest, a patched program file cannot be told from a
                // foreign one here; then the per-op checks below decide.)
                string dolNow = Hashing.Sha1HexOfFile(dol);
                bool hasDolOps = byFile.ContainsKey("sys/main.dol");
                bool dolIsBase = patch.BaseDolSha1.Length == 0 || Hashing.SameHex(dolNow, patch.BaseDolSha1);
                bool dolIsResult = patch.ResultDolSha1.Length > 0 && Hashing.SameHex(dolNow, patch.ResultDolSha1);
                bool cannotTell = patch.ResultDolSha1.Length == 0 && hasDolOps;
                if (!dolIsBase && !dolIsResult && !cannotTell)
                {
                    return Fail(outcome, WrongDiscText, "sys/main.dol has SHA-1 " + dolNow + ", expected " + patch.BaseDolSha1);
                }

                // Stage: every op is checked and carried out on working copies.
                for (int i = 0; i < order.Count; i++)
                {
                    if (cancel != null && cancel())
                    {
                        Discard(staged);
                        outcome.Cancelled = true;
                        return Fail(outcome, CancelledText, "cancelled while preparing the patch");
                    }
                    Staged s = new Staged();
                    s.RelativePath = order[i];
                    s.Target = Resolve(root, order[i]);
                    s.Work = s.Target + WorkSuffix;
                    if (!File.Exists(s.Target))
                    {
                        Discard(staged);
                        return Fail(outcome, MissingFileText, "game file is missing: " + order[i]);
                    }
                    PatchFileRow row = patch.FileRow(order[i]);
                    if (row != null)
                    {
                        // Each file is entirely old or entirely new (it is only ever swapped whole).
                        string now = Hashing.Sha1HexOfFile(s.Target);
                        if (Hashing.SameHex(now, row.NewSha1) && !Hashing.SameHex(row.OldSha1, row.NewSha1))
                        {
                            outcome.OpsAlreadyApplied += byFile[order[i]].Count;
                            if (progress != null) progress((i + 1) * 80 / order.Count);
                            continue;
                        }
                        bool sizeOk = row.Size < 0 || new FileInfo(s.Target).Length == row.Size;
                        if (!sizeOk || !Hashing.SameHex(now, row.OldSha1))
                        {
                            Discard(staged);
                            return Fail(outcome, WrongDiscText, order[i] + " has SHA-1 " + now + ", expected " + row.OldSha1);
                        }
                    }
                    File.Copy(s.Target, s.Work, true);
                    File.SetAttributes(s.Work, FileAttributes.Normal);
                    staged.Add(s);

                    string refusal = null;
                    using (FileStream fs = new FileStream(s.Work, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        List<PatchOp> ops = byFile[order[i]];
                        for (int k = 0; k < ops.Count && refusal == null; k++)
                        {
                            refusal = StageOp(fs, ops[k], s, outcome);
                        }
                        fs.Flush(true);
                    }
                    if (refusal != null)
                    {
                        Discard(staged);
                        return Fail(outcome, WrongDiscText, order[i] + ": " + refusal);
                    }
                    if (row != null)
                    {
                        string made = Hashing.Sha1HexOfFile(s.Work);
                        if (!Hashing.SameHex(made, row.NewSha1))
                        {
                            // The patch does not produce what it says it does: a damaged patch file.
                            Discard(staged);
                            return Fail(outcome, ResultWrongText, order[i] + " would come out with SHA-1 " + made + ", expected " + row.NewSha1);
                        }
                    }
                    if (progress != null) progress((i + 1) * 80 / order.Count);
                }

                if (cancel != null && cancel())
                {
                    Discard(staged);
                    outcome.Cancelled = true;
                    return Fail(outcome, CancelledText, "cancelled before the patch was written");
                }

                // Commit: swap each changed file in with one atomic rename.
                committing = true;
                int swapped = 0;
                for (int i = 0; i < staged.Count; i++)
                {
                    Staged s = staged[i];
                    if (!s.Changed)
                    {
                        DeleteQuietly(s.Work);
                        continue;
                    }
                    if (faultHook != null) faultHook(swapped);
                    try
                    {
                        if (File.Exists(s.Target)) File.SetAttributes(s.Target, FileAttributes.Normal);
                    }
                    catch (Exception) { }
                    if (!NativeMethods.MoveFileEx(s.Work, s.Target, NativeMethods.MOVEFILE_REPLACE_EXISTING | NativeMethods.MOVEFILE_WRITE_THROUGH))
                    {
                        int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        Discard(staged);
                        return Fail(outcome, CouldNotWriteText, "could not replace " + s.RelativePath + " (Windows error " + error + ")");
                    }
                    swapped++;
                    outcome.FilesChanged++;
                }
                if (progress != null) progress(90);

                outcome.DolSha1 = Hashing.Sha1HexOfFile(dol);
                if (patch.ResultDolSha1.Length > 0 && !Hashing.SameHex(outcome.DolSha1, patch.ResultDolSha1))
                {
                    return Fail(outcome, ResultWrongText, "patched sys/main.dol has SHA-1 " + outcome.DolSha1 + ", expected " + patch.ResultDolSha1);
                }
                // Read back every listed file (PATCH-FORMAT.md, step 4).
                for (int i = 0; i < patch.Files.Count; i++)
                {
                    PatchFileRow listed = patch.Files[i];
                    string after = Hashing.Sha1HexOfFile(Resolve(root, listed.Path));
                    if (!Hashing.SameHex(after, listed.NewSha1))
                    {
                        return Fail(outcome, ResultWrongText, "patched " + listed.Path + " has SHA-1 " + after + ", expected " + listed.NewSha1);
                    }
                }
                if (progress != null) progress(100);
                outcome.Ok = true;
                return outcome;
            }
            catch (PatchFaultException)
            {
                // A test's fake power cut: leave everything exactly as it is, like a real one would.
                throw;
            }
            catch (Exception e)
            {
                if (!committing) Discard(staged);
                return Fail(outcome, CouldNotWriteText, LogSafe.Error(e));
            }
        }

        /// <summary>Carries out one op on the working copy. Returns null, or why the patch must be refused.</summary>
        private static string StageOp(FileStream fs, PatchOp op, Staged s, PatchOutcome outcome)
        {
            if (op.Kind == PatchOp.Edit)
            {
                int len = op.Blob.Length;
                if (op.Offset + len > fs.Length)
                {
                    return "edit at " + op.Offset + " runs past the end of the file";
                }
                byte[] current = new byte[len];
                fs.Position = op.Offset;
                DolFile.ReadExact(fs, current, len);
                if (Hashing.SameHex(Hashing.Sha1Hex(current), op.OldSha1))
                {
                    if (!Bytes.Same(current, 0, op.Blob, 0, len))
                    {
                        fs.Position = op.Offset;
                        fs.Write(op.Blob, 0, len);
                        s.Changed = true;
                    }
                    outcome.OpsApplied++;
                    return null;
                }
                if (Bytes.Same(current, 0, op.Blob, 0, len))
                {
                    outcome.OpsAlreadyApplied++;
                    return null;
                }
                return "the bytes at " + op.Offset + " are not the ones this patch replaces";
            }

            try
            {
                DolFile.AddResult r = DolFile.AddTextSection(fs, op.Address, op.Blob);
                if (r == DolFile.AddResult.Added)
                {
                    s.Changed = true;
                    outcome.OpsApplied++;
                }
                else
                {
                    outcome.OpsAlreadyApplied++;
                }
                return null;
            }
            catch (InvalidDataException e)
            {
                return e.Message;
            }
        }

        private static string Resolve(string root, string relative)
        {
            try
            {
                string full = PathLayout.Full(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!PathLayout.IsInside(root, full) || PathLayout.SamePath(root, full)) return null;
                return full;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Discard(List<Staged> staged)
        {
            for (int i = 0; i < staged.Count; i++) DeleteQuietly(staged[i].Work);
        }

        private static void DeleteQuietly(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch (Exception) { }
        }

        private static PatchOutcome Fail(PatchOutcome outcome, string playerText, string detail)
        {
            outcome.Ok = false;
            outcome.Problem = playerText;
            outcome.Detail = detail;
            return outcome;
        }
    }

    /// <summary>Thrown only by tests, from the fault hook, to stand in for a crash in the middle of an apply.</summary>
    internal sealed class PatchFaultException : Exception
    {
        public PatchFaultException() : base("simulated crash") { }
    }
}
