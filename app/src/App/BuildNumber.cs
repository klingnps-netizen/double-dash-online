using System;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace Ddo.App
{
    /// <summary>
    /// "0.1.0 (build 20261231.0641)": the version, and when this very program was built (UTC, written into
    /// it by the compiler). Two builds of the same version can be told apart by looking at the window, at
    /// the first line of a log or at the answer to --version. Friends compare Proto.ProtocolVersion, not this.
    /// </summary>
    internal static class BuildNumber
    {
        private static readonly string text = Make();

        public static string Text { get { return text; } }

        private static string Make()
        {
            DateTime? built = null;
            try { built = BuiltAt(Assembly.GetExecutingAssembly().Location); }
            catch (Exception) { }
            return Proto.AppVersion + (built == null ? "" : " (build " + built.Value.ToString("yyyyMMdd.HHmm", CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>The time in the program file's own header (PE, TimeDateStamp), or null when it makes no sense.</summary>
        internal static DateTime? BuiltAt(string programFile)
        {
            if (string.IsNullOrEmpty(programFile)) return null;
            using (FileStream f = new FileStream(programFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (BinaryReader r = new BinaryReader(f))
            {
                f.Position = 0x3C;
                f.Position = r.ReadInt32();
                if (r.ReadUInt32() != 0x00004550) return null;      // "PE\0\0"
                f.Position += 4;
                DateTime t = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(r.ReadUInt32());
                return t.Year < 2020 || t.Year > 2100 ? (DateTime?)null : t;
            }
        }
    }
}
