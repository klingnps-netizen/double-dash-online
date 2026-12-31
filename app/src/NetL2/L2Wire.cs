using System;

namespace Ddo.NetL2
{
    /// <summary>See L2Wire.ReadAnnouncement.</summary>
    internal enum Announcement { None = 0, Here = 1, Leaving = 2 }

    /// <summary>
    /// Offsets, constants and bounds-checked readers for the few protocols the game uses:
    /// Ethernet II, ARP, IPv4, UDP, TCP. Every reader checks its bounds; nothing here throws on
    /// short or odd input.
    /// </summary>
    internal static class L2Wire
    {
        public const int EthHeaderBytes = 14;
        public const int EtherTypeIpv4 = 0x0800;
        public const int EtherTypeArp = 0x0806;
        /// <summary>Race messages between apps (RaceSite). A number set aside for private use; no game ever sees such a frame.</summary>
        public const int EtherTypeRace = 0x88B5;
        public const int ArpFrameBytes = 42;
        public const int MinIpv4FrameBytes = 34;

        public const int IpProtoIgmp = 2;
        public const int IpProtoTcp = 6;
        public const int IpProtoUdp = 17;

        public const int DhcpServerPort = 67;
        public const int DhcpClientPort = 68;

        // Offsets inside an Ethernet frame.
        public const int EthDst = 0;
        public const int EthSrc = 6;
        public const int EthType = 12;

        public const int ArpHardwareType = 14;
        public const int ArpProtocolType = 16;
        public const int ArpHardwareSize = 18;
        public const int ArpProtocolSize = 19;
        public const int ArpOperation = 20;
        public const int ArpSenderMac = 22;
        public const int ArpSenderIp = 28;
        public const int ArpTargetMac = 32;
        public const int ArpTargetIp = 38;

        public const int IpStart = 14;
        public const int IpTotalLength = 16;
        public const int IpFlagsFragment = 20;
        public const int IpProtocol = 23;
        public const int IpChecksum = 24;
        public const int IpSrc = 26;
        public const int IpDst = 30;

        public static int U16(byte[] b, int o)
        {
            return (b[o] << 8) | b[o + 1];
        }

        public static bool Is(byte[] b, int o, byte b0, byte b1, byte b2, byte b3)
        {
            return b[o] == b0 && b[o + 1] == b1 && b[o + 2] == b2 && b[o + 3] == b3;
        }

        public static bool IsZero4(byte[] b, int o)
        {
            return b[o] == 0 && b[o + 1] == 0 && b[o + 2] == 0 && b[o + 3] == 0;
        }

        public static bool IsLinkLocalIp(byte[] b, int o)
        {
            return b != null && o >= 0 && o + 4 <= b.Length && b[o] == 169 && b[o + 1] == 254;
        }

        /// <summary>True when the ARP part of a frame is well formed: Ethernet/IPv4 ARP, request or reply.</summary>
        public static bool IsWellFormedArp(byte[] f)
        {
            if (f == null || f.Length < ArpFrameBytes) return false;
            if (U16(f, ArpHardwareType) != 1) return false;
            if (U16(f, ArpProtocolType) != EtherTypeIpv4) return false;
            if (f[ArpHardwareSize] != 6 || f[ArpProtocolSize] != 4) return false;
            int op = U16(f, ArpOperation);
            return op == 1 || op == 2;
        }

        /// <summary>
        /// Reads the IPv4 header of an Ethernet frame. False when the header is malformed
        /// (CONTRACTS.md 8.1: too short, wrong version, header length under 20 or outside the frame,
        /// total length larger than the frame or smaller than the header).
        /// </summary>
        public static bool TryReadIpv4(byte[] f, out Ipv4Info info)
        {
            info = new Ipv4Info();
            if (f == null || f.Length < MinIpv4FrameBytes) return false;
            if ((f[IpStart] >> 4) != 4) return false;
            int headerLength = (f[IpStart] & 0x0F) * 4;
            if (headerLength < 20 || IpStart + headerLength > f.Length) return false;
            int totalLength = U16(f, IpTotalLength);
            if (totalLength > f.Length - EthHeaderBytes || totalLength < headerLength) return false;

            int fragment = U16(f, IpFlagsFragment);
            info.IsFragment = (fragment & 0x2000) != 0 || (fragment & 0x1FFF) != 0;
            info.Protocol = f[IpProtocol];
            info.L4 = IpStart + headerLength;
            info.End = IpStart + totalLength;
            info.SourcePort = -1;
            info.DestinationPort = -1;
            info.TcpHeaderLength = 0;

            // Ports are only meaningful in the first (here: only) fragment.
            if (!info.IsFragment)
            {
                if (info.Protocol == IpProtoUdp && info.L4 + 8 <= info.End)
                {
                    info.SourcePort = U16(f, info.L4);
                    info.DestinationPort = U16(f, info.L4 + 2);
                    info.TransportOk = true;
                }
                else if (info.Protocol == IpProtoTcp && info.L4 + 20 <= info.End)
                {
                    int dataOffset = (f[info.L4 + 12] >> 4) * 4;
                    if (dataOffset >= 20 && info.L4 + dataOffset <= info.End)
                    {
                        info.SourcePort = U16(f, info.L4);
                        info.DestinationPort = U16(f, info.L4 + 2);
                        info.TcpHeaderLength = dataOffset;
                        info.TransportOk = true;
                    }
                }
            }
            return true;
        }

        /// <summary>True for an IPv4 UDP frame with the given ports (either may be -1 for "any").</summary>
        public static bool IsUdp(byte[] f, int sourcePort, int destinationPort)
        {
            if (f == null || f.Length < MinIpv4FrameBytes) return false;
            if (U16(f, EthType) != EtherTypeIpv4) return false;
            Ipv4Info ip;
            if (!TryReadIpv4(f, out ip)) return false;
            if (ip.Protocol != IpProtoUdp || !ip.TransportOk) return false;
            if (sourcePort >= 0 && ip.SourcePort != sourcePort) return false;
            if (destinationPort >= 0 && ip.DestinationPort != destinationPort) return false;
            return true;
        }

        /// <summary>True for a UDP datagram to or from the game's data port (26512).</summary>
        public static bool IsGameData(byte[] f)
        {
            if (f == null || f.Length < MinIpv4FrameBytes) return false;
            if (U16(f, EthType) != EtherTypeIpv4) return false;
            Ipv4Info ip;
            if (!TryReadIpv4(f, out ip)) return false;
            if (ip.Protocol != IpProtoUdp || !ip.TransportOk) return false;
            return ip.SourcePort == Proto.GameDataPort || ip.DestinationPort == Proto.GameDataPort;
        }

        /// <summary>
        /// What a console tells all others about itself while it looks for them (SSDP, UDP port 1900): it is there, or
        /// it is leaving. The game says the first in the opening seconds of its search only, and the second whenever
        /// its player leaves Online Race or an error ends it.
        /// </summary>
        public static Announcement ReadAnnouncement(byte[] f)
        {
            if (!IsUdp(f, -1, Proto.GameDiscoveryPort)) return Announcement.None;
            Ipv4Info ip;
            if (!TryReadIpv4(f, out ip)) return Announcement.None;
            int from = ip.L4 + 8;
            int end = Math.Min(ip.End, ip.L4 + U16(f, ip.L4 + 4));
            if (end <= from) return Announcement.None;
            string text = System.Text.Encoding.ASCII.GetString(f, from, end - from);
            if (!text.StartsWith("NOTIFY ", StringComparison.Ordinal)) return Announcement.None;
            if (text.IndexOf("ssdp:byebye", StringComparison.OrdinalIgnoreCase) >= 0) return Announcement.Leaving;
            return text.IndexOf("ssdp:alive", StringComparison.OrdinalIgnoreCase) >= 0 ? Announcement.Here : Announcement.None;
        }

        /// <summary>A UDP frame on the game's data port from one seat to another (addresses by last byte = slot + 1).</summary>
        public static byte[] GameDataFrame(byte from, byte to, byte[] payload)
        {
            byte[] f = new byte[EthHeaderBytes + 28 + payload.Length];
            Buffer.BlockCopy(SlotAddress.Mac(to - 1), 0, f, EthDst, 6);
            Buffer.BlockCopy(SlotAddress.Mac(from - 1), 0, f, EthSrc, 6);
            Set16(f, EthType, EtherTypeIpv4);
            f[IpStart] = 0x45;
            Set16(f, IpTotalLength, 28 + payload.Length);
            f[IpStart + 8] = 64;
            f[IpProtocol] = IpProtoUdp;
            f[IpSrc] = f[IpDst] = 10;
            f[IpSrc + 1] = f[IpDst + 1] = 77;
            f[IpSrc + 2] = f[IpDst + 2] = 1;
            f[IpSrc + 3] = from;
            f[IpDst + 3] = to;
            Set16(f, IpChecksum, InternetChecksum(f, IpStart, 20));
            Set16(f, 34, Proto.GameDataPort);
            Set16(f, 36, Proto.GameDataPort);
            Set16(f, 38, 8 + payload.Length);
            Buffer.BlockCopy(payload, 0, f, 42, payload.Length);
            int sum = TransportChecksum(f, IpSrc, IpDst, IpProtoUdp, 34, 8 + payload.Length);
            Set16(f, 40, sum == 0 ? 0xFFFF : sum);
            return f;
        }

        private static void Set16(byte[] b, int o, int v)
        {
            b[o] = (byte)(v >> 8);
            b[o + 1] = (byte)v;
        }

        /// <summary>Ones-complement sum of 16-bit words (not yet folded or inverted).</summary>
        public static uint Sum16(byte[] b, int offset, int count, uint start)
        {
            uint sum = start;
            int end = offset + count;
            int i = offset;
            while (i + 1 < end)
            {
                sum += (uint)((b[i] << 8) | b[i + 1]);
                i += 2;
            }
            if (i < end) sum += (uint)(b[i] << 8);
            return sum;
        }

        public static int Fold(uint sum)
        {
            while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
            return (int)sum;
        }

        /// <summary>The Internet checksum of a byte range (the value to store in the header).</summary>
        public static int InternetChecksum(byte[] b, int offset, int count)
        {
            return ~Fold(Sum16(b, offset, count, 0)) & 0xFFFF;
        }

        /// <summary>
        /// UDP or TCP checksum over the IPv4 pseudo-header and the segment. The checksum field itself
        /// must be zero in the buffer (or the result is the verification value, 0 when correct).
        /// </summary>
        public static int TransportChecksum(byte[] f, int ipSrcOffset, int ipDstOffset, int protocol, int l4, int length)
        {
            uint sum = 0;
            sum = Sum16(f, ipSrcOffset, 4, sum);
            sum = Sum16(f, ipDstOffset, 4, sum);
            sum += (uint)protocol;
            sum += (uint)length;
            sum = Sum16(f, l4, length, sum);
            return ~Fold(sum) & 0xFFFF;
        }
    }

    /// <summary>What L2Wire.TryReadIpv4 found. Offsets are from the start of the Ethernet frame.</summary>
    internal struct Ipv4Info
    {
        public int Protocol;
        /// <summary>Start of the UDP / TCP header.</summary>
        public int L4;
        /// <summary>One past the last byte of the IP datagram (14 + total length).</summary>
        public int End;
        public bool IsFragment;
        /// <summary>UDP: 8 header bytes present. TCP: a sane header (data offset 20+ and inside the datagram).</summary>
        public bool TransportOk;
        public int SourcePort;
        public int DestinationPort;
        public int TcpHeaderLength;
    }
}
