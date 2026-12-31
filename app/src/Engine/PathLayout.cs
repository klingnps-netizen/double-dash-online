using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>Works out where everything lives (CONTRACTS.md 11.1).</summary>
    internal static class PathLayout
    {
        public const string ConfigFileName = "config.json";
        public const string GameFolderName = "game";
        public const string DolphinUserFolderName = "dolphin-user";
        public const string LogsFolderName = "logs";
        public const string TempFolderName = "temp";
        public const string PatchFolderName = "patch";
        public const string BuildFolderName = "game-build";
        public const string OldGameFolderName = "game-old";
        public const string GameMarkerName = "ddo-game.json";
        public const string ExtractMarkerName = "ddo-extracted.json";

        /// <summary>
        /// DataDir is %APPDATA%\DoubleDashOnline, or the exe's own folder when portable.txt lies
        /// beside the exe. Never throws; nothing is created here.
        /// </summary>
        public static AppPaths Build(string exeDir, string appDataRootOrNull)
        {
            AppPaths p = new AppPaths();
            p.ExeDir = Full(string.IsNullOrEmpty(exeDir) ? "." : exeDir);
            bool portable = false;
            try
            {
                portable = File.Exists(Path.Combine(p.ExeDir, Proto.PortableMarkerFile));
            }
            catch (Exception)
            {
                portable = false;
            }
            p.Portable = portable;
            if (portable)
            {
                p.DataDir = p.ExeDir;
            }
            else
            {
                string root = appDataRootOrNull;
                if (string.IsNullOrEmpty(root))
                {
                    root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                }
                if (string.IsNullOrEmpty(root)) root = p.ExeDir;
                p.DataDir = Full(Path.Combine(root, Proto.DataFolderName));
            }
            p.ConfigFile = Path.Combine(p.DataDir, ConfigFileName);
            p.GameDir = Path.Combine(p.DataDir, GameFolderName);
            p.DolphinUserDir = Path.Combine(p.DataDir, DolphinUserFolderName);
            p.LogsDir = Path.Combine(p.DataDir, LogsFolderName);
            p.TempDir = Path.Combine(p.DataDir, TempFolderName);
            return p;
        }

        public static string Full(string path)
        {
            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return path;
            }
        }

        public static string MainDol(string gameRoot)
        {
            return Path.Combine(Path.Combine(gameRoot, "sys"), "main.dol");
        }

        /// <summary>True when child is root itself or lies under it.</summary>
        public static bool IsInside(string root, string child)
        {
            string r = Full(root) + Path.DirectorySeparatorChar;
            string c = Full(child) + Path.DirectorySeparatorChar;
            return c.StartsWith(r, StringComparison.OrdinalIgnoreCase);
        }

        public static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            return string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Best effort: makes the folder, swallows failures. True when it exists afterwards.</summary>
        public static bool EnsureDir(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                return Directory.Exists(dir);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Deletes a folder tree, clearing read-only flags on the way. Never throws. True when it is gone.</summary>
        public static bool DeleteTree(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return true;
                try
                {
                    Directory.Delete(dir, true);
                }
                catch (Exception)
                {
                    ClearReadOnly(dir);
                    Directory.Delete(dir, true);
                }
                return !Directory.Exists(dir);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ClearReadOnly(string dir)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        FileAttributes a = File.GetAttributes(f);
                        if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }
    }

    /// <summary>SHA-1 helpers. All text results are 40 lower-case hex characters.</summary>
    internal static class Hashing
    {
        public static string Hex(byte[] bytes)
        {
            StringBuilder sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        public static string Sha1Hex(byte[] data)
        {
            return Sha1Hex(data, 0, data.Length);
        }

        public static string Sha1Hex(byte[] data, int offset, int count)
        {
            using (SHA1 sha = SHA1.Create())
            {
                return Hex(sha.ComputeHash(data, offset, count));
            }
        }

        public static string Sha1HexOfFile(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan))
            using (SHA1 sha = SHA1.Create())
            {
                return Hex(sha.ComputeHash(fs));
            }
        }

        public static bool IsSha1Hex(string text)
        {
            if (text == null || text.Length != 40) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        public static bool SameHex(string a, string b)
        {
            return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Keeps personal details out of log lines.</summary>
    internal static class LogSafe
    {
        /// <summary>
        /// A path for a log line: the player's profile folder (which contains their Windows user
        /// name) is shown as %USERPROFILE%.
        /// </summary>
        public static string PathText(string path)
        {
            if (string.IsNullOrEmpty(path)) return "(none)";
            try
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(profile) && path.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
                {
                    return "%USERPROFILE%" + path.Substring(profile.Length);
                }
            }
            catch (Exception) { }
            return path;
        }

        /// <summary>An exception as one plain line, with any profile path shortened.</summary>
        public static string Error(Exception e)
        {
            if (e == null) return "unknown error";
            return e.GetType().Name + ": " + Scrub(e.Message);
        }

        /// <summary>Any text as one line, with the player's profile folder shown as %USERPROFILE%.</summary>
        public static string Scrub(string text)
        {
            string msg = text ?? "";
            try
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(profile))
                {
                    int at = msg.IndexOf(profile, StringComparison.OrdinalIgnoreCase);
                    while (at >= 0)
                    {
                        msg = msg.Substring(0, at) + "%USERPROFILE%" + msg.Substring(at + profile.Length);
                        at = msg.IndexOf(profile, at + 13, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch (Exception) { }
            return LogFormat.Clean(msg);
        }
    }
}
