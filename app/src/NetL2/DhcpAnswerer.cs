using System;

namespace Ddo.NetL2
{
    /// <summary>
    /// Builds the two answers the game gets from inside its own PC (CONTRACTS.md section 9): the
    /// DHCP OFFER / ACK / NAK and the ARP reply for the gateway 10.77.0.1. Pure. Neither answer
    /// ever crosses the overlay.
    /// </summary>
    internal sealed class DhcpAnswerer : IDhcpAnswerer
    {
        internal const int BootpBytes = 300;
        internal const int ReplyFrameBytes = L2Wire.EthHeaderBytes + 20 + 8 + BootpBytes;

        private static long caughtExceptions;

        /// <summary>How often a safety net below caught an exception. The self-tests require 0.</summary>
        internal static long CaughtExceptions { get { return System.Threading.Interlocked.Read(ref caughtExceptions); } }

        private const int DhcpDiscover = 1;
        private const int DhcpOffer = 2;
        private const int DhcpRequest = 3;
        private const int DhcpAck = 5;
        private const int DhcpNak = 6;
        private const int DhcpRelease = 7;

        // BOOTP offsets, from the start of the BOOTP message.
        private const int BootpOp = 0;
        private const int BootpXid = 4;
        private const int BootpFlags = 10;
        private const int BootpCiaddr = 12;
        private const int BootpYiaddr = 16;
        private const int BootpSiaddr = 20;
        private const int BootpChaddr = 28;
        private const int BootpMagic = 236;
        private const int BootpOptions = 240;

        /// <summary>What a DHCP request frame said. Valid only when TryParse returned true.</summary>
        internal struct Request
        {
            /// <summary>Offset of the BOOTP message in the frame.</summary>
            public int Bootp;
            public int MessageType;
            public bool HasRequestedIp;
            public int RequestedIpOffset;
            public bool HasServerId;
            public int ServerIdOffset;
        }

        public bool IsAddressRequest(byte[] frame)
        {
            try
            {
                Request request;
                return TryParse(frame, out request);
            }
            catch (Exception)
            {
                System.Threading.Interlocked.Increment(ref caughtExceptions);
                return false;
            }
        }

        public byte[] BuildReply(byte[] requestFrame, int slot)
        {
            try
            {
                return BuildReplyCore(requestFrame, slot);
            }
            catch (Exception)
            {
                System.Threading.Interlocked.Increment(ref caughtExceptions);
                return null;
            }
        }

        public byte[] BuildGatewayArpReply(byte[] arpRequestFrame)
        {
            try
            {
                return BuildGatewayArpReplyCore(arpRequestFrame);
            }
            catch (Exception)
            {
                System.Threading.Interlocked.Increment(ref caughtExceptions);
                return null;
            }
        }

        /// <summary>
        /// True for Ethernet | IPv4 | UDP 68 -> 67 | BOOTP request (op 1, Ethernet, 6-byte address)
        /// with the DHCP magic cookie and option 53 = DISCOVER or REQUEST.
        /// </summary>
        internal static bool TryParse(byte[] frame, out Request request)
        {
            return TryParseAny(frame, out request) && (request.MessageType == DhcpDiscover || request.MessageType == DhcpRequest);
        }

        /// <summary>The console in this seat gives its address back: its player has left Online Race.</summary>
        internal static bool IsRelease(byte[] frame, int slot)
        {
            Request request;
            return TryParseAny(frame, out request) && request.MessageType == DhcpRelease
                && SlotAddress.SlotOfMac(frame, request.Bootp + BootpChaddr) == slot;
        }

        /// <summary>The number of a DISCOVER. False for anything else.</summary>
        internal static bool ReadDiscover(byte[] frame, out uint id)
        {
            id = 0;
            Request request;
            if (!TryParseAny(frame, out request) || request.MessageType != DhcpDiscover) return false;
            id = Bytes.ReadU32(frame, request.Bootp + BootpXid);
            return true;
        }

        /// <summary>The same as TryParse for a DHCP message of any type from a client.</summary>
        private static bool TryParseAny(byte[] frame, out Request request)
        {
            request = new Request();
            if (frame == null || frame.Length < L2Wire.MinIpv4FrameBytes) return false;
            if (L2Wire.U16(frame, L2Wire.EthType) != L2Wire.EtherTypeIpv4) return false;
            Ipv4Info ip;
            if (!L2Wire.TryReadIpv4(frame, out ip)) return false;
            if (ip.IsFragment || ip.Protocol != L2Wire.IpProtoUdp || !ip.TransportOk) return false;
            if (ip.SourcePort != L2Wire.DhcpClientPort || ip.DestinationPort != L2Wire.DhcpServerPort) return false;

            int udpLength = L2Wire.U16(frame, ip.L4 + 4);
            if (udpLength < 8) return false;
            int end = ip.L4 + udpLength;
            if (end > ip.End) return false;

            int bootp = ip.L4 + 8;
            // Fixed part, cookie, and at least option 53 (3 bytes).
            if (end - bootp < BootpOptions + 3) return false;
            if (frame[bootp + BootpOp] != 1 || frame[bootp + 1] != 1 || frame[bootp + 2] != 6) return false;
            if (!L2Wire.Is(frame, bootp + BootpMagic, 0x63, 0x82, 0x53, 0x63)) return false;

            int messageType = -1;
            int i = bootp + BootpOptions;
            while (i < end)
            {
                int code = frame[i];
                if (code == 255) break;
                if (code == 0)
                {
                    i++;
                    continue;
                }
                if (i + 1 >= end) return false;
                int length = frame[i + 1];
                int value = i + 2;
                if (value + length > end) return false;
                if (code == 53)
                {
                    if (length != 1) return false;
                    messageType = frame[value];
                }
                else if (code == 50)
                {
                    if (length != 4) return false;
                    request.HasRequestedIp = true;
                    request.RequestedIpOffset = value;
                }
                else if (code == 54)
                {
                    if (length != 4) return false;
                    request.HasServerId = true;
                    request.ServerIdOffset = value;
                }
                i = value + length;
            }

            if (messageType < 0) return false;
            request.Bootp = bootp;
            request.MessageType = messageType;
            return true;
        }

        private static byte[] BuildReplyCore(byte[] frame, int slot)
        {
            if (!SlotAddress.IsValidSlot(slot)) return null;
            Request request;
            if (!TryParse(frame, out request)) return null;
            int bootp = request.Bootp;

            // Only this slot's console is answered.
            if (SlotAddress.SlotOfMac(frame, bootp + BootpChaddr) != slot) return null;

            byte[] slotIp = SlotAddress.Ip(slot);
            byte[] gatewayIp = SlotAddress.GatewayIp();

            int replyType;
            if (request.MessageType == DhcpDiscover)
            {
                replyType = DhcpOffer;
            }
            else
            {
                bool requestedOk = !request.HasRequestedIp || Bytes.Same(frame, request.RequestedIpOffset, slotIp, 0, 4);
                bool clientOk = L2Wire.IsZero4(frame, bootp + BootpCiaddr) || Bytes.Same(frame, bootp + BootpCiaddr, slotIp, 0, 4);
                bool serverOk = !request.HasServerId || Bytes.Same(frame, request.ServerIdOffset, gatewayIp, 0, 4);
                replyType = (requestedOk && clientOk && serverOk) ? DhcpAck : DhcpNak;
            }

            bool nak = replyType == DhcpNak;
            bool broadcastFlag = (frame[bootp + BootpFlags] & 0x80) != 0;

            byte[] reply = new byte[ReplyFrameBytes];

            // Ethernet
            if (nak || broadcastFlag)
            {
                for (int k = 0; k < 6; k++) reply[k] = 0xFF;
            }
            else
            {
                Buffer.BlockCopy(frame, bootp + BootpChaddr, reply, 0, 6);
            }
            Buffer.BlockCopy(SlotAddress.GatewayMac(), 0, reply, 6, 6);
            reply[12] = 0x08;
            reply[13] = 0x00;

            // IPv4
            int ipStart = L2Wire.IpStart;
            int ipTotal = 20 + 8 + BootpBytes;
            reply[ipStart] = 0x45;
            reply[ipStart + 1] = 0x00;
            Bytes.WriteU16(reply, ipStart + 2, ipTotal);
            // id 0, flags 0, fragment 0 (already zero)
            reply[ipStart + 8] = 64;
            reply[ipStart + 9] = L2Wire.IpProtoUdp;
            Buffer.BlockCopy(gatewayIp, 0, reply, ipStart + 12, 4);
            reply[ipStart + 16] = 255;
            reply[ipStart + 17] = 255;
            reply[ipStart + 18] = 255;
            reply[ipStart + 19] = 255;
            Bytes.WriteU16(reply, ipStart + 10, L2Wire.InternetChecksum(reply, ipStart, 20));

            // UDP
            int udp = ipStart + 20;
            int udpLength = 8 + BootpBytes;
            Bytes.WriteU16(reply, udp, L2Wire.DhcpServerPort);
            Bytes.WriteU16(reply, udp + 2, L2Wire.DhcpClientPort);
            Bytes.WriteU16(reply, udp + 4, udpLength);

            // BOOTP
            int b = udp + 8;
            reply[b + 0] = 2;
            reply[b + 1] = 1;
            reply[b + 2] = 6;
            reply[b + 3] = 0;
            Buffer.BlockCopy(frame, bootp + BootpXid, reply, b + BootpXid, 4);
            // secs 0
            Buffer.BlockCopy(frame, bootp + BootpFlags, reply, b + BootpFlags, 2);
            // ciaddr 0
            if (!nak) Buffer.BlockCopy(slotIp, 0, reply, b + BootpYiaddr, 4);
            Buffer.BlockCopy(gatewayIp, 0, reply, b + BootpSiaddr, 4);
            // giaddr 0
            Buffer.BlockCopy(frame, bootp + BootpChaddr, reply, b + BootpChaddr, 16);
            // sname, file: zero
            reply[b + BootpMagic] = 0x63;
            reply[b + BootpMagic + 1] = 0x82;
            reply[b + BootpMagic + 2] = 0x53;
            reply[b + BootpMagic + 3] = 0x63;

            int o = b + BootpOptions;
            reply[o++] = 53;
            reply[o++] = 1;
            reply[o++] = (byte)replyType;
            o = PutIpOption(reply, o, 54, gatewayIp);
            if (!nak)
            {
                o = PutU32Option(reply, o, 51, (uint)Proto.DhcpLeaseSeconds);
                o = PutU32Option(reply, o, 58, (uint)(Proto.DhcpLeaseSeconds / 2));
                o = PutU32Option(reply, o, 59, (uint)(Proto.DhcpLeaseSeconds / 8 * 7));
                o = PutIpOption(reply, o, 1, SlotAddress.SubnetMask());
                o = PutIpOption(reply, o, 28, SlotAddress.BroadcastIp());
                o = PutIpOption(reply, o, 3, gatewayIp);
                o = PutIpOption(reply, o, 6, gatewayIp);
            }
            reply[o] = 255;
            // The rest of the 300 BOOTP bytes stays zero (padding).

            int checksum = L2Wire.TransportChecksum(reply, ipStart + 12, ipStart + 16, L2Wire.IpProtoUdp, udp, udpLength);
            if (checksum == 0) checksum = 0xFFFF;
            Bytes.WriteU16(reply, udp + 6, checksum);
            return reply;
        }

        private static int PutIpOption(byte[] b, int o, int code, byte[] ip)
        {
            b[o] = (byte)code;
            b[o + 1] = 4;
            Buffer.BlockCopy(ip, 0, b, o + 2, 4);
            return o + 6;
        }

        private static int PutU32Option(byte[] b, int o, int code, uint value)
        {
            b[o] = (byte)code;
            b[o + 1] = 4;
            Bytes.WriteU32(b, o + 2, value);
            return o + 6;
        }

        private static byte[] BuildGatewayArpReplyCore(byte[] frame)
        {
            if (frame == null || frame.Length < L2Wire.ArpFrameBytes) return null;
            if (L2Wire.U16(frame, L2Wire.EthType) != L2Wire.EtherTypeArp) return null;
            if (!L2Wire.IsWellFormedArp(frame)) return null;
            if (L2Wire.U16(frame, L2Wire.ArpOperation) != 1) return null;
            if (!SlotAddress.IsGatewayIp(frame, L2Wire.ArpTargetIp)) return null;

            byte[] gatewayMac = SlotAddress.GatewayMac();
            byte[] reply = new byte[60];
            Buffer.BlockCopy(frame, L2Wire.ArpSenderMac, reply, L2Wire.EthDst, 6);
            Buffer.BlockCopy(gatewayMac, 0, reply, L2Wire.EthSrc, 6);
            reply[12] = 0x08;
            reply[13] = 0x06;
            reply[14] = 0x00;
            reply[15] = 0x01;
            reply[16] = 0x08;
            reply[17] = 0x00;
            reply[18] = 6;
            reply[19] = 4;
            reply[20] = 0x00;
            reply[21] = 0x02;
            Buffer.BlockCopy(gatewayMac, 0, reply, L2Wire.ArpSenderMac, 6);
            Buffer.BlockCopy(SlotAddress.GatewayIp(), 0, reply, L2Wire.ArpSenderIp, 4);
            Buffer.BlockCopy(frame, L2Wire.ArpSenderMac, reply, L2Wire.ArpTargetMac, 6);
            Buffer.BlockCopy(frame, L2Wire.ArpSenderIp, reply, L2Wire.ArpTargetIp, 4);
            return reply;
        }
    }
}
