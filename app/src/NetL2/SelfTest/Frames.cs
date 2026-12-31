using System;
using System.Collections.Generic;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// Hand-built Ethernet / ARP / IPv4 / UDP / TCP / DHCP frames for the self-tests, and checksum
    /// checks written independently of the code under test.
    /// </summary>
    internal static class Frames
    {
        public static readonly byte[] BroadcastMac = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
        public static readonly byte[] SsdpMac = { 0x01, 0x00, 0x5E, 0x7F, 0xFF, 0xFA };
        public static readonly byte[] SsdpIp = { 239, 255, 255, 250 };
        public static readonly byte[] GatewayMac = { 0x00, 0x09, 0xBF, 0x77, 0x00, 0x01 };
        public static readonly byte[] GatewayIp = { 10, 77, 0, 1 };
        public static readonly byte[] LimitedBroadcastIp = { 255, 255, 255, 255 };
        public static readonly byte[] SubnetBroadcastIp = { 10, 77, 255, 255 };
        public static readonly byte[] ZeroIp = { 0, 0, 0, 0 };
        public static readonly byte[] ZeroMac = { 0, 0, 0, 0, 0, 0 };

        public static byte[] Mac(int slot) { return new byte[] { 0x00, 0x09, 0xBF, 0x77, 0x01, (byte)(slot + 1) }; }
        public static byte[] Ip(int slot) { return new byte[] { 10, 77, 1, (byte)(slot + 1) }; }

        // ---------------------------------------------------------------- Ethernet

        public static byte[] Eth(byte[] dst, byte[] src, int etherType, byte[] payload)
        {
            byte[] f = new byte[14 + payload.Length];
            Buffer.BlockCopy(dst, 0, f, 0, 6);
            Buffer.BlockCopy(src, 0, f, 6, 6);
            f[12] = (byte)(etherType >> 8);
            f[13] = (byte)etherType;
            Buffer.BlockCopy(payload, 0, f, 14, payload.Length);
            return f;
        }

        // ---------------------------------------------------------------- ARP

        /// <summary>A 42-byte ARP frame (operation 1 = request, 2 = reply).</summary>
        public static byte[] Arp(int operation, byte[] ethDst, byte[] ethSrc, byte[] senderMac, byte[] senderIp, byte[] targetMac, byte[] targetIp)
        {
            byte[] p = new byte[28];
            p[0] = 0; p[1] = 1;
            p[2] = 0x08; p[3] = 0x00;
            p[4] = 6; p[5] = 4;
            p[6] = (byte)(operation >> 8); p[7] = (byte)operation;
            Buffer.BlockCopy(senderMac, 0, p, 8, 6);
            Buffer.BlockCopy(senderIp, 0, p, 14, 4);
            Buffer.BlockCopy(targetMac, 0, p, 18, 6);
            Buffer.BlockCopy(targetIp, 0, p, 24, 4);
            return Eth(ethDst, ethSrc, 0x0806, p);
        }

        /// <summary>"Who has targetIp?" broadcast by a slot's console.</summary>
        public static byte[] ArpRequest(int fromSlot, byte[] targetIp)
        {
            return Arp(1, BroadcastMac, Mac(fromSlot), Mac(fromSlot), Ip(fromSlot), ZeroMac, targetIp);
        }

        /// <summary>Unicast ARP reply from one slot's console to another's.</summary>
        public static byte[] ArpReply(int fromSlot, int toSlot)
        {
            return Arp(2, Mac(toSlot), Mac(fromSlot), Mac(fromSlot), Ip(fromSlot), Mac(toSlot), Ip(toSlot));
        }

        // ---------------------------------------------------------------- IPv4

        /// <summary>Ethernet + IPv4 (20-byte header, checksum filled in) + the given transport bytes.</summary>
        public static byte[] Ipv4(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] dstIp, int protocol, byte[] transport)
        {
            byte[] p = new byte[20 + transport.Length];
            p[0] = 0x45;
            int total = p.Length;
            p[2] = (byte)(total >> 8); p[3] = (byte)total;
            p[4] = 0x12; p[5] = 0x34;
            p[8] = 64;
            p[9] = (byte)protocol;
            Buffer.BlockCopy(srcIp, 0, p, 12, 4);
            Buffer.BlockCopy(dstIp, 0, p, 16, 4);
            int c = Checksum(p, 0, 20, 0);
            p[10] = (byte)(c >> 8); p[11] = (byte)c;
            Buffer.BlockCopy(transport, 0, p, 20, transport.Length);
            return Eth(dstMac, srcMac, 0x0800, p);
        }

        public static byte[] Udp(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] dstIp, int sourcePort, int destinationPort, byte[] data)
        {
            byte[] u = new byte[8 + data.Length];
            u[0] = (byte)(sourcePort >> 8); u[1] = (byte)sourcePort;
            u[2] = (byte)(destinationPort >> 8); u[3] = (byte)destinationPort;
            u[4] = (byte)(u.Length >> 8); u[5] = (byte)u.Length;
            Buffer.BlockCopy(data, 0, u, 8, data.Length);
            int c = Checksum(u, 0, u.Length, Pseudo(srcIp, dstIp, 17, u.Length));
            if (c == 0) c = 0xFFFF;
            u[6] = (byte)(c >> 8); u[7] = (byte)c;
            return Ipv4(dstMac, srcMac, srcIp, dstIp, 17, u);
        }

        /// <summary>TCP segment. options must be a multiple of 4 bytes long (or null).</summary>
        public static byte[] Tcp(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] dstIp, int sourcePort, int destinationPort, int flags, byte[] options, byte[] data)
        {
            if (options == null) options = new byte[0];
            if (data == null) data = new byte[0];
            int header = 20 + options.Length;
            byte[] t = new byte[header + data.Length];
            t[0] = (byte)(sourcePort >> 8); t[1] = (byte)sourcePort;
            t[2] = (byte)(destinationPort >> 8); t[3] = (byte)destinationPort;
            t[4] = 0; t[5] = 0; t[6] = 0x10; t[7] = 0x01;
            t[12] = (byte)((header / 4) << 4);
            t[13] = (byte)flags;
            t[14] = 0x20; t[15] = 0x00;
            Buffer.BlockCopy(options, 0, t, 20, options.Length);
            Buffer.BlockCopy(data, 0, t, header, data.Length);
            int c = Checksum(t, 0, t.Length, Pseudo(srcIp, dstIp, 6, t.Length));
            t[16] = (byte)(c >> 8); t[17] = (byte)c;
            return Ipv4(dstMac, srcMac, srcIp, dstIp, 6, t);
        }

        // ---------------------------------------------------------------- what the game sends

        /// <summary>Race data: UDP 26512 from one console to another.</summary>
        public static byte[] GameData(int fromSlot, int toSlot, int dataBytes, int marker)
        {
            byte[] data = new byte[dataBytes];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(marker + i);
            return Udp(Mac(toSlot), Mac(fromSlot), Ip(fromSlot), Ip(toSlot), 26512, 26512, data);
        }

        /// <summary>Discovery: UDP to 239.255.255.250:1900.</summary>
        public static byte[] Ssdp(int fromSlot, int sourcePort, int dataBytes)
        {
            byte[] data = new byte[dataBytes];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)('A' + (i % 26));
            return Udp(SsdpMac, Mac(fromSlot), Ip(fromSlot), SsdpIp, sourcePort, 1900, data);
        }

        /// <summary>The three things a console announces, three times each: only the first makes another console take it in.</summary>
        public static readonly string[] AnnouncedKinds = { "upnp:rootdevice", "", "urn:schemas-upnp-org:device:Basic:1" };

        public static string Uuid(int slot) { return "uuid:00000000-0000-0000-0000-00000000000" + (slot + 1); }

        /// <summary>A console tells everybody that it is there (alive) or that it is leaving (byebye).</summary>
        public static byte[] Notify(int fromSlot, int kind, bool alive)
        {
            string what = AnnouncedKinds[kind];
            string text = "NOTIFY * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nNT: " + (what.Length == 0 ? Uuid(fromSlot) : what)
                + "\r\nNTS: " + (alive ? "ssdp:alive\r\nCACHE-CONTROL: max-age=1800\r\nSERVER: self-test" : "ssdp:byebye")
                + "\r\nUSN: " + Uuid(fromSlot) + (what.Length == 0 ? "" : "::" + what) + "\r\n\r\n";
            return Udp(SsdpMac, Mac(fromSlot), Ip(fromSlot), SsdpIp, 1900, 1900, System.Text.Encoding.ASCII.GetBytes(text));
        }

        /// <summary>"Who is there?"</summary>
        public static byte[] Search(int fromSlot)
        {
            return Udp(SsdpMac, Mac(fromSlot), Ip(fromSlot), SsdpIp, 1900, 1900,
                System.Text.Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 10\r\nST: upnp:rootdevice\r\n\r\n"));
        }

        /// <summary>The answer to that, to the one who asked.</summary>
        public static byte[] SearchAnswer(int fromSlot, int toSlot)
        {
            return Udp(Mac(toSlot), Mac(fromSlot), Ip(fromSlot), Ip(toSlot), 1900, 1900,
                System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nST: upnp:rootdevice\r\nUSN: " + Uuid(fromSlot) + "::upnp:rootdevice\r\n\r\n"));
        }

        public static byte[] UdpUnicast(int fromSlot, int toSlot, int sourcePort, int destinationPort, int dataBytes)
        {
            return Udp(Mac(toSlot), Mac(fromSlot), Ip(fromSlot), Ip(toSlot), sourcePort, destinationPort, new byte[dataBytes]);
        }

        public static byte[] UdpBroadcast(int fromSlot, byte[] dstIp, int sourcePort, int destinationPort, int dataBytes)
        {
            return Udp(BroadcastMac, Mac(fromSlot), Ip(fromSlot), dstIp, sourcePort, destinationPort, new byte[dataBytes]);
        }

        /// <summary>A TCP SYN from one console to another's port 1900 with an MSS option.</summary>
        public static byte[] TcpSyn(int fromSlot, int toSlot, int sourcePort, int mss, bool leadingNop)
        {
            byte[] options;
            if (leadingNop) options = new byte[] { 1, 2, 4, (byte)(mss >> 8), (byte)mss, 1, 1, 0 };
            else options = new byte[] { 2, 4, (byte)(mss >> 8), (byte)mss };
            return Tcp(Mac(toSlot), Mac(fromSlot), Ip(fromSlot), Ip(toSlot), sourcePort, 1900, 0x02, options, null);
        }

        public static byte[] TcpData(int fromSlot, int toSlot, int sourcePort, int destinationPort, int dataBytes)
        {
            return Tcp(Mac(toSlot), Mac(fromSlot), Ip(fromSlot), Ip(toSlot), sourcePort, destinationPort, 0x18, null, new byte[dataBytes]);
        }

        public static byte[] Igmp(int fromSlot)
        {
            byte[] report = { 0x16, 0x00, 0x00, 0x00, 239, 255, 255, 250 };
            return Ipv4(SsdpMac, Mac(fromSlot), Ip(fromSlot), SsdpIp, 2, report);
        }

        public static byte[] Icmp(int fromSlot, int toSlot)
        {
            byte[] echo = { 8, 0, 0, 0, 0, 1, 0, 1 };
            return Ipv4(Mac(toSlot), Mac(fromSlot), Ip(fromSlot), Ip(toSlot), 1, echo);
        }

        // ---------------------------------------------------------------- DHCP

        public sealed class DhcpSpec
        {
            public int MessageType = 1;
            public byte[] ClientMac;
            public uint Xid = 0x1234ABCD;
            public bool BroadcastFlag;
            public byte[] Ciaddr;
            public byte[] RequestedIp;
            public byte[] ServerId;
            /// <summary>Source address of the IP header (0.0.0.0 for a console without an address).</summary>
            public byte[] SourceIp = ZeroIp;
            public int BootpOp = 1;
            public bool Magic = true;
            public bool IncludeType = true;
        }

        /// <summary>A DHCP message from a console: Ethernet broadcast, UDP 68 -> 67, 300-byte BOOTP.</summary>
        public static byte[] Dhcp(DhcpSpec spec)
        {
            byte[] b = new byte[300];
            b[0] = (byte)spec.BootpOp;
            b[1] = 1;
            b[2] = 6;
            b[4] = (byte)(spec.Xid >> 24); b[5] = (byte)(spec.Xid >> 16); b[6] = (byte)(spec.Xid >> 8); b[7] = (byte)spec.Xid;
            if (spec.BroadcastFlag) b[10] = 0x80;
            if (spec.Ciaddr != null) Buffer.BlockCopy(spec.Ciaddr, 0, b, 12, 4);
            Buffer.BlockCopy(spec.ClientMac, 0, b, 28, 6);
            if (spec.Magic)
            {
                b[236] = 0x63; b[237] = 0x82; b[238] = 0x53; b[239] = 0x63;
            }
            int o = 240;
            if (spec.IncludeType)
            {
                b[o++] = 53; b[o++] = 1; b[o++] = (byte)spec.MessageType;
            }
            // client identifier, as a real client sends
            b[o++] = 61; b[o++] = 7; b[o++] = 1;
            Buffer.BlockCopy(spec.ClientMac, 0, b, o, 6);
            o += 6;
            if (spec.RequestedIp != null)
            {
                b[o++] = 50; b[o++] = 4;
                Buffer.BlockCopy(spec.RequestedIp, 0, b, o, 4);
                o += 4;
            }
            if (spec.ServerId != null)
            {
                b[o++] = 54; b[o++] = 4;
                Buffer.BlockCopy(spec.ServerId, 0, b, o, 4);
                o += 4;
            }
            b[o++] = 55; b[o++] = 3; b[o++] = 1; b[o++] = 3; b[o++] = 6;
            b[o] = 255;
            return Udp(BroadcastMac, spec.ClientMac, spec.SourceIp, LimitedBroadcastIp, 68, 67, b);
        }

        public static byte[] DhcpDiscover(int slot, uint xid)
        {
            DhcpSpec s = new DhcpSpec();
            s.MessageType = 1;
            s.ClientMac = Mac(slot);
            s.Xid = xid;
            return Dhcp(s);
        }

        /// <summary>The REQUEST a client sends after an OFFER: requested address and server id set.</summary>
        public static byte[] DhcpRequest(int slot, uint xid)
        {
            DhcpSpec s = new DhcpSpec();
            s.MessageType = 3;
            s.ClientMac = Mac(slot);
            s.Xid = xid;
            s.RequestedIp = Ip(slot);
            s.ServerId = GatewayIp;
            return Dhcp(s);
        }

        /// <summary>The game gives its address back when its player leaves Online Race.</summary>
        public static byte[] DhcpRelease(int slot, uint xid)
        {
            DhcpSpec s = new DhcpSpec();
            s.MessageType = 7;
            s.ClientMac = Mac(slot);
            s.Xid = xid;
            s.Ciaddr = Ip(slot);
            s.SourceIp = Ip(slot);
            s.ServerId = GatewayIp;
            return Dhcp(s);
        }

        /// <summary>Reads what a DHCP reply frame says. Returns false if it is not a well-formed reply.</summary>
        public static bool ReadDhcpReply(byte[] f, out int messageType, out byte[] yiaddr, out uint xid)
        {
            messageType = -1;
            yiaddr = null;
            xid = 0;
            if (f == null || f.Length != 342) return false;
            if (f[12] != 0x08 || f[13] != 0x00 || f[14] != 0x45 || f[23] != 17) return false;
            if (U16(f, 34) != 67 || U16(f, 36) != 68) return false;
            int b = 42;
            if (f[b] != 2) return false;
            xid = ((uint)f[b + 4] << 24) | ((uint)f[b + 5] << 16) | ((uint)f[b + 6] << 8) | f[b + 7];
            yiaddr = new byte[] { f[b + 16], f[b + 17], f[b + 18], f[b + 19] };
            Dictionary<int, byte[]> options = ReadOptions(f, b + 240);
            if (options == null || !options.ContainsKey(53)) return false;
            messageType = options[53][0];
            return true;
        }

        /// <summary>DHCP options from 'offset' to the end option. Null if they run off the frame.</summary>
        public static Dictionary<int, byte[]> ReadOptions(byte[] f, int offset)
        {
            Dictionary<int, byte[]> result = new Dictionary<int, byte[]>();
            int i = offset;
            while (i < f.Length)
            {
                int code = f[i];
                if (code == 255) return result;
                if (code == 0) { i++; continue; }
                if (i + 1 >= f.Length) return null;
                int len = f[i + 1];
                if (i + 2 + len > f.Length) return null;
                byte[] v = new byte[len];
                Buffer.BlockCopy(f, i + 2, v, 0, len);
                result[code] = v;
                i += 2 + len;
            }
            return null;
        }

        // ---------------------------------------------------------------- checks

        public static int U16(byte[] b, int o)
        {
            return (b[o] << 8) | b[o + 1];
        }

        /// <summary>Internet checksum of a range, with a starting sum (for the pseudo-header).</summary>
        public static int Checksum(byte[] b, int offset, int count, long start)
        {
            long sum = start;
            for (int i = 0; i < count; i++)
            {
                if ((i & 1) == 0) sum += (long)b[offset + i] << 8;
                else sum += b[offset + i];
            }
            while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
            return (int)(~sum & 0xFFFF);
        }

        public static long Pseudo(byte[] srcIp, byte[] dstIp, int protocol, int length)
        {
            long sum = 0;
            sum += (srcIp[0] << 8) | srcIp[1];
            sum += (srcIp[2] << 8) | srcIp[3];
            sum += (dstIp[0] << 8) | dstIp[1];
            sum += (dstIp[2] << 8) | dstIp[3];
            sum += protocol;
            sum += length;
            return sum;
        }

        /// <summary>True when the IPv4 header checksum of the frame verifies.</summary>
        public static bool IpChecksumOk(byte[] f)
        {
            int headerLength = (f[14] & 0x0F) * 4;
            return Checksum(f, 14, headerLength, 0) == 0;
        }

        /// <summary>True when the UDP or TCP checksum of the frame verifies over the pseudo-header.</summary>
        public static bool TransportChecksumOk(byte[] f)
        {
            int headerLength = (f[14] & 0x0F) * 4;
            int total = U16(f, 16);
            int l4 = 14 + headerLength;
            int length = total - headerLength;
            byte[] src = { f[26], f[27], f[28], f[29] };
            byte[] dst = { f[30], f[31], f[32], f[33] };
            return Checksum(f, l4, length, Pseudo(src, dst, f[23], length)) == 0;
        }

        public static byte[] Clone(byte[] f)
        {
            return (byte[])f.Clone();
        }

        public static byte[] Truncate(byte[] f, int length)
        {
            byte[] r = new byte[length];
            Buffer.BlockCopy(f, 0, r, 0, length);
            return r;
        }

        public static byte[] Pad(byte[] f, int length)
        {
            byte[] r = new byte[length];
            Buffer.BlockCopy(f, 0, r, 0, f.Length);
            return r;
        }
    }
}
