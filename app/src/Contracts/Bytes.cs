using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Ddo
{
    /// <summary>Byte helpers shared by every package. All multi-byte numbers on our wires are big-endian.</summary>
    public static class Bytes
    {
        public static int ReadU16(byte[] b, int o)
        {
            return (b[o] << 8) | b[o + 1];
        }

        public static uint ReadU32(byte[] b, int o)
        {
            return ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
        }

        public static ulong ReadU64(byte[] b, int o)
        {
            return ((ulong)ReadU32(b, o) << 32) | ReadU32(b, o + 4);
        }

        public static void WriteU16(byte[] b, int o, int value)
        {
            b[o] = (byte)(value >> 8);
            b[o + 1] = (byte)value;
        }

        public static void WriteU32(byte[] b, int o, uint value)
        {
            b[o] = (byte)(value >> 24);
            b[o + 1] = (byte)(value >> 16);
            b[o + 2] = (byte)(value >> 8);
            b[o + 3] = (byte)value;
        }

        public static void WriteU64(byte[] b, int o, ulong value)
        {
            WriteU32(b, o, (uint)(value >> 32));
            WriteU32(b, o + 4, (uint)value);
        }

        public static bool Same(byte[] a, int aOffset, byte[] b, int bOffset, int count)
        {
            if (a == null || b == null) return false;
            if (aOffset < 0 || bOffset < 0 || aOffset + count > a.Length || bOffset + count > b.Length) return false;
            for (int i = 0; i < count; i++)
            {
                if (a[aOffset + i] != b[bOffset + i]) return false;
            }
            return true;
        }

        /// <summary>Comparison that takes the same time whether or not the bytes match. Use for authentication tags.</summary>
        public static bool SameConstantTime(byte[] a, int aOffset, byte[] b, int bOffset, int count)
        {
            if (a == null || b == null) return false;
            if (aOffset < 0 || bOffset < 0 || aOffset + count > a.Length || bOffset + count > b.Length) return false;
            int diff = 0;
            for (int i = 0; i < count; i++) diff |= a[aOffset + i] ^ b[bOffset + i];
            return diff == 0;
        }

        public static byte[] Slice(byte[] b, int offset, int count)
        {
            byte[] r = new byte[count];
            Buffer.BlockCopy(b, offset, r, 0, count);
            return r;
        }

        /// <summary>Lower-case hex, no separators.</summary>
        public static string ToHex(byte[] b)
        {
            if (b == null) return "";
            StringBuilder sb = new StringBuilder(b.Length * 2);
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
            return sb.ToString();
        }

        /// <summary>Accepts upper or lower case; ignores spaces, ':' and '-'. Throws FormatException.</summary>
        public static byte[] FromHex(string hex)
        {
            if (hex == null) throw new FormatException("hex text is null");
            StringBuilder clean = new StringBuilder(hex.Length);
            for (int i = 0; i < hex.Length; i++)
            {
                char c = hex[i];
                if (c == ' ' || c == ':' || c == '-') continue;
                clean.Append(c);
            }
            if (clean.Length % 2 != 0) throw new FormatException("hex text has an odd number of digits");
            byte[] r = new byte[clean.Length / 2];
            for (int i = 0; i < r.Length; i++)
            {
                r[i] = (byte)((HexDigit(clean[i * 2]) << 4) | HexDigit(clean[i * 2 + 1]));
            }
            return r;
        }

        private static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            throw new FormatException("not a hex digit: " + c);
        }

        /// <summary>SHA-1 as 40 lower-case hex characters. Used for file fingerprints only, not for security.</summary>
        public static string Sha1Hex(byte[] data)
        {
            using (SHA1 sha = SHA1.Create())
            {
                return ToHex(sha.ComputeHash(data));
            }
        }

        public static string Sha1HexOfFile(string path)
        {
            using (SHA1 sha = SHA1.Create())
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                return ToHex(sha.ComputeHash(stream));
            }
        }

        /// <summary>CRC-16/CCITT-FALSE: polynomial 0x1021, start 0xFFFF, no reflection, no final xor. "123456789" gives 0x29B1.</summary>
        public static int Crc16(byte[] data, int offset, int count)
        {
            int crc = 0xFFFF;
            for (int i = 0; i < count; i++)
            {
                crc ^= data[offset + i] << 8;
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((crc & 0x8000) != 0) crc = ((crc << 1) ^ 0x1021) & 0xFFFF;
                    else crc = (crc << 1) & 0xFFFF;
                }
            }
            return crc;
        }
    }

    /// <summary>
    /// The 32-character alphabet used for room codes and invites: digits and capitals without I, L, O, U.
    /// Reading is forgiving: O is 0, I and L are 1, U is V, case is ignored.
    /// </summary>
    public static class Base32
    {
        public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        /// <summary>Value 0-31 of a character, or -1 if it is not part of the alphabet (after forgiving substitutions).</summary>
        public static int ValueOf(char c)
        {
            if (c >= 'a' && c <= 'z') c = (char)(c - 32);
            if (c == 'O') c = '0';
            else if (c == 'I' || c == 'L') c = '1';
            else if (c == 'U') c = 'V';
            return Alphabet.IndexOf(c);
        }

        /// <summary>5 bits per character, most significant bit first; the last character is padded with zero bits.</summary>
        public static string Encode(byte[] data)
        {
            StringBuilder sb = new StringBuilder((data.Length * 8 + 4) / 5);
            int acc = 0;
            int bits = 0;
            for (int i = 0; i < data.Length; i++)
            {
                acc = (acc << 8) | data[i];
                bits += 8;
                while (bits >= 5)
                {
                    sb.Append(Alphabet[(acc >> (bits - 5)) & 31]);
                    bits -= 5;
                }
                acc &= (1 << bits) - 1;
            }
            if (bits > 0) sb.Append(Alphabet[(acc << (5 - bits)) & 31]);
            return sb.ToString();
        }

        /// <summary>
        /// Reverse of Encode. Characters outside the alphabet (spaces, dashes, line breaks, punctuation)
        /// are skipped. Returns null if fewer than one whole byte was found.
        /// </summary>
        public static byte[] Decode(string text)
        {
            if (text == null) return null;
            MemoryStream ms = new MemoryStream();
            int acc = 0;
            int bits = 0;
            for (int i = 0; i < text.Length; i++)
            {
                int v = ValueOf(text[i]);
                if (v < 0) continue;
                acc = (acc << 5) | v;
                bits += 5;
                if (bits >= 8)
                {
                    ms.WriteByte((byte)((acc >> (bits - 8)) & 0xFF));
                    bits -= 8;
                }
                acc &= (1 << bits) - 1;
            }
            if (ms.Length == 0) return null;
            return ms.ToArray();
        }
    }
}
