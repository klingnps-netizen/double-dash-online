using System;
using System.Text;

namespace Ddo.Tests
{
    /// <summary>
    /// Builders for the Ethernet frames a GameCube game puts on its LAN (ARP, IPv4, UDP, TCP, DHCP,
    /// IGMP), with real checksums. Used by the fake Dolphin, by the attack set and by the reference
    /// NetL2. Everything returns a fresh array.
    /// </summary>
    public static class FrameKit
    {
        public const int EthHeaderBytes = 14;
        public const int EtherTypeIpv4 = 0x0800;
        public const int EtherTypeArp = 0x0806;
        public const int ProtoIcmp = 1;
        public const int ProtoIgmp = 2;
        public const int ProtoTcp = 6;
        public const int ProtoUdp = 17;

        public const int TcpFin = 0x01;
        public const int TcpSyn = 0x02;
        public const int TcpRst = 0x04;
        public const int TcpPsh = 0x08;
        public const int TcpAck = 0x10;

        public static byte[] Ethernet(byte[] dstMac, byte[] srcMac, int etherType, byte[] payload)
        {
            byte[] f = new byte[EthHeaderBytes + payload.Length];
            Buffer.BlockCopy(dstMac, 0, f, 0, 6);
            Buffer.BlockCopy(srcMac, 0, f, 6, 6);
            Bytes.WriteU16(f, 12, etherType);
            Buffer.BlockCopy(payload, 0, f, EthHeaderBytes, payload.Length);
            return f;
        }

        /// <summary>One's-complement sum of 16-bit words, not yet folded or inverted.</summary>
        public static uint Sum16(byte[] b, int offset, int count, uint sum)
        {
            int i = 0;
            for (; i + 1 < count; i += 2) sum += (uint)((b[offset + i] << 8) | b[offset + i + 1]);
            if (i < count) sum += (uint)(b[offset + i] << 8);
            return sum;
        }

        public static int Fold(uint sum)
        {
            while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
            return (int)(~sum & 0xFFFF);
        }

        /// <summary>IPv4 packet (20-byte header, no options) around payload.</summary>
        public static byte[] Ipv4(byte[] srcIp, byte[] dstIp, int protocol, byte[] payload, int id, int flagsAndFragment, int ttl)
        {
            byte[] p = new byte[20 + payload.Length];
            p[0] = 0x45;
            p[1] = 0;
            Bytes.WriteU16(p, 2, p.Length);
            Bytes.WriteU16(p, 4, id & 0xFFFF);
            Bytes.WriteU16(p, 6, flagsAndFragment & 0xFFFF);
            p[8] = (byte)ttl;
            p[9] = (byte)protocol;
            Buffer.BlockCopy(srcIp, 0, p, 12, 4);
            Buffer.BlockCopy(dstIp, 0, p, 16, 4);
            Bytes.WriteU16(p, 10, Fold(Sum16(p, 0, 20, 0)));
            Buffer.BlockCopy(payload, 0, p, 20, payload.Length);
            return p;
        }

        public static byte[] Ipv4(byte[] srcIp, byte[] dstIp, int protocol, byte[] payload)
        {
            return Ipv4(srcIp, dstIp, protocol, payload, 0, 0, 64);
        }

        private static uint PseudoSum(byte[] srcIp, byte[] dstIp, int protocol, int length)
        {
            uint sum = 0;
            sum = Sum16(srcIp, 0, 4, sum);
            sum = Sum16(dstIp, 0, 4, sum);
            sum += (uint)protocol;
            sum += (uint)length;
            return sum;
        }

        public static byte[] UdpSegment(byte[] srcIp, byte[] dstIp, int srcPort, int dstPort, byte[] data)
        {
            byte[] u = new byte[8 + data.Length];
            Bytes.WriteU16(u, 0, srcPort);
            Bytes.WriteU16(u, 2, dstPort);
            Bytes.WriteU16(u, 4, u.Length);
            Buffer.BlockCopy(data, 0, u, 8, data.Length);
            int sum = Fold(Sum16(u, 0, u.Length, PseudoSum(srcIp, dstIp, ProtoUdp, u.Length)));
            if (sum == 0) sum = 0xFFFF;
            Bytes.WriteU16(u, 6, sum);
            return u;
        }

        public static byte[] UdpFrame(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] dstIp, int srcPort, int dstPort, byte[] data)
        {
            return Ethernet(dstMac, srcMac, EtherTypeIpv4, Ipv4(srcIp, dstIp, ProtoUdp, UdpSegment(srcIp, dstIp, srcPort, dstPort, data)));
        }

        /// <summary>TCP segment. options must be a multiple of 4 bytes (or null).</summary>
        public static byte[] TcpSegment(byte[] srcIp, byte[] dstIp, int srcPort, int dstPort, uint seq, uint ack, int flags, byte[] options, byte[] data)
        {
            int optLen = options == null ? 0 : options.Length;
            int dataLen = data == null ? 0 : data.Length;
            byte[] t = new byte[20 + optLen + dataLen];
            Bytes.WriteU16(t, 0, srcPort);
            Bytes.WriteU16(t, 2, dstPort);
            Bytes.WriteU32(t, 4, seq);
            Bytes.WriteU32(t, 8, ack);
            t[12] = (byte)(((20 + optLen) / 4) << 4);
            t[13] = (byte)flags;
            Bytes.WriteU16(t, 14, 8192);
            if (optLen > 0) Buffer.BlockCopy(options, 0, t, 20, optLen);
            if (dataLen > 0) Buffer.BlockCopy(data, 0, t, 20 + optLen, dataLen);
            Bytes.WriteU16(t, 16, Fold(Sum16(t, 0, t.Length, PseudoSum(srcIp, dstIp, ProtoTcp, t.Length))));
            return t;
        }

        public static byte[] TcpFrame(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] dstIp, int srcPort, int dstPort,
                                      uint seq, uint ack, int flags, byte[] options, byte[] data)
        {
            return Ethernet(dstMac, srcMac, EtherTypeIpv4,
                Ipv4(srcIp, dstIp, ProtoTcp, TcpSegment(srcIp, dstIp, srcPort, dstPort, seq, ack, flags, options, data)));
        }

        /// <summary>The TCP option block "MSS = mss" (kind 2, length 4).</summary>
        public static byte[] MssOption(int mss)
        {
            return new byte[] { 2, 4, (byte)(mss >> 8), (byte)mss };
        }

        /// <summary>ARP frame, padded with zeros to the 60-byte Ethernet minimum.</summary>
        public static byte[] Arp(byte[] dstMac, byte[] srcMac, int operation, byte[] senderMac, byte[] senderIp, byte[] targetMac, byte[] targetIp)
        {
            byte[] f = new byte[60];
            Buffer.BlockCopy(dstMac, 0, f, 0, 6);
            Buffer.BlockCopy(srcMac, 0, f, 6, 6);
            Bytes.WriteU16(f, 12, EtherTypeArp);
            Bytes.WriteU16(f, 14, 1);
            Bytes.WriteU16(f, 16, EtherTypeIpv4);
            f[18] = 6;
            f[19] = 4;
            Bytes.WriteU16(f, 20, operation);
            Buffer.BlockCopy(senderMac, 0, f, 22, 6);
            Buffer.BlockCopy(senderIp, 0, f, 28, 4);
            Buffer.BlockCopy(targetMac, 0, f, 32, 6);
            Buffer.BlockCopy(targetIp, 0, f, 38, 4);
            return f;
        }

        /// <summary>
        /// A DHCP DISCOVER (messageType 1) or REQUEST (3) as a game sends it: broadcast Ethernet,
        /// 0.0.0.0 -> 255.255.255.255, UDP 68 -> 67, BOOTP padded to 300 bytes.
        /// </summary>
        public static byte[] DhcpRequest(byte[] mac, uint xid, int messageType, byte[] requestedIp, byte[] serverId, bool broadcastFlag)
        {
            byte[] b = new byte[300];
            b[0] = 1;
            b[1] = 1;
            b[2] = 6;
            Bytes.WriteU32(b, 4, xid);
            if (broadcastFlag) Bytes.WriteU16(b, 10, 0x8000);
            Buffer.BlockCopy(mac, 0, b, 28, 6);
            b[236] = 0x63; b[237] = 0x82; b[238] = 0x53; b[239] = 0x63;
            int o = 240;
            b[o++] = 53; b[o++] = 1; b[o++] = (byte)messageType;
            b[o++] = 61; b[o++] = 7; b[o++] = 1;
            Buffer.BlockCopy(mac, 0, b, o, 6); o += 6;
            if (requestedIp != null)
            {
                b[o++] = 50; b[o++] = 4;
                Buffer.BlockCopy(requestedIp, 0, b, o, 4); o += 4;
            }
            if (serverId != null)
            {
                b[o++] = 54; b[o++] = 4;
                Buffer.BlockCopy(serverId, 0, b, o, 4); o += 4;
            }
            b[o++] = 55; b[o++] = 3; b[o++] = 1; b[o++] = 3; b[o++] = 6;
            b[o] = 255;
            byte[] zero = new byte[] { 0, 0, 0, 0 };
            byte[] all = new byte[] { 255, 255, 255, 255 };
            return UdpFrame(SlotAddress.BroadcastMac(), mac, zero, all, 68, 67, b);
        }

        /// <summary>An IGMPv2 membership report for the SSDP group, as a console sends when it joins the group.</summary>
        public static byte[] IgmpReport(byte[] srcMac, byte[] srcIp)
        {
            byte[] g = new byte[8];
            g[0] = 0x16;
            Buffer.BlockCopy(SlotAddress.SsdpIp(), 0, g, 4, 4);
            Bytes.WriteU16(g, 2, Fold(Sum16(g, 0, 8, 0)));
            byte[] f = Ethernet(SlotAddress.SsdpMac(), srcMac, EtherTypeIpv4, Ipv4(srcIp, SlotAddress.SsdpIp(), ProtoIgmp, g, 0, 0, 1));
            return Pad60(f);
        }

        public static byte[] Pad60(byte[] frame)
        {
            if (frame.Length >= 60) return frame;
            byte[] p = new byte[60];
            Buffer.BlockCopy(frame, 0, p, 0, frame.Length);
            return p;
        }

        public static byte[] Ascii(string text)
        {
            return Encoding.ASCII.GetBytes(text);
        }

        public static string MacText(byte[] mac)
        {
            StringBuilder sb = new StringBuilder(17);
            for (int i = 0; i < 6; i++)
            {
                if (i > 0) sb.Append(':');
                sb.Append(mac[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// A read-only view of one Ethernet frame. Parse never throws: a field that is not there keeps
    /// its default and the matching Is* flag stays false.
    /// </summary>
    public sealed class FrameView
    {
        public byte[] Frame;
        public int EtherType = -1;

        public bool IsArp;
        public int ArpOperation;
        public int ArpSenderMacOffset = 22;
        public int ArpSenderIpOffset = 28;
        public int ArpTargetIpOffset = 38;

        public bool IsIpv4;
        public int IpHeaderOffset = 14;
        public int IpHeaderLength;
        public int IpTotalLength;
        public int Protocol = -1;
        public bool IpHeaderChecksumOk;
        public bool IsFragment;
        public int SrcIpOffset = 26;
        public int DstIpOffset = 30;
        public int L4Offset;
        public int L4Length;

        public bool IsUdp;
        public bool IsTcp;
        public int SrcPort;
        public int DstPort;
        public bool L4ChecksumOk;

        public int UdpDataOffset;
        public int UdpDataLength;

        public uint TcpSeq;
        public uint TcpAck;
        public int TcpFlags;
        public int TcpHeaderLength;
        public int TcpDataOffset;
        public int TcpDataLength;
        /// <summary>The MSS option of a SYN, or -1.</summary>
        public int TcpMss = -1;

        public static FrameView Parse(byte[] f)
        {
            FrameView v = new FrameView();
            v.Frame = f;
            if (f == null || f.Length < 14) return v;
            v.EtherType = Bytes.ReadU16(f, 12);
            if (v.EtherType == FrameKit.EtherTypeArp)
            {
                if (f.Length >= 42 && Bytes.ReadU16(f, 14) == 1 && Bytes.ReadU16(f, 16) == 0x0800 && f[18] == 6 && f[19] == 4)
                {
                    v.ArpOperation = Bytes.ReadU16(f, 20);
                    v.IsArp = v.ArpOperation == 1 || v.ArpOperation == 2;
                }
                return v;
            }
            if (v.EtherType != FrameKit.EtherTypeIpv4 || f.Length < 34) return v;
            if ((f[14] >> 4) != 4) return v;
            int ihl = (f[14] & 0x0F) * 4;
            if (ihl < 20 || 14 + ihl > f.Length) return v;
            int total = Bytes.ReadU16(f, 16);
            if (total < ihl || total > f.Length - 14) return v;
            v.IsIpv4 = true;
            v.IpHeaderLength = ihl;
            v.IpTotalLength = total;
            v.Protocol = f[23];
            v.IpHeaderChecksumOk = FrameKit.Fold(FrameKit.Sum16(f, 14, ihl, 0)) == 0;
            int fragField = Bytes.ReadU16(f, 20);
            v.IsFragment = (fragField & 0x2000) != 0 || (fragField & 0x1FFF) != 0;
            v.L4Offset = 14 + ihl;
            v.L4Length = total - ihl;
            if (v.IsFragment) return v;

            if (v.Protocol == FrameKit.ProtoUdp && v.L4Length >= 8)
            {
                v.IsUdp = true;
                v.SrcPort = Bytes.ReadU16(f, v.L4Offset);
                v.DstPort = Bytes.ReadU16(f, v.L4Offset + 2);
                int ulen = Bytes.ReadU16(f, v.L4Offset + 4);
                if (ulen < 8 || ulen > v.L4Length) ulen = v.L4Length;
                v.UdpDataOffset = v.L4Offset + 8;
                v.UdpDataLength = ulen - 8;
                if (Bytes.ReadU16(f, v.L4Offset + 6) == 0) v.L4ChecksumOk = true;
                else v.L4ChecksumOk = FrameKit.Fold(FrameKit.Sum16(f, v.L4Offset, ulen, Pseudo(f, FrameKit.ProtoUdp, ulen))) == 0;
            }
            else if (v.Protocol == FrameKit.ProtoTcp && v.L4Length >= 20)
            {
                int thl = (f[v.L4Offset + 12] >> 4) * 4;
                if (thl < 20 || thl > v.L4Length) return v;
                v.IsTcp = true;
                v.SrcPort = Bytes.ReadU16(f, v.L4Offset);
                v.DstPort = Bytes.ReadU16(f, v.L4Offset + 2);
                v.TcpSeq = Bytes.ReadU32(f, v.L4Offset + 4);
                v.TcpAck = Bytes.ReadU32(f, v.L4Offset + 8);
                v.TcpFlags = f[v.L4Offset + 13];
                v.TcpHeaderLength = thl;
                v.TcpDataOffset = v.L4Offset + thl;
                v.TcpDataLength = v.L4Length - thl;
                v.L4ChecksumOk = FrameKit.Fold(FrameKit.Sum16(f, v.L4Offset, v.L4Length, Pseudo(f, FrameKit.ProtoTcp, v.L4Length))) == 0;
                int o = v.L4Offset + 20;
                int end = v.L4Offset + thl;
                while (o < end)
                {
                    int kind = f[o];
                    if (kind == 0) break;
                    if (kind == 1) { o++; continue; }
                    if (o + 1 >= end) break;
                    int len = f[o + 1];
                    if (len < 2 || o + len > end) break;
                    if (kind == 2 && len == 4) v.TcpMss = Bytes.ReadU16(f, o + 2);
                    o += len;
                }
            }
            return v;
        }

        private static uint Pseudo(byte[] f, int protocol, int length)
        {
            uint sum = FrameKit.Sum16(f, 26, 8, 0);
            sum += (uint)protocol;
            sum += (uint)length;
            return sum;
        }

        public bool SrcMacIs(byte[] mac) { return Bytes.Same(Frame, 6, mac, 0, 6); }
        public bool DstMacIs(byte[] mac) { return Bytes.Same(Frame, 0, mac, 0, 6); }
        public bool SrcIpIs(byte[] ip) { return IsIpv4 && Bytes.Same(Frame, SrcIpOffset, ip, 0, 4); }
        public bool DstIpIs(byte[] ip) { return IsIpv4 && Bytes.Same(Frame, DstIpOffset, ip, 0, 4); }
        public byte[] SrcIp() { return Bytes.Slice(Frame, SrcIpOffset, 4); }
        public byte[] SrcMac() { return Bytes.Slice(Frame, 6, 6); }
    }
}
