using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Ddo
{
    /// <summary>
    /// Room code = the host's internet address, scrambled (DESIGN 7.3, CONTRACTS.md section 2).
    /// 60 bits -> 12 characters of Base32.Alphabet, shown as ABCD-EFGH-JKMN.
    ///
    ///   value48 = IPv4 (32 bits, first octet highest) | port offset from 47820 (4 bits) | room bits (12 bits)
    ///   check12 = (Mix(value48) xor 0xDD0) and 0xFFF
    ///   raw60   = value48 * 4096 + check12
    ///   code60  = raw60 * 0x9E3779B97F4A7C15 mod 2^60
    ///   characters: 5 bits each, most significant first.
    ///
    /// A room code contains the host's IP address. It must never be written to a log.
    /// </summary>
    public static class RoomCode
    {
        public const int Length = 12;
        private const ulong Mask60 = (1UL << 60) - 1;
        private const ulong Multiplier = 0x9E3779B97F4A7C15UL;
        private static readonly ulong Inverse = ComputeInverse(Multiplier);

        /// <summary>True if this endpoint fits in a code: IPv4 and port 47820..47835.</summary>
        public static bool CanEncode(IPEndPoint publicEndPoint)
        {
            if (publicEndPoint == null) return false;
            if (publicEndPoint.Address.AddressFamily != AddressFamily.InterNetwork) return false;
            int offset = publicEndPoint.Port - Proto.OverlayPortFirst;
            return offset >= 0 && offset < Proto.RoomCodePortSpan;
        }

        /// <summary>The 12 characters without dashes. Throws ArgumentException if the endpoint does not fit.</summary>
        public static string Encode(IPEndPoint publicEndPoint, int roomBits)
        {
            if (!CanEncode(publicEndPoint)) throw new ArgumentException("This address and port do not fit in a room code.");
            if (roomBits < 0 || roomBits > 0xFFF) throw new ArgumentOutOfRangeException("roomBits");
            byte[] ip = publicEndPoint.Address.GetAddressBytes();
            ulong ip32 = Bytes.ReadU32(ip, 0);
            ulong offset = (ulong)(publicEndPoint.Port - Proto.OverlayPortFirst);
            ulong value48 = (ip32 << 16) | (offset << 12) | (uint)roomBits;
            ulong raw60 = (value48 << 12) | CheckBits(value48);
            ulong code60 = unchecked(raw60 * Multiplier) & Mask60;
            StringBuilder sb = new StringBuilder(Length);
            for (int i = 0; i < Length; i++)
            {
                sb.Append(Base32.Alphabet[(int)((code60 >> (55 - 5 * i)) & 31)]);
            }
            return sb.ToString();
        }

        /// <summary>"ABCDEFGHJKMN" -> "ABCD-EFGH-JKMN". Shorter text (while typing) is grouped the same way.</summary>
        public static string Format(string code)
        {
            string clean = Normalize(code);
            StringBuilder sb = new StringBuilder(clean.Length + 2);
            for (int i = 0; i < clean.Length; i++)
            {
                if (i > 0 && i % 4 == 0) sb.Append('-');
                sb.Append(clean[i]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// What the player typed, cleaned: upper case, O -> 0, I and L -> 1, U -> V, everything that
        /// is not a code character (spaces, dashes, punctuation) removed. Not length-checked.
        /// </summary>
        public static string Normalize(string typed)
        {
            if (typed == null) return "";
            StringBuilder sb = new StringBuilder(typed.Length);
            for (int i = 0; i < typed.Length; i++)
            {
                int v = Base32.ValueOf(typed[i]);
                if (v >= 0) sb.Append(Base32.Alphabet[v]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Reads a typed or pasted code. False if it is not 12 code characters or the check bits are
        /// wrong. target.EndPoints holds the host's internet endpoint, or is empty when the code was
        /// made without one (address 0.0.0.0: a room that can only be found on the home network).
        /// </summary>
        public static bool TryDecode(string text, out JoinTarget target)
        {
            target = null;
            string clean = Normalize(text);
            if (clean.Length != Length) return false;
            ulong code60 = 0;
            for (int i = 0; i < Length; i++)
            {
                code60 = (code60 << 5) | (uint)Base32.Alphabet.IndexOf(clean[i]);
            }
            ulong raw60 = unchecked(code60 * Inverse) & Mask60;
            ulong value48 = raw60 >> 12;
            if ((raw60 & 0xFFF) != CheckBits(value48)) return false;

            uint ip32 = (uint)(value48 >> 16);
            int offset = (int)((value48 >> 12) & 0xF);
            int roomBits = (int)(value48 & 0xFFF);
            JoinTarget t = new JoinTarget();
            t.RoomBits = roomBits;
            if (ip32 != 0)
            {
                byte[] ip = new byte[4];
                Bytes.WriteU32(ip, 0, ip32);
                t.EndPoints = new IPEndPoint[] { new IPEndPoint(new IPAddress(ip), Proto.OverlayPortFirst + offset) };
            }
            target = t;
            return true;
        }

        /// <summary>12 random bits from the system's secure random generator.</summary>
        public static int NewRoomBits()
        {
            byte[] two = new byte[2];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(two);
            }
            return ((two[0] << 8) | two[1]) & 0xFFF;
        }

        private static ulong CheckBits(ulong value48)
        {
            ulong x = value48;
            x ^= x >> 23;
            x = unchecked(x * 0x2127599BF4325C37UL);
            x ^= x >> 47;
            return (x ^ 0xDD0UL) & 0xFFF;
        }

        private static ulong ComputeInverse(ulong odd)
        {
            // Newton's method for the inverse modulo 2^64; each round doubles the number of correct bits.
            ulong x = odd;
            for (int i = 0; i < 6; i++)
            {
                x = unchecked(x * (2UL - odd * x));
            }
            return x;
        }
    }

    /// <summary>
    /// The long invite: "DDO1:" + Base32 of
    ///   byte 0      format = 1
    ///   bytes 1-2   room bits (big-endian, 0-4095)
    ///   byte 3      number of endpoints n (1-5)
    ///   n x 6 bytes IPv4 (4) + port (2, big-endian). The first is the host's internet endpoint,
    ///               or 0.0.0.0:0 if unknown; the rest are its home-network endpoints.
    ///   last 2      CRC-16/CCITT-FALSE of everything before it (big-endian)
    /// An invite contains the host's IP addresses. It must never be written to a log.
    /// </summary>
    public static class Invite
    {
        public const string Prefix = "DDO1:";
        public const int MaxEndPoints = 5;

        /// <param name="publicEndPoint">May be null (unknown).</param>
        /// <param name="lanEndPoints">May be null or empty. Only the first four IPv4 entries are used.</param>
        public static string Encode(int roomBits, IPEndPoint publicEndPoint, IPEndPoint[] lanEndPoints)
        {
            if (roomBits < 0 || roomBits > 0xFFF) throw new ArgumentOutOfRangeException("roomBits");
            List<IPEndPoint> list = new List<IPEndPoint>();
            if (publicEndPoint != null && publicEndPoint.Address.AddressFamily == AddressFamily.InterNetwork)
            {
                list.Add(publicEndPoint);
            }
            else
            {
                list.Add(new IPEndPoint(IPAddress.Any, 0));
            }
            if (lanEndPoints != null)
            {
                for (int i = 0; i < lanEndPoints.Length && list.Count < MaxEndPoints; i++)
                {
                    IPEndPoint ep = lanEndPoints[i];
                    if (ep != null && ep.Address.AddressFamily == AddressFamily.InterNetwork) list.Add(ep);
                }
            }
            byte[] data = new byte[4 + 6 * list.Count + 2];
            data[0] = 1;
            Bytes.WriteU16(data, 1, roomBits);
            data[3] = (byte)list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                byte[] ip = list[i].Address.GetAddressBytes();
                Buffer.BlockCopy(ip, 0, data, 4 + 6 * i, 4);
                Bytes.WriteU16(data, 4 + 6 * i + 4, list[i].Port);
            }
            Bytes.WriteU16(data, data.Length - 2, Bytes.Crc16(data, 0, data.Length - 2));
            return Prefix + Base32.Encode(data);
        }

        /// <summary>True if the text has the invite prefix (any case, 0 for O accepted) before its first ':'.</summary>
        public static bool LooksLikeInvite(string text)
        {
            return SplitPrefix(text) != null;
        }

        /// <summary>Reads a pasted invite. Spaces and line breaks inside it are ignored. False if damaged.</summary>
        public static bool TryDecode(string text, out JoinTarget target)
        {
            target = null;
            string body = SplitPrefix(text);
            if (body == null) return false;
            byte[] data = Base32.Decode(body);
            if (data == null || data.Length < 12) return false;
            if (data[0] != 1) return false;
            int count = data[3];
            if (count < 1 || count > MaxEndPoints) return false;
            int length = 4 + 6 * count + 2;
            if (data.Length != length) return false;
            if (Bytes.ReadU16(data, length - 2) != Bytes.Crc16(data, 0, length - 2)) return false;
            int roomBits = Bytes.ReadU16(data, 1);
            if (roomBits > 0xFFF) return false;

            List<IPEndPoint> list = new List<IPEndPoint>();
            for (int i = 0; i < count; i++)
            {
                byte[] ip = Bytes.Slice(data, 4 + 6 * i, 4);
                int port = Bytes.ReadU16(data, 4 + 6 * i + 4);
                if (port == 0 || Bytes.ReadU32(ip, 0) == 0) continue;
                list.Add(new IPEndPoint(new IPAddress(ip), port));
            }
            JoinTarget t = new JoinTarget();
            t.RoomBits = roomBits;
            t.EndPoints = list.ToArray();
            target = t;
            return true;
        }

        private static string SplitPrefix(string text)
        {
            if (text == null) return null;
            string trimmed = text.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon != 4) return null;
            string head = trimmed.Substring(0, 4).ToUpperInvariant();
            if (head != "DDO1" && head != "DD01") return null;
            return trimmed.Substring(5);
        }
    }

    /// <summary>Whatever the player typed or pasted into "Join a room": a room code or an invite.</summary>
    public static class JoinText
    {
        /// <summary>False with a plain-English problem if the text is neither a valid code nor a valid invite.</summary>
        public static bool TryParse(string text, out JoinTarget target, out string problem)
        {
            problem = null;
            target = null;
            if (text == null || text.Trim().Length == 0)
            {
                problem = Texts.EnterCode;
                return false;
            }
            if (Invite.LooksLikeInvite(text))
            {
                if (Invite.TryDecode(text, out target)) return true;
                problem = Texts.BadInvite;
                return false;
            }
            if (RoomCode.TryDecode(text, out target))
            {
                // Twelve typed characters must never make this PC send to its own home network or to
                // a reserved address: such a code is a typo that slipped past the check bits. Only the
                // long invite may carry home-network addresses. (No endpoint at all = a
                // home-network-only code, found through the home-network search.)
                bool internetOnly = true;
                for (int i = 0; i < target.EndPoints.Length; i++)
                {
                    if (target.EndPoints[i] == null || !NetText.IsInternet(target.EndPoints[i].Address)) internetOnly = false;
                }
                if (internetOnly) return true;
                target = null;
            }
            problem = Texts.BadCode;
            return false;
        }
    }

    /// <summary>"a.b.c.d:port" text for endpoints inside room messages. NEVER use for logging or display.</summary>
    public static class EndPointText
    {
        public static string ToWire(IPEndPoint endPoint)
        {
            if (endPoint == null) return "";
            return endPoint.Address.ToString() + ":" + endPoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Null if the text is not an IPv4 address, a colon and a port 1-65535.</summary>
        public static IPEndPoint FromWire(string text)
        {
            if (text == null) return null;
            int colon = text.LastIndexOf(':');
            if (colon <= 0 || colon == text.Length - 1) return null;
            IPAddress address;
            int port;
            if (!IPAddress.TryParse(text.Substring(0, colon), out address)) return null;
            if (address.AddressFamily != AddressFamily.InterNetwork) return null;
            if (!int.TryParse(text.Substring(colon + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out port)) return null;
            if (port < 1 || port > 65535) return null;
            return new IPEndPoint(address, port);
        }
    }
}
