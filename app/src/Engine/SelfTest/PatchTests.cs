using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Ddo.Engine.SelfTest
{
    /// <summary>The patch file reader and the patch applier, on made-up game files.</summary>
    internal static class PatchTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("patch.manifest_is_read", ManifestRead);
            t.Add("patch.manifest_problems_are_refused", ManifestRefusals);
            t.Add("patch.file_is_found_and_loaded", FileLoad);
            t.Add("patch.apply_changes_exactly_the_named_bytes", ApplyBasic);
            t.Add("patch.apply_twice_changes_nothing_more", ApplyTwice);
            t.Add("patch.wrong_old_bytes_refused_nothing_changed", WrongHashRefused);
            t.Add("patch.wrong_program_file_refused", WrongDolRefused);
            t.Add("patch.wrong_disc_header_refused", WrongBootRefused);
            t.Add("patch.missing_game_file_refused", MissingFileRefused);
            t.Add("patch.interrupted_apply_can_be_finished", InterruptedResumes);
            t.Add("patch.stale_work_files_are_not_trusted", StaleWorkFiles);
            t.Add("patch.cancel_changes_nothing", CancelChangesNothing);
            t.Add("patch.wrong_result_is_reported", WrongResultReported);
            t.Add("patch.add_code_section", AddCodeSection);
            t.Add("patch.add_code_section_refusals", AddCodeRefusals);
            t.Add("patch.add_code_through_a_patch", AddCodeThroughPatch);
        }

        private static Scratch.PatchBuilder SimpleBuilder()
        {
            Scratch.PatchBuilder b = new Scratch.PatchBuilder();
            b.Edit("sys/main.dol", 0x180, Scratch.Pattern(8, 1), Scratch.Pattern(8, 2));
            return b;
        }

        private static void ExpectRefusal(string json, Dictionary<string, byte[]> blobs, string playerText, string what)
        {
            try
            {
                PatchPackage.ParseManifest(json, delegate(string name)
                {
                    byte[] bytes;
                    if (!blobs.TryGetValue(name, out bytes)) throw new PatchPackage.PatchFormatException(PatchPackage.DamagedText, "no blob " + name);
                    return bytes;
                });
            }
            catch (PatchPackage.PatchFormatException e)
            {
                Check.Equal(playerText, e.Message, what);
                Check.True(!string.IsNullOrEmpty(e.Detail), what + ": has a detail for the log");
                return;
            }
            Check.Fail(what + ": the manifest was accepted");
        }

        private static void ManifestRead()
        {
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(11, "1.2.3", true, 0);
            PatchPackage p = sp.Builder.Build();
            Check.Equal("1.2.3", p.Version, "version");
            Check.Equal(1, p.Format, "format");
            Check.Equal("GM4E01", p.BaseGame, "game");
            Check.Equal(0, p.BaseRev, "revision");
            Check.Equal(Hashing.Sha1Hex(sp.Stock[Scratch.SyntheticPatch.DolPath]), p.BaseDolSha1, "base hash");
            Check.Equal(sp.ResultDolSha1, p.ResultDolSha1, "result hash");
            Check.Equal(4, p.Ops.Count, "ops");
            Check.Equal(3, p.Files.Count, "file rows");
            Check.Equal("edit", p.Ops[0].Kind, "kind");
            Check.Equal("sys/main.dol", p.Ops[0].Path, "path");
            Check.Equal(0x180L, p.Ops[0].Offset, "offset");
            Check.Equal(64, p.Ops[0].Blob.Length, "blob");
            Check.NotNull(p.FileRow("SYS/MAIN.DOL"), "file rows are found without regard to case");
            Check.Equal(5000L, p.FileRow(Scratch.SyntheticPatch.ArcPath).Size, "row size");

            // Without "format", "files" and "result" (DESIGN 4.7 as first written) it still reads.
            Scratch.PatchBuilder b = SimpleBuilder();
            PatchPackage plain = b.Build();
            Check.Equal(1, plain.Format, "a missing format counts as 1");
            Check.Equal(0, plain.Files.Count, "no rows");
            Check.Equal("", plain.ResultDolSha1, "no result hash");

            // Unknown keys are ignored; two ops may share one blob; an address may be text or a number.
            string json = "{\"format\":1,\"name\":\"onlinerace\",\"patch\":\"1.0.0\",\"extra\":{\"x\":1},\"base\":{\"game\":\"GM4E01\",\"rev\":0},"
                + "\"ops\":[{\"op\":\"edit\",\"path\":\"files/a.arc\",\"offset\":16,\"len\":4,\"old_sha1\":\"" + Hashing.Sha1Hex(new byte[4]) + "\",\"blob\":\"blobs/x\",\"note\":\"words\"},"
                + "{\"op\":\"edit\",\"path\":\"files/b.arc\",\"offset\":32,\"len\":4,\"old_sha1\":\"" + Hashing.Sha1Hex(new byte[4]) + "\",\"blob\":\"blobs/x\"},"
                + "{\"op\":\"dol_add_text\",\"path\":\"sys/main.dol\",\"address\":\"0x803E2300\",\"blob\":\"blobs/x\"}]}";
            Dictionary<string, byte[]> blobs = new Dictionary<string, byte[]>();
            blobs["blobs/x"] = new byte[] { 1, 2, 3, 4 };
            PatchPackage shared = PatchPackage.ParseManifest(json, delegate(string name) { return blobs[name]; });
            Check.Equal(3, shared.Ops.Count, "ops with a shared blob");
            Check.Equal(0x803E2300u, shared.Ops[2].Address, "address from text");

            Check.Equal(1, Math.Sign(PatchPackage.CompareVersions("1.10.0", "1.9.3")), "1.10.0 is above 1.9.3");
            Check.Equal(0, PatchPackage.CompareVersions("1.0", "1.0.0"), "1.0 equals 1.0.0");
            Check.Equal(-1, Math.Sign(PatchPackage.CompareVersions("1.0.0", "2")), "1.0.0 is below 2");
        }

        private static void ManifestRefusals()
        {
            Dictionary<string, byte[]> blobs = new Dictionary<string, byte[]>();
            blobs["blobs/x"] = new byte[] { 1, 2, 3, 4 };
            string sha = Hashing.Sha1Hex(new byte[4]);
            string head = "{\"patch\":\"1.0.0\",\"base\":{\"game\":\"GM4E01\",\"rev\":0},\"ops\":[";
            string goodOp = "{\"op\":\"edit\",\"path\":\"files/a.arc\",\"offset\":16,\"len\":4,\"old_sha1\":\"" + sha + "\",\"blob\":\"blobs/x\"}";

            ExpectRefusal("not json", blobs, PatchPackage.DamagedText, "not JSON");
            ExpectRefusal("{\"ops\":[" + goodOp + "]}", blobs, PatchPackage.DamagedText, "no version");
            ExpectRefusal("{\"patch\":\"1.0.0\"}", blobs, PatchPackage.DamagedText, "no ops");
            ExpectRefusal("{\"patch\":\"1 0\",\"ops\":[]}", blobs, PatchPackage.DamagedText, "odd version text");
            ExpectRefusal("{\"format\":2,\"patch\":\"1.0.0\",\"ops\":[" + goodOp + "]}", blobs, PatchPackage.TooNewText, "newer format");
            ExpectRefusal("{\"format\":\"one\",\"patch\":\"1.0.0\",\"ops\":[" + goodOp + "]}", blobs, PatchPackage.DamagedText, "format is not a number");
            ExpectRefusal("{\"patch\":\"1.0.0\",\"base\":{\"game\":\"GM4P01\",\"rev\":0},\"ops\":[" + goodOp + "]}", blobs, PatchPackage.DamagedText, "another game");
            ExpectRefusal("{\"patch\":\"1.0.0\",\"base\":{\"game\":\"GM4E01\",\"rev\":1},\"ops\":[" + goodOp + "]}", blobs, PatchPackage.DamagedText, "another revision");
            ExpectRefusal(head + "{\"op\":\"run_program\",\"path\":\"files/a.arc\",\"blob\":\"blobs/x\"}]}", blobs, PatchPackage.TooNewText, "unknown kind of op");
            ExpectRefusal(head + goodOp.Replace("files/a.arc", "../outside.bin") + "]}", blobs, PatchPackage.DamagedText, "path with ..");
            ExpectRefusal(head + goodOp.Replace("files/a.arc", "files/../../outside.bin") + "]}", blobs, PatchPackage.DamagedText, "path with .. inside");
            ExpectRefusal(head + goodOp.Replace("files/a.arc", "C:/Windows/x.bin") + "]}", blobs, PatchPackage.DamagedText, "drive path");
            ExpectRefusal(head + goodOp.Replace("files/a.arc", "/files/a.arc") + "]}", blobs, PatchPackage.DamagedText, "rooted path");
            ExpectRefusal(head + goodOp.Replace("files/a.arc", "elsewhere/a.arc") + "]}", blobs, PatchPackage.DamagedText, "outside sys/ and files/");
            ExpectRefusal(head + goodOp.Replace("\"len\":4", "\"len\":5") + "]}", blobs, PatchPackage.DamagedText, "len differs from the blob");
            ExpectRefusal(head + goodOp.Replace(sha, "1234") + "]}", blobs, PatchPackage.DamagedText, "old_sha1 is not a hash");
            ExpectRefusal(head + goodOp.Replace("\"offset\":16", "\"offset\":-1") + "]}", blobs, PatchPackage.DamagedText, "negative offset");
            ExpectRefusal(head + goodOp.Replace("blobs/x", "blobs/missing") + "]}", blobs, PatchPackage.DamagedText, "missing blob");
            ExpectRefusal(head + goodOp.Replace("blobs/x", "manifest.json") + "]}", blobs, PatchPackage.DamagedText, "blob outside blobs/");
            ExpectRefusal(head + goodOp.Replace("blobs/x", "blobs/../x") + "]}", blobs, PatchPackage.DamagedText, "blob path with a folder");
            ExpectRefusal(head + goodOp + "," + goodOp.Replace("\"offset\":16", "\"offset\":18") + "]}", blobs, PatchPackage.DamagedText, "overlapping edits");
            ExpectRefusal(head + goodOp.Replace("\"blob\"", "\"new_sha1\":\"" + sha + "\",\"blob\"") + "]}", blobs, PatchPackage.DamagedText, "blob does not match its new_sha1");
            ExpectRefusal(head + goodOp + "],\"files\":[{\"path\":\"files/other.arc\",\"size\":4,\"old_sha1\":\"" + sha + "\",\"new_sha1\":\"" + sha + "\"}]}",
                blobs, PatchPackage.DamagedText, "an op's file is not in the files list");
            ExpectRefusal(head + goodOp + "],\"files\":[{\"path\":\"files/a.arc\",\"size\":4,\"old_sha1\":\"zz\",\"new_sha1\":\"" + sha + "\"}]}",
                blobs, PatchPackage.DamagedText, "files row without a hash");
            ExpectRefusal("{\"patch\":\"1.0.0\",\"base\":{\"game\":\"GM4E01\",\"rev\":0,\"dol_sha1\":\"" + sha + "\"},\"ops\":[" + goodOp + "],\"files\":["
                + "{\"path\":\"files/a.arc\",\"size\":4,\"old_sha1\":\"" + sha + "\",\"new_sha1\":\"" + sha + "\"},"
                + "{\"path\":\"sys/main.dol\",\"size\":4,\"old_sha1\":\"" + Hashing.Sha1Hex(new byte[5]) + "\",\"new_sha1\":\"" + sha + "\"}]}",
                blobs, PatchPackage.DamagedText, "main.dol row disagrees with base.dol_sha1");
            ExpectRefusal(head + "{\"op\":\"dol_add_text\",\"path\":\"sys/main.dol\",\"address\":\"somewhere\",\"blob\":\"blobs/x\"}]}", blobs, PatchPackage.DamagedText, "address is not a number");
        }

        private static void FileLoad()
        {
            string exeDir = Scratch.NewDir("app");
            Check.IsNull(PatchPackage.FindFile(exeDir), "no patch folder");
            Directory.CreateDirectory(Path.Combine(exeDir, "patch"));
            Check.IsNull(PatchPackage.FindFile(exeDir), "empty patch folder");

            Scratch.SyntheticPatch old = new Scratch.SyntheticPatch(3, "1.9.0", true, 0);
            Scratch.SyntheticPatch newer = new Scratch.SyntheticPatch(3, "1.10.0", true, 1);
            old.Builder.WriteFile(exeDir);
            string newerFile = newer.Builder.WriteFile(exeDir);
            File.WriteAllText(Path.Combine(Path.Combine(exeDir, "patch"), "readme.txt"), "not a patch");
            Check.Equal(newerFile, PatchPackage.FindFile(exeDir), "the highest version is the one used");

            PatchPackage p = PatchPackage.Load(newerFile);
            Check.Equal("1.10.0", p.Version, "version from the zip");
            Check.Equal(4, p.Ops.Count, "ops from the zip");
            Check.Equal(newerFile, p.SourcePath, "source path");
            Check.BytesEqual(Scratch.Pattern(64, 3 + 100 + 1), p.Ops[0].Blob, "blob bytes from the zip");

            // The patch builder's other name for the same file is accepted; on equal versions the agreed name wins.
            string alt = Scratch.NewDir("app");
            Directory.CreateDirectory(Path.Combine(alt, "patch"));
            string altFile = Path.Combine(Path.Combine(alt, "patch"), "onlinerace-1.10.0.ddopatch");
            File.Copy(newerFile, altFile);
            Check.Equal(altFile, PatchPackage.FindFile(alt), "the .ddopatch name is found");
            Check.Equal("1.10.0", PatchPackage.Load(altFile).Version, "and loads the same");
            string agreed = Path.Combine(Path.Combine(alt, "patch"), "onlinerace-1.10.0.mkddpatch");
            File.Copy(newerFile, agreed);
            Check.Equal(agreed, PatchPackage.FindFile(alt), "with both names present the agreed one is used");

            string junk = Path.Combine(Path.Combine(exeDir, "patch"), "onlinerace-9.0.0.mkddpatch");
            File.WriteAllText(junk, "this is not a zip file");
            try
            {
                PatchPackage.Load(junk);
                Check.Fail("a damaged patch file was accepted");
            }
            catch (PatchPackage.PatchFormatException e)
            {
                Check.Equal(PatchPackage.DamagedText, e.Message, "damaged file text");
            }
            try
            {
                PatchPackage.Load(Path.Combine(exeDir, "nothing.mkddpatch"));
                Check.Fail("a missing patch file was accepted");
            }
            catch (PatchPackage.PatchFormatException e)
            {
                Check.Equal("The online patch file is missing. Unzip the whole Double Dash Online folder again.", e.Message, "missing file text");
            }
        }

        // ---- applying ---------------------------------------------------------------------------

        private static void ApplyBasic()
        {
            for (int mode = 0; mode < 2; mode++)
            {
                bool rows = mode == 1;
                string root = Scratch.NewDir("game");
                Scratch.MakeGameTree(root, 21);
                Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(21, "1.0.0", rows, 0);
                byte[] untouched = File.ReadAllBytes(Path.Combine(Path.Combine(root, "sys"), "fst.bin"));
                List<int> progress = new List<int>();

                PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), delegate(int pct) { progress.Add(pct); }, null, null);
                Check.True(o.Ok, "applied (rows " + rows + "): " + o.Detail);
                Check.Equal(4, o.OpsApplied, "ops applied");
                Check.Equal(0, o.OpsAlreadyApplied, "ops already there");
                Check.Equal(3, o.FilesChanged, "files changed");
                Check.Equal(sp.ResultDolSha1, o.DolSha1, "hash of the patched program file");
                sp.CheckPatched(root, "after apply");
                Check.BytesEqual(untouched, File.ReadAllBytes(Path.Combine(Path.Combine(root, "sys"), "fst.bin")), "a file the patch does not name");
                Check.Equal(0, Scratch.CountWorkFiles(root), "no work files left");
                Check.Equal(100, progress[progress.Count - 1], "progress ends at 100");
                for (int i = 1; i < progress.Count; i++) Check.True(progress[i] >= progress[i - 1], "progress never goes back");
            }
        }

        private static void ApplyTwice()
        {
            for (int mode = 0; mode < 2; mode++)
            {
                string root = Scratch.NewDir("game");
                Scratch.MakeGameTree(root, 22);
                Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(22, "1.0.0", mode == 1, 0);
                PatchPackage patch = sp.Builder.Build();
                Check.True(PatchApplier.Apply(root, patch, null, null, null).Ok, "first apply");
                string before = Scratch.Snapshot(root);

                PatchOutcome again = PatchApplier.Apply(root, patch, null, null, null);
                Check.True(again.Ok, "second apply: " + again.Detail);
                Check.Equal(0, again.OpsApplied, "nothing applied the second time");
                Check.Equal(4, again.OpsAlreadyApplied, "all four seen as done");
                Check.Equal(0, again.FilesChanged, "no file rewritten");
                Check.Equal(sp.ResultDolSha1, again.DolSha1, "hash reported again");
                Check.Equal(before, Scratch.Snapshot(root), "not one file touched (sizes, times, hashes)");
            }
        }

        private static void WrongHashRefused()
        {
            for (int mode = 0; mode < 2; mode++)
            {
                string root = Scratch.NewDir("game");
                Scratch.MakeGameTree(root, 23);
                Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(23, "1.0.0", mode == 1, 0);
                // One byte inside the range the LAST op replaces is different: someone else's edit.
                string other = Scratch.SyntheticPatch.FileOf(root, Scratch.SyntheticPatch.OtherPath);
                byte[] bytes = File.ReadAllBytes(other);
                bytes[5] ^= 0x40;
                File.WriteAllBytes(other, bytes);
                string before = Scratch.Snapshot(root);

                PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
                Check.False(o.Ok, "refused");
                Check.False(o.Cancelled, "not a cancel");
                Check.Equal(PatchApplier.WrongDiscText, o.Problem, "player text");
                Check.Contains(o.Detail, "files/other.bin", "the log names the file");
                Check.Equal(before, Scratch.Snapshot(root), "nothing changed - not even the files whose own checks passed");
                Check.Equal(0, Scratch.CountWorkFiles(root), "no work files left");
            }

            // A byte outside every range: the per-range check alone cannot see it, the whole-file hash can.
            string root2 = Scratch.NewDir("game");
            Scratch.MakeGameTree(root2, 23);
            Scratch.SyntheticPatch withRows = new Scratch.SyntheticPatch(23, "1.0.0", true, 0);
            string arc = Scratch.SyntheticPatch.FileOf(root2, Scratch.SyntheticPatch.ArcPath);
            byte[] arcBytes = File.ReadAllBytes(arc);
            arcBytes[4000] ^= 1;
            File.WriteAllBytes(arc, arcBytes);
            string before2 = Scratch.Snapshot(root2);
            PatchOutcome o2 = PatchApplier.Apply(root2, withRows.Builder.Build(), null, null, null);
            Check.False(o2.Ok, "a modified file is refused when the patch lists whole-file hashes");
            Check.Equal(PatchApplier.WrongDiscText, o2.Problem, "player text");
            Check.Equal(before2, Scratch.Snapshot(root2), "nothing changed");
        }

        private static void WrongDolRefused()
        {
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 24);
            // The patch was made for another program file (seed 25), though this op's own range matches nothing either.
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(25, "1.0.0", false, 0);
            string before = Scratch.Snapshot(root);
            PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
            Check.False(o.Ok, "refused");
            Check.Equal(PatchApplier.WrongDiscText, o.Problem, "player text");
            Check.Contains(o.Detail, "sys/main.dol", "the log names the program file");
            Check.Equal(before, Scratch.Snapshot(root), "nothing changed");
        }

        private static void WrongBootRefused()
        {
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 26);
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(26, "1.0.0", true, 0);
            string boot = Path.Combine(Path.Combine(root, "sys"), "boot.bin");
            byte[] b = File.ReadAllBytes(boot);
            b[3] = (byte)'P';
            File.WriteAllBytes(boot, b);
            string before = Scratch.Snapshot(root);
            PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
            Check.False(o.Ok, "a European disc header is refused");
            Check.Equal(PatchApplier.WrongDiscText, o.Problem, "player text");
            Check.Equal(before, Scratch.Snapshot(root), "nothing changed");

            b[3] = (byte)'E';
            b[7] = 1;
            File.WriteAllBytes(boot, b);
            Check.False(PatchApplier.Apply(root, sp.Builder.Build(), null, null, null).Ok, "revision 1 is refused");

            File.Delete(boot);
            PatchOutcome missing = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
            Check.Equal(PatchApplier.MissingFileText, missing.Problem, "no disc header at all");
        }

        private static void MissingFileRefused()
        {
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 27);
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(27, "1.0.0", false, 0);
            File.Delete(Scratch.SyntheticPatch.FileOf(root, Scratch.SyntheticPatch.ArcPath));
            string before = Scratch.Snapshot(root);
            PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
            Check.False(o.Ok, "refused");
            Check.Equal(PatchApplier.MissingFileText, o.Problem, "player text");
            Check.Equal(before, Scratch.Snapshot(root), "nothing changed");
            Check.Equal(0, Scratch.CountWorkFiles(root), "no work files left");

            string empty = Scratch.NewDir("game");
            PatchOutcome none = PatchApplier.Apply(empty, sp.Builder.Build(), null, null, null);
            Check.Equal(PatchApplier.MissingFileText, none.Problem, "an empty folder");
        }

        private static void InterruptedResumes()
        {
            for (int mode = 0; mode < 2; mode++)
            {
                for (int dieAfter = 0; dieAfter < 3; dieAfter++)
                {
                    string what = "(rows " + (mode == 1) + ", stopped after " + dieAfter + " files)";
                    string root = Scratch.NewDir("game");
                    Scratch.MakeGameTree(root, 28);
                    Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(28, "1.0.0", mode == 1, 0);
                    PatchPackage patch = sp.Builder.Build();
                    int stopAt = dieAfter;

                    // The "power cut": the app dies after some files were swapped in and before the next.
                    bool died = false;
                    try
                    {
                        PatchApplier.Apply(root, patch, null, null, delegate(int swapped)
                        {
                            if (swapped == stopAt) throw new PatchFaultException();
                        });
                    }
                    catch (PatchFaultException)
                    {
                        died = true;
                    }
                    Check.True(died, "the apply was cut short " + what);

                    // Every file is whole: exactly the old bytes or exactly the new bytes.
                    int newFiles = 0;
                    foreach (KeyValuePair<string, byte[]> pair in sp.Expected)
                    {
                        byte[] now = File.ReadAllBytes(Scratch.SyntheticPatch.FileOf(root, pair.Key));
                        bool isNew = Bytes.Same(now, 0, pair.Value, 0, pair.Value.Length) && now.Length == pair.Value.Length;
                        bool isOld = Bytes.Same(now, 0, sp.Stock[pair.Key], 0, now.Length) && now.Length == sp.Stock[pair.Key].Length;
                        Check.True(isNew || isOld, pair.Key + " is neither old nor new " + what);
                        if (isNew) newFiles++;
                    }
                    Check.Equal(dieAfter, newFiles, "files already swapped in " + what);
                    Check.True(Scratch.CountWorkFiles(root) > 0, "a real crash leaves work files behind " + what);

                    // Running it again finishes the job.
                    PatchOutcome o = PatchApplier.Apply(root, patch, null, null, null);
                    Check.True(o.Ok, "second run finished " + what + ": " + o.Detail);
                    Check.Equal(4, o.OpsApplied + o.OpsAlreadyApplied, "every op accounted for " + what);
                    Check.Equal(3 - dieAfter, o.FilesChanged, "only the remaining files were written " + what);
                    Check.Equal(sp.ResultDolSha1, o.DolSha1, "final hash " + what);
                    sp.CheckPatched(root, "after the second run " + what);
                    Check.Equal(0, Scratch.CountWorkFiles(root), "work files cleaned up " + what);
                }
            }
        }

        private static void StaleWorkFiles()
        {
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 29);
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(29, "1.0.0", false, 0);
            // A half-written work file from some earlier, dead run - with wrong contents.
            string stale = Scratch.SyntheticPatch.FileOf(root, Scratch.SyntheticPatch.DolPath) + PatchApplier.WorkSuffix;
            File.WriteAllText(stale, "half written rubbish");
            File.SetAttributes(stale, FileAttributes.ReadOnly);
            PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
            Check.True(o.Ok, "applied: " + o.Detail);
            sp.CheckPatched(root, "the stale work file was not used");
            Check.Equal(0, Scratch.CountWorkFiles(root), "and it is gone");
        }

        private static void CancelChangesNothing()
        {
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 30);
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(30, "1.0.0", true, 0);
            string before = Scratch.Snapshot(root);
            int asked = 0;
            // Cancel arrives after two files were prepared, before anything is swapped in.
            PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, delegate() { asked++; return asked > 2; }, null);
            Check.False(o.Ok, "not ok");
            Check.True(o.Cancelled, "cancelled");
            Check.Equal(before, Scratch.Snapshot(root), "nothing changed");
            Check.Equal(0, Scratch.CountWorkFiles(root), "no work files left");

            // Cancel at the very last moment before writing.
            asked = 0;
            PatchOutcome late = PatchApplier.Apply(root, sp.Builder.Build(), null, delegate() { asked++; return asked > 3; }, null);
            Check.True(late.Cancelled, "cancelled late");
            Check.Equal(before, Scratch.Snapshot(root), "still nothing changed");
            sp.CheckStock(root, "stock bytes");
        }

        private static void WrongResultReported()
        {
            // The manifest promises a program file the ops do not produce: a damaged patch file.
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 31);
            Scratch.SyntheticPatch sp = new Scratch.SyntheticPatch(31, "1.0.0", false, 0);
            sp.Builder.ResultDolSha1 = Hashing.Sha1Hex(new byte[] { 9, 9, 9 });
            PatchOutcome o = PatchApplier.Apply(root, sp.Builder.Build(), null, null, null);
            Check.False(o.Ok, "not ok");
            Check.Equal(PatchApplier.ResultWrongText, o.Problem, "player text");

            // With whole-file hashes in the manifest the same mistake is caught before anything is written.
            string root2 = Scratch.NewDir("game");
            Scratch.MakeGameTree(root2, 31);
            Scratch.SyntheticPatch rows = new Scratch.SyntheticPatch(31, "1.0.0", false, 0);
            rows.Builder.FileRow(Scratch.SyntheticPatch.DolPath, rows.Stock[Scratch.SyntheticPatch.DolPath], rows.Expected[Scratch.SyntheticPatch.DolPath]);
            rows.Builder.FileRow(Scratch.SyntheticPatch.ArcPath, rows.Stock[Scratch.SyntheticPatch.ArcPath], new byte[] { 1, 2, 3 });
            rows.Builder.FileRow(Scratch.SyntheticPatch.OtherPath, rows.Stock[Scratch.SyntheticPatch.OtherPath], rows.Expected[Scratch.SyntheticPatch.OtherPath]);
            string before = Scratch.Snapshot(root2);
            PatchOutcome o2 = PatchApplier.Apply(root2, rows.Builder.Build(), null, null, null);
            Check.False(o2.Ok, "not ok");
            Check.Equal(PatchApplier.ResultWrongText, o2.Problem, "player text");
            Check.Equal(before, Scratch.Snapshot(root2), "nothing changed");
            Check.Equal(0, Scratch.CountWorkFiles(root2), "no work files left");
        }

        // ---- new code section -------------------------------------------------------------------

        private static void AddCodeSection()
        {
            byte[] dol = Scratch.MakeDol(40);
            byte[] code = Scratch.Pattern(100, 41);
            using (MemoryStream ms = new MemoryStream())
            {
                ms.Write(dol, 0, dol.Length);
                DolFile.AddResult r = DolFile.AddTextSection(ms, 0x80006000u, code);
                Check.Equal(DolFile.AddResult.Added, r, "added");
                byte[] made = ms.ToArray();
                Check.Equal(dol.Length + 128, made.Length, "code is appended, padded to 32 bytes");
                Check.Equal((uint)dol.Length, Bytes.ReadU32(made, 0x04), "second code section: file offset");
                Check.Equal(0x80006000u, Bytes.ReadU32(made, 0x48 + 4), "second code section: address");
                Check.Equal(128u, Bytes.ReadU32(made, 0x90 + 4), "second code section: size");
                Check.BytesEqual(code, Scratch.Slice(made, dol.Length, 100), "the code itself");
                for (int i = 100; i < 128; i++) Check.Equal((byte)0, made[dol.Length + i], "padding is zero");
                // Nothing else in the header moved.
                Check.Equal(0x100u, Bytes.ReadU32(made, 0x00), "first code section untouched");
                Check.Equal(0x80003100u, Bytes.ReadU32(made, 0xE0), "entry point untouched");
                Check.Equal(0x80005000u, Bytes.ReadU32(made, 0xD8), "BSS untouched");
                Check.BytesEqual(Scratch.Slice(dol, 0x100, 0x300), Scratch.Slice(made, 0x100, 0x300), "existing sections untouched");

                // Doing it again is recognised, not repeated.
                Check.Equal(DolFile.AddResult.AlreadyThere, DolFile.AddTextSection(ms, 0x80006000u, code), "second time");
                Check.Equal(made.Length, (int)ms.Length, "file did not grow again");
            }
        }

        private static void ExpectAddRefused(byte[] dol, uint address, byte[] code, string what)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                ms.Write(dol, 0, dol.Length);
                try
                {
                    DolFile.AddTextSection(ms, address, code);
                }
                catch (InvalidDataException)
                {
                    Check.BytesEqual(dol, ms.ToArray(), what + ": the file is unchanged");
                    return;
                }
                Check.Fail(what + ": was accepted");
            }
        }

        private static void AddCodeRefusals()
        {
            byte[] dol = Scratch.MakeDol(42);
            byte[] code = Scratch.Pattern(64, 43);
            ExpectAddRefused(dol, 0x80006002u, code, "address not a multiple of 4");
            ExpectAddRefused(dol, 0x00006000u, code, "address outside memory");
            ExpectAddRefused(dol, 0x817FFFF0u, code, "runs past the end of memory");
            ExpectAddRefused(dol, 0x80003200u, code, "inside existing code");
            ExpectAddRefused(dol, 0x800030E0u + 0x20, Scratch.Pattern(64, 1), "starts at existing code");
            ExpectAddRefused(dol, 0x80003FE0u, code, "runs into existing data");
            ExpectAddRefused(dol, 0x80005100u, code, "inside the game's working memory");
            ExpectAddRefused(dol, 0x80006000u, new byte[0], "no code");
            ExpectAddRefused(new byte[0x80], 0x80006000u, code, "file too short");

            // All seven code sections in use.
            byte[] full = (byte[])dol.Clone();
            for (int i = 1; i < 7; i++)
            {
                Bytes.WriteU32(full, i * 4, 0x100);
                Bytes.WriteU32(full, 0x48 + i * 4, 0x80100000u + (uint)i * 0x1000);
                Bytes.WriteU32(full, 0x90 + i * 4, 0x20);
            }
            ExpectAddRefused(full, 0x80006000u, code, "no unused code section");
        }

        private static void AddCodeThroughPatch()
        {
            string root = Scratch.NewDir("game");
            Scratch.MakeGameTree(root, 44);
            byte[] stock = Scratch.MakeDol(44);
            byte[] code = Scratch.Pattern(0x60, 45);
            byte[] hook = Scratch.Pattern(4, 46);

            Scratch.PatchBuilder b = new Scratch.PatchBuilder();
            b.BaseDolSha1 = Hashing.Sha1Hex(stock);
            b.Edit("sys/main.dol", 0x140, Scratch.Slice(stock, 0x140, 4), hook);
            b.AddText("sys/main.dol", "0x80006000", code);
            // What the result must be: the hook, then the appended section.
            byte[] expected;
            using (MemoryStream ms = new MemoryStream())
            {
                ms.Write(stock, 0, stock.Length);
                ms.Position = 0x140;
                ms.Write(hook, 0, 4);
                DolFile.AddTextSection(ms, 0x80006000u, code);
                expected = ms.ToArray();
            }
            b.ResultDolSha1 = Hashing.Sha1Hex(expected);
            PatchPackage patch = b.Build();

            PatchOutcome o = PatchApplier.Apply(root, patch, null, null, null);
            Check.True(o.Ok, "applied: " + o.Detail);
            Check.Equal(2, o.OpsApplied, "both ops applied");
            Check.BytesEqual(expected, File.ReadAllBytes(Path.Combine(Path.Combine(root, "sys"), "main.dol")), "patched program file");

            PatchOutcome again = PatchApplier.Apply(root, patch, null, null, null);
            Check.True(again.Ok, "second apply: " + again.Detail);
            Check.Equal(2, again.OpsAlreadyApplied, "both seen as done");
            Check.BytesEqual(expected, File.ReadAllBytes(Path.Combine(Path.Combine(root, "sys"), "main.dol")), "unchanged by the second apply");

            // An edit may not reach into the header that the added section rewrites.
            Scratch.PatchBuilder bad = new Scratch.PatchBuilder();
            bad.Edit("sys/main.dol", 0x04, Scratch.Slice(stock, 0x04, 4), hook);
            bad.AddText("sys/main.dol", "0x80006000", code);
            try
            {
                bad.Build();
                Check.Fail("an edit of the program header was accepted next to an added section");
            }
            catch (PatchPackage.PatchFormatException e)
            {
                Check.Equal(PatchPackage.DamagedText, e.Message, "refused as damaged");
            }
        }
    }
}
