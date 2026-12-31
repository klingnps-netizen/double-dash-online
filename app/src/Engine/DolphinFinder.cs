using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>
    /// Finds Dolphin (remembered path, beside the app, the usual folders) and fingerprints
    /// Dolphin.exe: SHA-1, the version text if it can be read, and a check that this build knows the
    /// XLink Kai network adapter (DESIGN 7.7.7). Nothing is ever started and nothing is written.
    /// </summary>
    internal sealed class DolphinFinder
    {
        public const string ExeName = "Dolphin.exe";
        public const string ToolName = "DolphinTool.exe";
        /// <summary>The setting name only builds with the XLink Kai adapter contain (Dolphin 5.0-12233 and later).</summary>
        public const string XlinkMarker = "BBA_XLINK_IP";
        private const long MaxExeBytes = 400L * 1024 * 1024;

        public const string NotFoundText = "Couldn't find Dolphin on this PC. Choose Dolphin.exe yourself.";
        public const string NoFileText = "That Dolphin.exe doesn't exist any more. Choose Dolphin.exe again.";
        public const string NoToolText = "DolphinTool.exe is missing from that Dolphin folder. Download Dolphin again from its official site and unzip all of it.";
        public const string TooOldText = "That Dolphin is too old for online play. Download the current Dolphin from its official site.";
        public const string UnreadableText = "Couldn't read that Dolphin.exe. Check the file isn't blocked or in use, then try again.";

        /// <summary>What the fingerprint found beyond what DolphinInfo carries.</summary>
        internal sealed class Details
        {
            public DolphinInfo Info;
            /// <summary>Setting names our private profile writes that this Dolphin.exe does not contain.</summary>
            public string[] UnknownSettings = new string[0];
            public long Length;
            public DateTime WriteTimeUtc;
        }

        private readonly object gate = new object();
        private readonly Dictionary<string, Details> cache = new Dictionary<string, Details>(StringComparer.OrdinalIgnoreCase);
        private readonly string exeDir;
        private readonly string[] searchDirs;
        private readonly ILog log;

        public DolphinFinder(string exeDir, string[] searchDirsOrNull, ILog log)
        {
            this.exeDir = exeDir;
            this.searchDirs = searchDirsOrNull;
            this.log = log ?? NullLog.Instance;
        }

        /// <summary>
        /// With a path: checks exactly that Dolphin (a folder that contains Dolphin.exe is accepted
        /// too). With null or "": tries the remembered path, then beside the app, then the usual
        /// folders, and returns the first good one - or, failing that, the most telling problem.
        /// Never throws.
        /// </summary>
        public DolphinInfo Locate(string exePathOrNull, string rememberedPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(exePathOrNull)) return Check(exePathOrNull).Info;

                DolphinInfo firstProblem = null;
                List<string> candidates = Candidates(rememberedPath);
                for (int i = 0; i < candidates.Count; i++)
                {
                    string c = candidates[i];
                    if (!SafeFileExists(c)) continue;
                    DolphinInfo info = Check(c).Info;
                    if (info.Ok) return info;
                    if (firstProblem == null) firstProblem = info;
                }
                if (firstProblem != null) return firstProblem;
                DolphinInfo none = new DolphinInfo();
                none.Problem = NotFoundText;
                return none;
            }
            catch (Exception e)
            {
                log.App("engine", "Looking for Dolphin failed (" + LogSafe.Error(e) + ").");
                DolphinInfo bad = new DolphinInfo();
                bad.Problem = NotFoundText;
                return bad;
            }
        }

        /// <summary>Full check of one Dolphin.exe. Results are remembered until the file changes. Never throws.</summary>
        public Details Check(string exePath)
        {
            Details d = new Details();
            DolphinInfo info = new DolphinInfo();
            d.Info = info;
            try
            {
                string path = exePath ?? "";
                if (path.Length > 0 && Directory.Exists(path)) path = Path.Combine(path, ExeName);
                path = PathLayout.Full(path);
                info.ExePath = path;
                if (path.Length == 0 || !File.Exists(path))
                {
                    info.Problem = NoFileText;
                    return d;
                }
                FileInfo file = new FileInfo(path);
                lock (gate)
                {
                    Details hit;
                    if (cache.TryGetValue(path, out hit) && hit.Length == file.Length && hit.WriteTimeUtc == file.LastWriteTimeUtc)
                    {
                        // The tool beside it may have come or gone since.
                        if (File.Exists(hit.Info.ToolPath) == (hit.Info.Problem != NoToolText)) return hit;
                    }
                }
                d.Length = file.Length;
                d.WriteTimeUtc = file.LastWriteTimeUtc;
                if (file.Length > MaxExeBytes || file.Length < 1024)
                {
                    info.Problem = UnreadableText;
                    return d;
                }

                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(path);
                }
                catch (Exception e)
                {
                    log.App("engine", "Couldn't read Dolphin.exe (" + LogSafe.Error(e) + ").");
                    info.Problem = UnreadableText;
                    return d;
                }
                info.Sha1 = Hashing.Sha1Hex(bytes);
                info.HasXlinkAdapter = IndexOfAscii(bytes, XlinkMarker, 0) >= 0;
                info.Version = ReadVersion(bytes);
                d.UnknownSettings = FindUnknownSettings(bytes);

                string tool = Path.Combine(Path.GetDirectoryName(path) ?? "", ToolName);
                info.ToolPath = tool;
                if (!info.HasXlinkAdapter)
                {
                    info.Problem = TooOldText;
                }
                else if (!File.Exists(tool))
                {
                    info.Problem = NoToolText;
                }
                else
                {
                    info.Ok = true;
                    info.Problem = null;
                }
                lock (gate) { cache[path] = d; }
                return d;
            }
            catch (Exception e)
            {
                log.App("engine", "Checking Dolphin failed (" + LogSafe.Error(e) + ").");
                info.Ok = false;
                info.Problem = UnreadableText;
                return d;
            }
        }

        /// <summary>Where Dolphin is looked for, in order. Paths of Dolphin.exe itself.</summary>
        internal List<string> Candidates(string rememberedPath)
        {
            List<string> list = new List<string>();
            if (!string.IsNullOrEmpty(rememberedPath)) Add(list, rememberedPath);

            // Beside the app.
            AddDir(list, exeDir);
            AddDir(list, Combine(exeDir, "Dolphin"));
            AddDir(list, Combine(exeDir, "Dolphin-x64"));
            string parent = SafeParent(exeDir);
            if (parent != null)
            {
                AddDir(list, Combine(parent, "Dolphin"));
                AddDir(list, Combine(parent, "Dolphin-x64"));
            }

            string[] dirs = searchDirs ?? UsualDirs();
            for (int i = 0; i < dirs.Length; i++)
            {
                if (string.IsNullOrEmpty(dirs[i])) continue;
                AddDir(list, dirs[i]);
                AddDir(list, Combine(dirs[i], "Dolphin-x64"));
                AddDir(list, Combine(dirs[i], "Dolphin"));
                // One level down: any folder whose name starts with "Dolphin".
                try
                {
                    if (Directory.Exists(dirs[i]))
                    {
                        string[] subs = Directory.GetDirectories(dirs[i], "Dolphin*");
                        Array.Sort(subs, StringComparer.OrdinalIgnoreCase);
                        for (int k = 0; k < subs.Length; k++) AddDir(list, subs[k]);
                    }
                }
                catch (Exception) { }
            }
            return list;
        }

        private static string[] UsualDirs()
        {
            List<string> dirs = new List<string>();
            AddFolder(dirs, Environment.SpecialFolder.DesktopDirectory);
            string profile = SafeFolder(Environment.SpecialFolder.UserProfile);
            if (profile != null) dirs.Add(Path.Combine(profile, "Downloads"));
            AddFolder(dirs, Environment.SpecialFolder.MyDocuments);
            AddFolder(dirs, Environment.SpecialFolder.ProgramFiles);
            AddFolder(dirs, Environment.SpecialFolder.ProgramFilesX86);
            string local = SafeFolder(Environment.SpecialFolder.LocalApplicationData);
            if (local != null)
            {
                dirs.Add(Path.Combine(local, "Programs"));
                dirs.Add(local);
            }
            dirs.Add("C:\\");
            dirs.Add("C:\\Games");
            dirs.Add("C:\\Emulators");
            return dirs.ToArray();
        }

        private static void AddFolder(List<string> dirs, Environment.SpecialFolder folder)
        {
            string p = SafeFolder(folder);
            if (p != null) dirs.Add(p);
        }

        private static string SafeFolder(Environment.SpecialFolder folder)
        {
            try
            {
                string p = Environment.GetFolderPath(folder);
                return string.IsNullOrEmpty(p) ? null : p;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string SafeParent(string dir)
        {
            try
            {
                DirectoryInfo p = Directory.GetParent(dir);
                return p == null ? null : p.FullName;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Combine(string a, string b)
        {
            try { return Path.Combine(a, b); }
            catch (Exception) { return null; }
        }

        private static void AddDir(List<string> list, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            Add(list, Combine(dir, ExeName));
        }

        private static void Add(List<string> list, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], path, StringComparison.OrdinalIgnoreCase)) return;
            }
            list.Add(path);
        }

        private static bool SafeFileExists(string path)
        {
            try { return File.Exists(path); }
            catch (Exception) { return false; }
        }

        // ---- reading facts out of the exe's bytes ------------------------------------------------

        /// <summary>
        /// Dolphin.exe carries no Windows version resource, but it does carry its version as text:
        /// "Dolphin/2612" (the form it sends when checking for updates). Returns "" when not found.
        /// </summary>
        internal static string ReadVersion(byte[] bytes)
        {
            string v = VersionAfter(bytes, "Dolphin/", true);
            if (v.Length > 0) return v;
            return VersionAfter(bytes, "Dolphin ", false);
        }

        private static string VersionAfter(byte[] bytes, string prefix, bool first)
        {
            string found = "";
            int at = 0;
            while (true)
            {
                at = IndexOfAscii(bytes, prefix, at);
                if (at < 0) break;
                int start = at + prefix.Length;
                int end = start;
                while (end < bytes.Length && end - start < 40 && IsVersionChar(bytes[end])) end++;
                bool terminated = end < bytes.Length && bytes[end] == 0;
                if (end > start && terminated && bytes[start] >= (byte)'0' && bytes[start] <= (byte)'9')
                {
                    found = Encoding.ASCII.GetString(bytes, start, end - start);
                    if (first) return found;
                }
                at = start;
            }
            return found;
        }

        private static bool IsVersionChar(byte b)
        {
            return (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'a' && b <= (byte)'z')
                || (b >= (byte)'A' && b <= (byte)'Z') || b == (byte)'.' || b == (byte)'-';
        }

        private static string[] FindUnknownSettings(byte[] bytes)
        {
            List<string> missing = new List<string>();
            string[] names = ProfileWriter.SettingNamesToVerify();
            for (int i = 0; i < names.Length; i++)
            {
                if (IndexOfAscii(bytes, names[i], 0) < 0) missing.Add(names[i]);
            }
            return missing.ToArray();
        }

        /// <summary>Index of the ASCII text in the bytes at or after 'from', or -1.</summary>
        internal static int IndexOfAscii(byte[] haystack, string needle, int from)
        {
            if (haystack == null || string.IsNullOrEmpty(needle)) return -1;
            byte[] n = Encoding.ASCII.GetBytes(needle);
            int last = haystack.Length - n.Length;
            int pos = from < 0 ? 0 : from;
            while (pos <= last)
            {
                int hit = Array.IndexOf(haystack, n[0], pos, last - pos + 1);
                if (hit < 0) return -1;
                bool same = true;
                for (int k = 1; k < n.Length; k++)
                {
                    if (haystack[hit + k] != n[k])
                    {
                        same = false;
                        break;
                    }
                }
                if (same) return hit;
                pos = hit + 1;
            }
            return -1;
        }

        // ---- Dolphin's bundled per-game settings -------------------------------------------------

        /// <summary>
        /// A game INI beats the command line (research/dolphin-bba.md 8.1). Dolphin ships
        /// Sys\GameSettings\GM4.ini and GM4E01.ini; if one of them ever sets a key we force, our
        /// setting would silently lose. Returns the offending "file: key" entries (normally none).
        /// </summary>
        internal static List<string> FindBundledOverrides(string dolphinExePath)
        {
            List<string> hits = new List<string>();
            try
            {
                string dir = Path.Combine(Path.Combine(Path.GetDirectoryName(dolphinExePath) ?? "", "Sys"), "GameSettings");
                string[] files = new string[] { "G.ini", "GM4.ini", "GM4E01.ini", "GM4E01r0.ini" };
                string[] watched = ProfileWriter.ForcedCoreKeys();
                for (int i = 0; i < files.Length; i++)
                {
                    IniText ini = IniText.TryLoad(Path.Combine(dir, files[i]));
                    if (ini == null) continue;
                    for (int k = 0; k < watched.Length; k++)
                    {
                        if (ini.Has("Core", watched[k])) hits.Add(files[i] + ": " + watched[k]);
                    }
                }
            }
            catch (Exception) { }
            return hits;
        }
    }
}
