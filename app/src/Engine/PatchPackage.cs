using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>One step of a patch (DESIGN 4.7).</summary>
    internal sealed class PatchOp
    {
        public const string Edit = "edit";
        public const string DolAddText = "dol_add_text";

        public string Kind = "";
        /// <summary>Path inside the game folder, forward slashes, e.g. "sys/main.dol".</summary>
        public string Path = "";
        /// <summary>edit: where the replaced bytes start.</summary>
        public long Offset;
        /// <summary>edit: SHA-1 of the bytes being replaced (40 hex).</summary>
        public string OldSha1 = "";
        /// <summary>dol_add_text: where the new code is loaded in the game's memory.</summary>
        public uint Address;
        public string BlobName = "";
        public byte[] Blob = new byte[0];
    }

    /// <summary>
    /// A loaded patch file: onlinerace-&lt;version&gt;.mkddpatch, a zip of manifest.json and blobs/.
    /// It holds only our own bytes, never Nintendo's files. Everything is validated on load, so the
    /// applier can trust what it gets.
    /// </summary>
    internal sealed class PatchPackage
    {
        public const string FilePrefix = "onlinerace-";
        public const string FileSuffix = ".mkddpatch";
        /// <summary>
        /// The same file under the name the patch builder's own brief uses. Accepted too, so the
        /// integrator cannot trip over which of the two names was copied (CONTRACT-REQUESTS.md).
        /// </summary>
        public const string AltFileSuffix = ".ddopatch";
        public const string ManifestName = "manifest.json";
        public const int MaxManifestBytes = 4 * 1024 * 1024;
        public const int MaxBlobBytes = 64 * 1024 * 1024;
        public const int MaxOps = 4096;
        /// <summary>The newest manifest format this build understands.</summary>
        public const int SupportedFormat = 1;

        public const string MissingText = "The online patch file is missing. Unzip the whole Double Dash Online folder again.";
        public const string DamagedText = "The online patch file is damaged. Unzip the whole Double Dash Online folder again.";
        public const string TooNewText = "The online patch file needs a newer version of Double Dash Online. Unzip the whole Double Dash Online folder again.";

        public string Version = "";
        public string BaseGame = "";
        public int BaseRev = -1;
        /// <summary>SHA-1 of the untouched main.dol this patch was made for, or "" if the manifest does not say.</summary>
        public string BaseDolSha1 = "";
        /// <summary>SHA-1 main.dol must have afterwards, or "" if the manifest does not say.</summary>
        public string ResultDolSha1 = "";
        /// <summary>The manifest's format number (gamepatch/PATCH-FORMAT.md). A missing value counts as 1.</summary>
        public int Format = SupportedFormat;
        public readonly List<PatchOp> Ops = new List<PatchOp>();
        /// <summary>Whole-file hashes of every file the patch touches. Empty for a manifest without "files".</summary>
        public readonly List<PatchFileRow> Files = new List<PatchFileRow>();
        public string SourcePath = "";

        /// <summary>Thrown with a sentence fit for the screen.</summary>
        internal sealed class PatchFormatException : Exception
        {
            public readonly string Detail;
            public PatchFormatException(string playerText, string detail) : base(playerText)
            {
                Detail = detail;
            }
        }

        /// <summary>The files[] row of a game file, or null when the manifest has none for it.</summary>
        public PatchFileRow FileRow(string path)
        {
            for (int i = 0; i < Files.Count; i++)
            {
                if (string.Equals(Files[i].Path, path, StringComparison.OrdinalIgnoreCase)) return Files[i];
            }
            return null;
        }

        /// <summary>
        /// The patch file this app carries: &lt;ExeDir&gt;\patch\onlinerace-*.mkddpatch. If there are
        /// several, the highest version wins. Null when there is none.
        /// </summary>
        public static string FindFile(string exeDir)
        {
            try
            {
                string dir = Path.Combine(exeDir, PathLayout.PatchFolderName);
                if (!Directory.Exists(dir)) return null;
                string best = null;
                string bestVersion = null;
                string[] suffixes = new string[] { FileSuffix, AltFileSuffix };
                for (int s = 0; s < suffixes.Length; s++)
                {
                    string[] files = Directory.GetFiles(dir, FilePrefix + "*" + suffixes[s]);
                    Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < files.Length; i++)
                    {
                        string name = Path.GetFileName(files[i]);
                        // "*.ddopatch" also matches longer endings on some file systems; be exact.
                        if (!name.EndsWith(suffixes[s], StringComparison.OrdinalIgnoreCase)) continue;
                        string v = name.Substring(FilePrefix.Length, name.Length - FilePrefix.Length - suffixes[s].Length);
                        // On a tie the contract's name (.mkddpatch, looked at first) stays.
                        if (best == null || CompareVersions(v, bestVersion) > 0)
                        {
                            best = files[i];
                            bestVersion = v;
                        }
                    }
                }
                return best;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Numeric comparison part by part ("1.10.0" is above "1.9.3"); text parts compare as text.</summary>
        internal static int CompareVersions(string a, string b)
        {
            string[] pa = (a ?? "").Split('.', '-');
            string[] pb = (b ?? "").Split('.', '-');
            int n = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < n; i++)
            {
                string sa = i < pa.Length ? pa[i] : "0";
                string sb = i < pb.Length ? pb[i] : "0";
                long na, nb;
                bool ia = long.TryParse(sa, NumberStyles.None, CultureInfo.InvariantCulture, out na);
                bool ib = long.TryParse(sb, NumberStyles.None, CultureInfo.InvariantCulture, out nb);
                int c = ia && ib ? na.CompareTo(nb) : string.CompareOrdinal(sa, sb);
                if (c != 0) return c;
            }
            return 0;
        }

        /// <summary>Loads and validates a patch file. Throws PatchFormatException (player text + detail for the log).</summary>
        public static PatchPackage Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                throw new PatchFormatException(MissingText, "no patch file");
            }
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Read))
                {
                    ZipArchiveEntry m = FindEntry(zip, ManifestName);
                    if (m == null) throw new PatchFormatException(DamagedText, "manifest.json is not in the patch file");
                    byte[] manifestBytes = ReadEntry(m, MaxManifestBytes);
                    string text = new UTF8Encoding(false).GetString(manifestBytes);
                    if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
                    PatchPackage p = ParseManifest(text, delegate(string blobName)
                    {
                        ZipArchiveEntry e = FindEntry(zip, blobName);
                        if (e == null) throw new PatchFormatException(DamagedText, "blob missing from the patch file: " + blobName);
                        return ReadEntry(e, MaxBlobBytes);
                    });
                    p.SourcePath = path;
                    return p;
                }
            }
            catch (PatchFormatException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new PatchFormatException(DamagedText, e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>Parses manifest.json; blobs are fetched through the callback. Throws PatchFormatException.</summary>
        internal static PatchPackage ParseManifest(string json, Func<string, byte[]> readBlob)
        {
            JsonObject root;
            if (!Json.TryParseObject(json, out root)) throw new PatchFormatException(DamagedText, "manifest.json is not a JSON object");

            PatchPackage p = new PatchPackage();
            if (root.Has("format"))
            {
                object rawFormat = root.Get("format");
                if (!(rawFormat is long) || (long)rawFormat < 1) throw new PatchFormatException(DamagedText, "manifest has an unusable \"format\" number");
                if ((long)rawFormat > SupportedFormat)
                {
                    throw new PatchFormatException(TooNewText, "manifest is format " + ((long)rawFormat).ToString(CultureInfo.InvariantCulture)
                        + ", this build reads up to " + SupportedFormat.ToString(CultureInfo.InvariantCulture));
                }
                p.Format = (int)(long)rawFormat;
            }
            p.Version = root.GetString("patch", "") ?? "";
            if (!IsVersionText(p.Version)) throw new PatchFormatException(DamagedText, "manifest has no usable \"patch\" version");

            JsonObject b = root.GetObject("base");
            if (b != null)
            {
                p.BaseGame = b.GetString("game", "") ?? "";
                p.BaseRev = b.GetInt("rev", -1);
                p.BaseDolSha1 = OptionalSha(b.GetString("dol_sha1", ""), "base.dol_sha1");
            }
            if (p.BaseGame.Length > 0 && !string.Equals(p.BaseGame, Proto.GameId, StringComparison.Ordinal))
            {
                throw new PatchFormatException(DamagedText, "manifest is for another game: " + p.BaseGame);
            }
            if (b != null && b.Has("rev") && p.BaseRev != Proto.GameRevision)
            {
                throw new PatchFormatException(DamagedText, "manifest is for another disc revision");
            }
            JsonObject r = root.GetObject("result");
            if (r != null) p.ResultDolSha1 = OptionalSha(r.GetString("dol_sha1", ""), "result.dol_sha1");

            JsonArray ops = root.GetArray("ops");
            if (ops == null) throw new PatchFormatException(DamagedText, "manifest has no \"ops\" list");
            if (ops.Count > MaxOps) throw new PatchFormatException(DamagedText, "manifest has too many ops");
            for (int i = 0; i < ops.Count; i++)
            {
                JsonObject o = ops.GetObject(i);
                if (o == null) throw new PatchFormatException(DamagedText, "op " + i + " is not an object");
                p.Ops.Add(ParseOp(o, i, readBlob));
            }
            CheckNoOverlap(p.Ops);
            ParseFiles(root.GetArray("files"), p);
            return p;
        }

        /// <summary>
        /// The optional "files" list: size and whole-file SHA-1 before and after, one row per file
        /// the patch touches. When it is there it must cover every op, and its main.dol row must
        /// agree with base.dol_sha1 / result.dol_sha1.
        /// </summary>
        private static void ParseFiles(JsonArray files, PatchPackage p)
        {
            if (files == null) return;
            if (files.Count > MaxOps) throw new PatchFormatException(DamagedText, "manifest lists too many files");
            for (int i = 0; i < files.Count; i++)
            {
                string where = "files row " + i.ToString(CultureInfo.InvariantCulture);
                JsonObject f = files.GetObject(i);
                if (f == null) throw new PatchFormatException(DamagedText, where + " is not an object");
                PatchFileRow row = new PatchFileRow();
                row.Path = NormalizePath(f.GetString("path", ""), where);
                row.Size = f.Has("size") ? f.GetLong("size", -1) : -1;
                if (f.Has("size") && row.Size < 0) throw new PatchFormatException(DamagedText, where + " has no valid size");
                row.OldSha1 = (f.GetString("old_sha1", "") ?? "").ToLowerInvariant();
                row.NewSha1 = (f.GetString("new_sha1", "") ?? "").ToLowerInvariant();
                if (!Hashing.IsSha1Hex(row.OldSha1) || !Hashing.IsSha1Hex(row.NewSha1))
                {
                    throw new PatchFormatException(DamagedText, where + " has no valid old_sha1 / new_sha1");
                }
                if (p.FileRow(row.Path) != null) throw new PatchFormatException(DamagedText, where + " repeats " + row.Path);
                p.Files.Add(row);
            }
            if (p.Files.Count == 0) return;
            for (int i = 0; i < p.Ops.Count; i++)
            {
                if (p.FileRow(p.Ops[i].Path) == null)
                {
                    throw new PatchFormatException(DamagedText, "op " + i.ToString(CultureInfo.InvariantCulture) + " changes a file the \"files\" list does not name");
                }
            }
            PatchFileRow dol = p.FileRow("sys/main.dol");
            if (dol != null)
            {
                if (p.BaseDolSha1.Length > 0 && !Hashing.SameHex(dol.OldSha1, p.BaseDolSha1))
                {
                    throw new PatchFormatException(DamagedText, "the \"files\" row of sys/main.dol disagrees with base.dol_sha1");
                }
                if (p.ResultDolSha1.Length > 0 && !Hashing.SameHex(dol.NewSha1, p.ResultDolSha1))
                {
                    throw new PatchFormatException(DamagedText, "the \"files\" row of sys/main.dol disagrees with result.dol_sha1");
                }
            }
        }

        private static PatchOp ParseOp(JsonObject o, int index, Func<string, byte[]> readBlob)
        {
            string where = "op " + index.ToString(CultureInfo.InvariantCulture);
            PatchOp op = new PatchOp();
            op.Kind = o.GetString("op", "") ?? "";
            if (op.Kind != PatchOp.Edit && op.Kind != PatchOp.DolAddText)
            {
                // An op this build does not know: applying the rest would give a game nobody else has.
                throw new PatchFormatException(TooNewText, where + " has unknown kind \"" + op.Kind + "\"");
            }
            op.Path = NormalizePath(o.GetString("path", ""), where);
            op.BlobName = o.GetString("blob", "") ?? "";
            if (!IsBlobName(op.BlobName)) throw new PatchFormatException(DamagedText, where + " names no usable blob");
            op.Blob = readBlob(op.BlobName);
            if (op.Blob == null || op.Blob.Length == 0) throw new PatchFormatException(DamagedText, where + " has an empty blob");
            string blobSha = (o.GetString("new_sha1", "") ?? "").ToLowerInvariant();
            if (blobSha.Length > 0)
            {
                // The patch file's own check on its contents: caught before the game is touched.
                if (!Hashing.IsSha1Hex(blobSha)) throw new PatchFormatException(DamagedText, where + " has an unusable new_sha1");
                if (!Hashing.SameHex(blobSha, Hashing.Sha1Hex(op.Blob))) throw new PatchFormatException(DamagedText, where + " has a blob that does not match its new_sha1");
            }

            if (op.Kind == PatchOp.Edit)
            {
                object rawOffset = o.Get("offset");
                if (!(rawOffset is long) || (long)rawOffset < 0) throw new PatchFormatException(DamagedText, where + " has no valid offset");
                op.Offset = (long)rawOffset;
                op.OldSha1 = (o.GetString("old_sha1", "") ?? "").ToLowerInvariant();
                if (!Hashing.IsSha1Hex(op.OldSha1)) throw new PatchFormatException(DamagedText, where + " has no valid old_sha1");
                if (o.Has("len"))
                {
                    long len = o.GetLong("len", -1);
                    if (len != op.Blob.Length)
                    {
                        throw new PatchFormatException(DamagedText, where + " says len " + len + " but its blob is " + op.Blob.Length + " bytes");
                    }
                }
            }
            else
            {
                uint address;
                if (!TryReadAddress(o.Get("address"), out address)) throw new PatchFormatException(DamagedText, where + " has no valid address");
                op.Address = address;
                if (op.Blob.Length > DolFile.MaxNewSectionBytes) throw new PatchFormatException(DamagedText, where + " adds too much code");
            }
            return op;
        }

        /// <summary>
        /// Two edits of one file may not overlap: each must be recognisable on its own as "not yet
        /// applied" or "already applied" when an interrupted apply is resumed.
        /// </summary>
        private static void CheckNoOverlap(List<PatchOp> ops)
        {
            for (int i = 0; i < ops.Count; i++)
            {
                PatchOp a = ops[i];
                for (int k = i + 1; k < ops.Count; k++)
                {
                    PatchOp b = ops[k];
                    if (!string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase)) continue;
                    if (a.Kind == PatchOp.Edit && b.Kind == PatchOp.Edit)
                    {
                        if (a.Offset < b.Offset + b.Blob.Length && b.Offset < a.Offset + a.Blob.Length)
                        {
                            throw new PatchFormatException(DamagedText, "ops " + i + " and " + k + " change the same bytes");
                        }
                    }
                    else if (a.Kind == PatchOp.DolAddText && b.Kind == PatchOp.DolAddText)
                    {
                        if (a.Address == b.Address) throw new PatchFormatException(DamagedText, "ops " + i + " and " + k + " add code at the same address");
                    }
                    else
                    {
                        // An edit may not touch the DOL header that dol_add_text rewrites.
                        PatchOp edit = a.Kind == PatchOp.Edit ? a : b;
                        if (edit.Offset < DolFile.HeaderBytes)
                        {
                            throw new PatchFormatException(DamagedText, "an edit touches the program header that another op rewrites");
                        }
                    }
                }
            }
        }

        /// <summary>
        /// A path inside the game folder: relative, forward or back slashes, no "..", no drive, no
        /// odd characters. Returned with forward slashes.
        /// </summary>
        internal static string NormalizePath(string raw, string where)
        {
            string p = (raw ?? "").Replace('\\', '/');
            if (p.Length == 0 || p.Length > 240) throw new PatchFormatException(DamagedText, where + " has no usable path");
            if (p[0] == '/' || p.IndexOf(':') >= 0) throw new PatchFormatException(DamagedText, where + " has an absolute path");
            string[] parts = p.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal))
                {
                    throw new PatchFormatException(DamagedText, where + " has a path that leaves the game folder");
                }
                for (int k = 0; k < part.Length; k++)
                {
                    char c = part[k];
                    if (c < 0x20 || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*')
                    {
                        throw new PatchFormatException(DamagedText, where + " has a path with characters Windows does not allow");
                    }
                }
            }
            string top = parts[0].ToLowerInvariant();
            if (top != "sys" && top != "files") throw new PatchFormatException(DamagedText, where + " must change something under sys/ or files/");
            return p;
        }

        private static bool TryReadAddress(object value, out uint address)
        {
            address = 0;
            if (value is long)
            {
                long l = (long)value;
                if (l < 0 || l > uint.MaxValue) return false;
                address = (uint)l;
                return true;
            }
            string s = value as string;
            if (string.IsNullOrEmpty(s)) return false;
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return uint.TryParse(s.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out address);
            }
            return uint.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out address);
        }

        private static string OptionalSha(string text, string what)
        {
            string s = (text ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return "";
            if (!Hashing.IsSha1Hex(s)) throw new PatchFormatException(DamagedText, what + " is not a SHA-1");
            return s;
        }

        /// <summary>A blob is always "blobs/&lt;name&gt;": two parts, nothing that could point elsewhere in the zip.</summary>
        internal static bool IsBlobName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 200) return false;
            if (!name.StartsWith("blobs/", StringComparison.Ordinal)) return false;
            string rest = name.Substring(6);
            if (rest.Length == 0 || rest == "." || rest == "..") return false;
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                if (c < 0x20 || c == '/' || c == '\\' || c == ':') return false;
            }
            return true;
        }

        internal static bool IsVersionText(string v)
        {
            if (string.IsNullOrEmpty(v) || v.Length > 32) return false;
            for (int i = 0; i < v.Length; i++)
            {
                char c = v[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '.' || c == '-' || c == '_' || c == '+';
                if (!ok) return false;
            }
            return true;
        }

        private static ZipArchiveEntry FindEntry(ZipArchive zip, string name)
        {
            string want = (name ?? "").Replace('\\', '/');
            foreach (ZipArchiveEntry e in zip.Entries)
            {
                if (string.Equals(e.FullName.Replace('\\', '/'), want, StringComparison.Ordinal)) return e;
            }
            return null;
        }

        private static byte[] ReadEntry(ZipArchiveEntry entry, int maxBytes)
        {
            if (entry.Length > maxBytes) throw new PatchFormatException(DamagedText, "an entry in the patch file is too large: " + entry.FullName);
            using (Stream s = entry.Open())
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += n;
                    if (total > maxBytes) throw new PatchFormatException(DamagedText, "an entry in the patch file is too large: " + entry.FullName);
                    ms.Write(buffer, 0, n);
                }
                return ms.ToArray();
            }
        }
    }

    /// <summary>One row of the manifest's "files" list: a whole game file before and after the patch.</summary>
    internal sealed class PatchFileRow
    {
        public string Path = "";
        /// <summary>Size in bytes (an edit never changes it), or -1 when the manifest does not say.</summary>
        public long Size = -1;
        public string OldSha1 = "";
        public string NewSha1 = "";
    }

    /// <summary>
    /// The one thing done to a GameCube program file (DOL) beyond byte edits: adding a new code
    /// section. Header layout (all big-endian): 7 text + 11 data file offsets at 0x00, their load
    /// addresses at 0x48, their sizes at 0x90, BSS address 0xD8, BSS size 0xDC, entry point 0xE0.
    /// </summary>
    internal static class DolFile
    {
        public const int HeaderBytes = 0x100;
        public const int TextSections = 7;
        public const int AllSections = 18;
        public const int MaxNewSectionBytes = 4 * 1024 * 1024;
        private const int Align = 0x20;

        public enum AddResult
        {
            Added,
            AlreadyThere
        }

        /// <summary>
        /// Appends 'code' (zero-padded to 32 bytes) to the file and points the first unused text
        /// section at it. Refuses an address that is unaligned, outside the console's memory, or
        /// overlapping any existing section or the BSS. Throws InvalidDataException with a reason
        /// when it cannot be done.
        /// </summary>
        public static AddResult AddTextSection(Stream dol, uint address, byte[] code)
        {
            if (code == null || code.Length == 0 || code.Length > MaxNewSectionBytes) throw new InvalidDataException("new code has an impossible size");
            if (dol.Length < HeaderBytes) throw new InvalidDataException("the program file is too short to be a DOL");
            byte[] header = new byte[HeaderBytes];
            dol.Position = 0;
            ReadExact(dol, header, HeaderBytes);

            int padded = (code.Length + Align - 1) / Align * Align;
            byte[] body = new byte[padded];
            Buffer.BlockCopy(code, 0, body, 0, code.Length);

            if ((address & 3) != 0) throw new InvalidDataException("the address for the new code is not a multiple of 4");
            if (address < 0x80003100u || (ulong)address + (ulong)padded > 0x81800000ul)
            {
                throw new InvalidDataException("the address for the new code is outside the console's memory");
            }

            int freeSlot = -1;
            for (int i = 0; i < AllSections; i++)
            {
                uint off = Bytes.ReadU32(header, i * 4);
                uint addr = Bytes.ReadU32(header, 0x48 + i * 4);
                uint size = Bytes.ReadU32(header, 0x90 + i * 4);
                if (size == 0)
                {
                    if (i < TextSections && freeSlot < 0 && off == 0 && addr == 0) freeSlot = i;
                    continue;
                }
                if (i < TextSections && addr == address && size == (uint)padded && (long)off + padded <= dol.Length)
                {
                    byte[] existing = new byte[padded];
                    dol.Position = off;
                    ReadExact(dol, existing, padded);
                    if (Bytes.Same(existing, 0, body, 0, padded)) return AddResult.AlreadyThere;
                }
                if (Overlaps(address, (uint)padded, addr, size))
                {
                    throw new InvalidDataException("the new code would overlap part of the game already in memory");
                }
            }
            uint bssAddr = Bytes.ReadU32(header, 0xD8);
            uint bssSize = Bytes.ReadU32(header, 0xDC);
            if (bssSize != 0 && Overlaps(address, (uint)padded, bssAddr, bssSize))
            {
                throw new InvalidDataException("the new code would overlap the game's working memory");
            }
            if (freeSlot < 0) throw new InvalidDataException("the program file has no unused code section left");

            long newOffset = (dol.Length + Align - 1) / Align * Align;
            if (newOffset + padded > uint.MaxValue) throw new InvalidDataException("the program file would become too large");
            dol.Position = dol.Length;
            while (dol.Position < newOffset) dol.WriteByte(0);
            dol.Write(body, 0, padded);

            Bytes.WriteU32(header, freeSlot * 4, (uint)newOffset);
            Bytes.WriteU32(header, 0x48 + freeSlot * 4, address);
            Bytes.WriteU32(header, 0x90 + freeSlot * 4, (uint)padded);
            dol.Position = 0;
            dol.Write(header, 0, HeaderBytes);
            return AddResult.Added;
        }

        private static bool Overlaps(uint a, uint aSize, uint b, uint bSize)
        {
            ulong aEnd = (ulong)a + aSize;
            ulong bEnd = (ulong)b + bSize;
            return a < bEnd && b < aEnd;
        }

        internal static void ReadExact(Stream s, byte[] buffer, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = s.Read(buffer, done, count - done);
                if (n <= 0) throw new EndOfStreamException("unexpected end of file");
                done += n;
            }
        }
    }
}
