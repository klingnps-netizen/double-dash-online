using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using Microsoft.CSharp;

namespace Ddo.Engine.SelfTest
{
    /// <summary>
    /// Scratch space and stand-in programs for the self-tests. Nothing here touches the real
    /// %APPDATA%, the real Dolphin or the real disc: the "Dolphin" and "DolphinTool" used are tiny
    /// programs compiled on the spot (with the C# compiler that ships with Windows) that record how
    /// they were started.
    /// </summary>
    internal static class Scratch
    {
        private static readonly object gate = new object();
        private static string root;
        private static int counter;
        private static string fakeDolphinExe;
        private static string fakeToolExe;

        public static string Root
        {
            get
            {
                lock (gate)
                {
                    if (root == null)
                    {
                        root = Path.Combine(Path.GetTempPath(), "ddo-engine-selftest-" + Process.GetCurrentProcess().Id);
                        PathLayout.DeleteTree(root);
                        Directory.CreateDirectory(root);
                    }
                    return root;
                }
            }
        }

        /// <summary>A fresh, empty folder. The name has a space in it on purpose.</summary>
        public static string NewDir(string label)
        {
            string dir;
            lock (gate)
            {
                counter++;
                dir = Path.Combine(Root, label + " " + counter);
            }
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static void CleanUp()
        {
            lock (gate)
            {
                if (root != null) PathLayout.DeleteTree(root);
            }
        }

        public static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                if (condition()) return true;
                Thread.Sleep(20);
            }
            return condition();
        }

        // ---- the stand-in programs --------------------------------------------------------------

        public static string FakeDolphinExe
        {
            get
            {
                lock (gate)
                {
                    if (fakeDolphinExe == null)
                    {
                        string dir = Path.Combine(Root, "fake-programs");
                        Directory.CreateDirectory(dir);
                        fakeDolphinExe = Compile(Path.Combine(dir, "FakeDolphin.exe"), FakeDolphinSource, true);
                    }
                    return fakeDolphinExe;
                }
            }
        }

        public static string FakeToolExe
        {
            get
            {
                lock (gate)
                {
                    if (fakeToolExe == null)
                    {
                        string dir = Path.Combine(Root, "fake-programs");
                        Directory.CreateDirectory(dir);
                        fakeToolExe = Compile(Path.Combine(dir, "FakeDolphinTool.exe"), FakeToolSource, false);
                    }
                    return fakeToolExe;
                }
            }
        }

        private static string Compile(string outPath, string source, bool windowed)
        {
            using (CSharpCodeProvider provider = new CSharpCodeProvider())
            {
                CompilerParameters p = new CompilerParameters();
                p.GenerateExecutable = true;
                p.GenerateInMemory = false;
                p.OutputAssembly = outPath;
                p.IncludeDebugInformation = false;
                p.CompilerOptions = (windowed ? "/target:winexe" : "/target:exe") + " /optimize+";
                p.ReferencedAssemblies.Add("System.dll");
                p.ReferencedAssemblies.Add("System.Core.dll");
                if (windowed)
                {
                    p.ReferencedAssemblies.Add("System.Windows.Forms.dll");
                    p.ReferencedAssemblies.Add("System.Drawing.dll");
                }
                CompilerResults r = provider.CompileAssemblyFromSource(p, source);
                if (r.Errors.HasErrors)
                {
                    StringBuilder sb = new StringBuilder("could not compile the stand-in program: ");
                    foreach (CompilerError e in r.Errors) sb.Append(e.ToString()).Append(" | ");
                    throw new InvalidOperationException(sb.ToString());
                }
            }
            if (!File.Exists(outPath)) throw new InvalidOperationException("the stand-in program was not written: " + outPath);
            return outPath;
        }

        /// <summary>
        /// Makes a folder that looks like a Dolphin install: Dolphin.exe (the stand-in, with the
        /// given marker text appended so the fingerprint finds it) and optionally DolphinTool.exe.
        /// </summary>
        public static string MakeDolphinFolder(string label, bool withXlinkMarker, bool withTool, string versionOrNull)
        {
            string dir = NewDir(label);
            string exe = Path.Combine(dir, "Dolphin.exe");
            File.Copy(FakeDolphinExe, exe, true);
            StringBuilder tail = new StringBuilder();
            tail.Append('\0');
            if (withXlinkMarker)
            {
                string[] names = ProfileWriter.SettingNamesToVerify();
                for (int i = 0; i < names.Length; i++)
                {
                    if (names[i] == "AudioStretch") continue; // left out on purpose: tests the "unknown setting" note
                    tail.Append(names[i]).Append('\0');
                }
            }
            if (versionOrNull != null) tail.Append("Dolphin/").Append(versionOrNull).Append('\0');
            using (FileStream fs = new FileStream(exe, FileMode.Append, FileAccess.Write))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(tail.ToString());
                fs.Write(bytes, 0, bytes.Length);
            }
            if (withTool) File.Copy(FakeToolExe, Path.Combine(dir, "DolphinTool.exe"), true);
            return dir;
        }

        public static void SetFakeMode(string dolphinDir, string mode)
        {
            File.WriteAllText(Path.Combine(dolphinDir, "fake-mode.txt"), mode);
        }

        public static void ClearFakeOutputs(string dolphinDir)
        {
            string[] names = new string[] { "last-args.txt", "last-pid.txt", "last-cwd.txt", "closed-politely.txt", "close-ignored.txt", "child-pid.txt", "udp-ready.txt", "window-up.txt" };
            for (int i = 0; i < names.Length; i++)
            {
                string f = Path.Combine(dolphinDir, names[i]);
                if (File.Exists(f)) File.Delete(f);
            }
        }

        public static bool ProcessIsGone(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    return p.HasExited;
                }
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        // ---- synthetic game data ----------------------------------------------------------------

        public static byte[] Pattern(int length, int seed)
        {
            byte[] b = new byte[length];
            uint x = (uint)(seed * 2654435761u + 12345u);
            for (int i = 0; i < length; i++)
            {
                x = x * 1664525u + 1013904223u;
                b[i] = (byte)(x >> 24);
            }
            return b;
        }

        /// <summary>
        /// A small but well-formed GameCube program file: one code section of 0x200 bytes at file
        /// offset 0x100 loaded at 0x80003100, one data section of 0x100 bytes at 0x80004000, BSS at
        /// 0x80005000 (0x400 bytes), entry point 0x80003100.
        /// </summary>
        public static byte[] MakeDol(int seed)
        {
            byte[] dol = new byte[0x100 + 0x200 + 0x100];
            Bytes.WriteU32(dol, 0x00, 0x100);          // text0 offset
            Bytes.WriteU32(dol, 0x48, 0x80003100u);    // text0 address
            Bytes.WriteU32(dol, 0x90, 0x200);          // text0 size
            Bytes.WriteU32(dol, 0x1C, 0x300);          // data0 offset
            Bytes.WriteU32(dol, 0x64, 0x80004000u);    // data0 address
            Bytes.WriteU32(dol, 0xAC, 0x100);          // data0 size
            Bytes.WriteU32(dol, 0xD8, 0x80005000u);    // bss address
            Bytes.WriteU32(dol, 0xDC, 0x400);          // bss size
            Bytes.WriteU32(dol, 0xE0, 0x80003100u);    // entry point
            byte[] body = Pattern(0x300, seed);
            Buffer.BlockCopy(body, 0, dol, 0x100, 0x300);
            return dol;
        }

        /// <summary>Writes an unpacked-game tree (sys\ and files\) made of made-up bytes.</summary>
        public static void MakeGameTree(string root, int seed)
        {
            string sys = Path.Combine(root, "sys");
            string files = Path.Combine(root, "files");
            Directory.CreateDirectory(sys);
            Directory.CreateDirectory(Path.Combine(Path.Combine(files, "SceneData"), "English"));
            File.WriteAllBytes(Path.Combine(sys, "main.dol"), MakeDol(seed));
            byte[] boot = Pattern(0x440, seed + 1);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("GM4E01"), 0, boot, 0, 6);
            boot[6] = 0;
            boot[7] = 0;
            File.WriteAllBytes(Path.Combine(sys, "boot.bin"), boot);
            File.WriteAllBytes(Path.Combine(sys, "bi2.bin"), Pattern(0x200, seed + 2));
            File.WriteAllBytes(Path.Combine(sys, "apploader.img"), Pattern(0x300, seed + 3));
            File.WriteAllBytes(Path.Combine(sys, "fst.bin"), Pattern(0x80, seed + 4));
            File.WriteAllBytes(Path.Combine(Path.Combine(Path.Combine(files, "SceneData"), "English"), "title.arc"), Pattern(5000, seed + 5));
            File.WriteAllBytes(Path.Combine(files, "other.bin"), Pattern(3000, seed + 6));
        }

        /// <summary>
        /// A stand-in disc image for the stand-in DolphinTool: a text file whose first line is the
        /// header JSON the tool should print, plus a ".tree" folder it "extracts".
        /// </summary>
        public static string MakeFakeImage(string dir, string name, string headerJson, int treeSeed)
        {
            string image = Path.Combine(dir, name);
            File.WriteAllText(image, headerJson + "\n");
            if (treeSeed >= 0) MakeGameTree(image + ".tree", treeSeed);
            return image;
        }

        public const string GoodHeader = "{\"block_size\":131072,\"compression_method\":\"Zstandard\",\"country\":\"USA\",\"game_id\":\"GM4E01\",\"internal_name\":\"Mario Kart Double Dash!\",\"region\":\"NTSC-U\",\"revision\":0}";

        // ---- synthetic patch files ---------------------------------------------------------------

        internal sealed class PatchBuilder
        {
            public string Version = "1.0.0";
            public string BaseDolSha1 = "";
            public string ResultDolSha1 = "";
            /// <summary>0 leaves "format" out of the manifest.</summary>
            public int Format;
            public readonly JsonArray Ops = new JsonArray();
            public readonly JsonArray FileRows = new JsonArray();
            public readonly Dictionary<string, byte[]> Blobs = new Dictionary<string, byte[]>();

            /// <summary>A row of the manifest's "files" list: the whole file before and after.</summary>
            public PatchBuilder FileRow(string path, byte[] oldWhole, byte[] newWhole)
            {
                FileRows.Add(new JsonObject().Set("path", path).Set("size", oldWhole.Length)
                    .Set("old_sha1", Hashing.Sha1Hex(oldWhole)).Set("new_sha1", Hashing.Sha1Hex(newWhole)));
                return this;
            }

            public PatchBuilder Edit(string path, long offset, byte[] oldBytes, byte[] newBytes)
            {
                string blob = "blobs/b" + Blobs.Count + ".bin";
                Blobs[blob] = newBytes;
                Ops.Add(new JsonObject().Set("op", "edit").Set("path", path).Set("offset", offset)
                    .Set("old_sha1", Hashing.Sha1Hex(oldBytes)).Set("new_sha1", Hashing.Sha1Hex(newBytes))
                    .Set("len", newBytes.Length).Set("blob", blob));
                return this;
            }

            public PatchBuilder AddText(string path, string address, byte[] code)
            {
                string blob = "blobs/b" + Blobs.Count + ".bin";
                Blobs[blob] = code;
                Ops.Add(new JsonObject().Set("op", "dol_add_text").Set("path", path).Set("address", address).Set("blob", blob));
                return this;
            }

            public string ManifestJson()
            {
                JsonObject m = new JsonObject();
                if (Format > 0) m.Set("format", Format);
                m.Set("patch", Version);
                JsonObject b = new JsonObject().Set("game", "GM4E01").Set("rev", 0);
                if (BaseDolSha1.Length > 0) b.Set("dol_sha1", BaseDolSha1);
                m.Set("base", b);
                if (ResultDolSha1.Length > 0) m.Set("result", new JsonObject().Set("dol_sha1", ResultDolSha1));
                if (FileRows.Count > 0) m.Set("files", FileRows);
                m.Set("ops", Ops);
                return m.ToString();
            }

            public PatchPackage Build()
            {
                return PatchPackage.ParseManifest(ManifestJson(), delegate(string name)
                {
                    byte[] bytes;
                    if (!Blobs.TryGetValue(name, out bytes)) throw new PatchPackage.PatchFormatException(PatchPackage.DamagedText, "no blob " + name);
                    return bytes;
                });
            }

            /// <summary>Writes &lt;exeDir&gt;\patch\onlinerace-&lt;version&gt;.mkddpatch and returns its path.</summary>
            public string WriteFile(string exeDir)
            {
                string dir = Path.Combine(exeDir, "patch");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "onlinerace-" + Version + ".mkddpatch");
                if (File.Exists(path)) File.Delete(path);
                using (FileStream fs = new FileStream(path, FileMode.CreateNew))
                using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    WriteEntry(zip, "manifest.json", Encoding.UTF8.GetBytes(ManifestJson()));
                    foreach (KeyValuePair<string, byte[]> pair in Blobs) WriteEntry(zip, pair.Key, pair.Value);
                }
                return path;
            }

            private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
            {
                ZipArchiveEntry e = zip.CreateEntry(name);
                using (Stream s = e.Open()) s.Write(bytes, 0, bytes.Length);
            }
        }

        /// <summary>
        /// A patch for the made-up game tree of MakeGameTree(seed): four edits in three files
        /// (the program file and two data files), with the bytes every file should end up with.
        /// </summary>
        internal sealed class SyntheticPatch
        {
            public const string DolPath = "sys/main.dol";
            public const string ArcPath = "files/SceneData/English/title.arc";
            public const string OtherPath = "files/other.bin";

            public readonly PatchBuilder Builder = new PatchBuilder();
            public readonly Dictionary<string, byte[]> Stock = new Dictionary<string, byte[]>();
            public readonly Dictionary<string, byte[]> Expected = new Dictionary<string, byte[]>();
            public string ResultDolSha1 = "";

            public SyntheticPatch(int seed, string version, bool withFileRows, int variant)
            {
                Builder.Version = version;
                Stock[DolPath] = MakeDol(seed);
                Stock[ArcPath] = Pattern(5000, seed + 5);
                Stock[OtherPath] = Pattern(3000, seed + 6);
                foreach (KeyValuePair<string, byte[]> pair in Stock) Expected[pair.Key] = (byte[])pair.Value.Clone();

                Edit(DolPath, 0x180, Pattern(64, seed + 100 + variant));
                Edit(ArcPath, 1000, Pattern(200, seed + 101 + variant));
                Edit(ArcPath, 3000, Pattern(16, seed + 102 + variant));
                Edit(OtherPath, 0, Pattern(32, seed + 103 + variant));

                Builder.BaseDolSha1 = Hashing.Sha1Hex(Stock[DolPath]);
                ResultDolSha1 = Hashing.Sha1Hex(Expected[DolPath]);
                Builder.ResultDolSha1 = ResultDolSha1;
                if (withFileRows)
                {
                    Builder.Format = 1;
                    Builder.FileRow(OtherPath, Stock[OtherPath], Expected[OtherPath]);
                    Builder.FileRow(ArcPath, Stock[ArcPath], Expected[ArcPath]);
                    Builder.FileRow(DolPath, Stock[DolPath], Expected[DolPath]);
                }
            }

            private void Edit(string path, int offset, byte[] newBytes)
            {
                Builder.Edit(path, offset, Slice(Stock[path], offset, newBytes.Length), newBytes);
                Buffer.BlockCopy(newBytes, 0, Expected[path], offset, newBytes.Length);
            }

            public static string FileOf(string root, string path)
            {
                return Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            }

            /// <summary>Fails the test unless every patched file in the tree has exactly the expected bytes.</summary>
            public void CheckPatched(string root, string what)
            {
                foreach (KeyValuePair<string, byte[]> pair in Expected)
                {
                    Check.BytesEqual(pair.Value, File.ReadAllBytes(FileOf(root, pair.Key)), what + ": " + pair.Key);
                }
            }

            public void CheckStock(string root, string what)
            {
                foreach (KeyValuePair<string, byte[]> pair in Stock)
                {
                    Check.BytesEqual(pair.Value, File.ReadAllBytes(FileOf(root, pair.Key)), what + ": " + pair.Key);
                }
            }
        }

        /// <summary>Text of a file another object may still hold open for writing (a live log).</summary>
        public static string ReadShared(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (StreamReader r = new StreamReader(fs, Encoding.UTF8))
            {
                return r.ReadToEnd();
            }
        }

        /// <summary>Work files an apply must never leave behind.</summary>
        public static int CountWorkFiles(string root)
        {
            return Directory.GetFiles(root, "*" + PatchApplier.WorkSuffix, SearchOption.AllDirectories).Length;
        }

        public static byte[] Slice(byte[] source, long offset, int length)
        {
            byte[] b = new byte[length];
            Buffer.BlockCopy(source, (int)offset, b, 0, length);
            return b;
        }

        /// <summary>Every file under a folder with its SHA-1, as one text - to prove a folder was not touched.</summary>
        public static string Snapshot(string dir)
        {
            StringBuilder sb = new StringBuilder();
            if (!Directory.Exists(dir)) return "(absent)";
            string[] files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Length; i++)
            {
                FileInfo info = new FileInfo(files[i]);
                sb.Append(files[i].Substring(dir.Length)).Append('|').Append(info.Length).Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks).Append('|').Append(Hashing.Sha1HexOfFile(files[i])).Append('\n');
            }
            return sb.ToString();
        }

        // ---- sources of the stand-in programs ----------------------------------------------------

        private const string FakeDolphinSource = @"
using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Forms;

static class FakeDolphin
{
    [STAThread]
    static int Main(string[] args)
    {
        string exe = Application.ExecutablePath;
        string dir = Path.GetDirectoryName(exe);
        string outDir = dir;
        string mode = null;
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == ""--fake-mode"") mode = args[i + 1];
            if (args[i] == ""--fake-out"") outDir = args[i + 1];
        }
        if (mode == null)
        {
            string modeFile = Path.Combine(dir, ""fake-mode.txt"");
            mode = File.Exists(modeFile) ? File.ReadAllText(modeFile).Trim() : ""exit:0"";
        }
        Directory.CreateDirectory(outDir);
        File.WriteAllLines(Path.Combine(outDir, ""last-args.txt""), args);
        File.WriteAllText(Path.Combine(outDir, ""last-cwd.txt""), Environment.CurrentDirectory);
        File.WriteAllText(Path.Combine(outDir, ""last-pid.txt""), Process.GetCurrentProcess().Id.ToString());

        if (mode.StartsWith(""exit:"")) return int.Parse(mode.Substring(5));
        if (mode == ""nowindow"")
        {
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (mode.StartsWith(""udp:""))
        {
            string[] parts = mode.Split(':');
            Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Bind(new IPEndPoint(IPAddress.Parse(parts[1]), int.Parse(parts[2])));
            File.WriteAllText(Path.Combine(outDir, ""udp-ready.txt""), ""ok"");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        if (mode == ""spawn"")
        {
            ProcessStartInfo si = new ProcessStartInfo(exe, ""--fake-mode nowindow --fake-out \"""" + Path.Combine(outDir, ""child"") + ""\"""");
            si.UseShellExecute = false;
            si.CreateNoWindow = true;
            Process child = Process.Start(si);
            File.WriteAllText(Path.Combine(outDir, ""child-pid.txt""), child.Id.ToString());
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
        Application.Run(new FakeForm(mode == ""stubborn"", outDir));
        return 0;
    }
}

// A real, visible top-level window that is parked far off screen and never takes the focus.
sealed class FakeForm : Form
{
    private readonly bool stubborn;
    private readonly string outDir;

    public FakeForm(bool stubborn, string outDir)
    {
        this.stubborn = stubborn;
        this.outDir = outDir;
        Text = ""Fake Dolphin"";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(-32000, -32000);
        Size = new System.Drawing.Size(8, 8);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x00000080 | 0x08000000; // tool window (no taskbar button), never activated
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        File.WriteAllText(Path.Combine(outDir, ""window-up.txt""), ""ok"");
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (stubborn)
        {
            e.Cancel = true;
            File.WriteAllText(Path.Combine(outDir, ""close-ignored.txt""), ""ok"");
            return;
        }
        File.WriteAllText(Path.Combine(outDir, ""closed-politely.txt""), ""ok"");
        base.OnFormClosing(e);
    }
}
";

        private const string FakeToolSource = @"
using System;
using System.IO;
using System.Threading;

static class FakeDolphinTool
{
    static int Main(string[] args)
    {
        string cmd = args.Length > 0 ? args[0] : """";
        string input = null;
        string output = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i] == ""-i"" && i + 1 < args.Length) input = args[i + 1];
            if (args[i] == ""-o"" && i + 1 < args.Length) output = args[i + 1];
        }
        if (input == null || !File.Exists(input))
        {
            Console.Error.WriteLine(""Error: Unable to open disc image"");
            return 1;
        }
        File.AppendAllText(input + "".calls"", cmd + ""\n"");
        string text = File.ReadAllText(input);
        if (cmd == ""header"")
        {
            // Like the real tool: a file that is not a disc image prints nothing and still exits 0.
            if (text.StartsWith(""{"")) Console.WriteLine(text.Split('\n')[0].Trim());
            return 0;
        }
        if (cmd == ""extract"")
        {
            if (output == null) return 2;
            if (File.Exists(input + "".failextract""))
            {
                Console.Error.WriteLine(""Error: pretend failure"");
                return 1;
            }
            string tree = input + "".tree"";
            Directory.CreateDirectory(Path.Combine(output, ""sys""));
            File.WriteAllText(Path.Combine(Path.Combine(output, ""sys""), ""partial.tmp""), ""half way"");
            if (File.Exists(input + "".slow""))
            {
                int ms = int.Parse(File.ReadAllText(input + "".slow"").Trim());
                Thread.Sleep(ms);
            }
            foreach (string f in Directory.GetFiles(tree, ""*"", SearchOption.AllDirectories))
            {
                string target = Path.Combine(output, f.Substring(tree.Length + 1));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(f, target, true);
            }
            File.Delete(Path.Combine(Path.Combine(output, ""sys""), ""partial.tmp""));
            return 0;
        }
        return 2;
    }
}
";
    }
}
