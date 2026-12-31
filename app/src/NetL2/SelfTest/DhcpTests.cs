using System;
using System.Collections.Generic;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>The local answers of CONTRACTS.md section 9, checked byte by byte.</summary>
    internal static class DhcpTests
    {
        private static readonly IDhcpAnswerer Answerer = L2Factory.CreateDhcpAnswerer();

        public static void Register(TestRunner r)
        {
            r.Add("dhcp.offer_every_byte", OfferEveryByte);
            r.Add("dhcp.ack_and_nak", AckAndNak);
            r.Add("dhcp.broadcast_flag_and_all_slots", BroadcastFlagAndAllSlots);
            r.Add("dhcp.what_is_not_answered", WhatIsNotAnswered);
            r.Add("dhcp.gateway_arp_reply", GatewayArpReply);
        }

        private static void OfferEveryByte()
        {
            const int slot = 4;
            byte[] discover = Frames.DhcpDiscover(slot, 0xCAFE0102);
            Check.True(Answerer.IsAddressRequest(discover), "DISCOVER is an address request");
            byte[] offer = Answerer.BuildReply(discover, slot);
            Check.NotNull(offer, "offer");
            Check.Equal(342, offer.Length, "frame length = 14 + 20 + 8 + 300");

            // Ethernet
            Check.BytesEqual(Frames.Mac(slot), Bytes.Slice(offer, 0, 6), "destination = the game");
            Check.BytesEqual(Frames.GatewayMac, Bytes.Slice(offer, 6, 6), "source = gateway");
            Check.Equal(0x0800, Frames.U16(offer, 12), "EtherType");

            // IPv4
            Check.Equal(0x45, (int)offer[14], "version and header length");
            Check.Equal(0x00, (int)offer[15], "type of service");
            Check.Equal(328, Frames.U16(offer, 16), "total length");
            Check.Equal(0, Frames.U16(offer, 18), "id");
            Check.Equal(0, Frames.U16(offer, 20), "flags and fragment");
            Check.Equal(64, (int)offer[22], "TTL");
            Check.Equal(17, (int)offer[23], "protocol");
            Check.BytesEqual(Frames.GatewayIp, Bytes.Slice(offer, 26, 4), "source IP");
            Check.BytesEqual(Frames.LimitedBroadcastIp, Bytes.Slice(offer, 30, 4), "destination IP");
            Check.True(Frames.IpChecksumOk(offer), "IP header checksum");

            // UDP
            Check.Equal(67, Frames.U16(offer, 34), "source port");
            Check.Equal(68, Frames.U16(offer, 36), "destination port");
            Check.Equal(308, Frames.U16(offer, 38), "UDP length");
            Check.NotEqual(0, Frames.U16(offer, 40), "UDP checksum is present");
            Check.True(Frames.TransportChecksumOk(offer), "UDP checksum over the pseudo-header");

            // BOOTP
            int b = 42;
            Check.Equal(2, (int)offer[b + 0], "op");
            Check.Equal(1, (int)offer[b + 1], "htype");
            Check.Equal(6, (int)offer[b + 2], "hlen");
            Check.Equal(0, (int)offer[b + 3], "hops");
            Check.Equal(0xCAFE0102u, Bytes.ReadU32(offer, b + 4), "xid echoed");
            Check.Equal(0, Frames.U16(offer, b + 8), "secs");
            Check.Equal(0, Frames.U16(offer, b + 10), "flags echoed");
            Check.BytesEqual(Frames.ZeroIp, Bytes.Slice(offer, b + 12, 4), "ciaddr");
            Check.BytesEqual(new byte[] { 10, 77, 1, 5 }, Bytes.Slice(offer, b + 16, 4), "yiaddr = slot IP");
            Check.BytesEqual(Frames.GatewayIp, Bytes.Slice(offer, b + 20, 4), "siaddr");
            Check.BytesEqual(Frames.ZeroIp, Bytes.Slice(offer, b + 24, 4), "giaddr");
            byte[] chaddr = new byte[16];
            Buffer.BlockCopy(Frames.Mac(slot), 0, chaddr, 0, 6);
            Check.BytesEqual(chaddr, Bytes.Slice(offer, b + 28, 16), "chaddr echoed");
            for (int i = b + 44; i < b + 236; i++) Check.Equal(0, (int)offer[i], "sname/file byte " + i);
            Check.BytesEqual(new byte[] { 0x63, 0x82, 0x53, 0x63 }, Bytes.Slice(offer, b + 236, 4), "magic cookie");

            // Options, in the contract's order.
            byte[] expectedOptions = {
                53, 1, 2,
                54, 4, 10, 77, 0, 1,
                51, 4, 0x00, 0x09, 0x3A, 0x80,      // 604800
                58, 4, 0x00, 0x04, 0x9D, 0x40,      // 302400
                59, 4, 0x00, 0x08, 0x13, 0x30,      // 529200
                1, 4, 255, 255, 0, 0,
                28, 4, 10, 77, 255, 255,
                3, 4, 10, 77, 0, 1,
                6, 4, 10, 77, 0, 1,
                255 };
            Check.BytesEqual(expectedOptions, Bytes.Slice(offer, b + 240, expectedOptions.Length), "options");
            for (int i = b + 240 + expectedOptions.Length; i < offer.Length; i++) Check.Equal(0, (int)offer[i], "padding byte " + i);
            Check.Equal(604800u, Bytes.ReadU32(offer, b + 240 + 11), "lease is a week");

            // Pure.
            Check.BytesEqual(offer, Answerer.BuildReply(discover, slot), "same request, same answer");
        }

        private static void AckAndNak()
        {
            const int slot = 0;
            int type;
            byte[] yiaddr;
            uint xid;

            byte[] ack = Answerer.BuildReply(Frames.DhcpRequest(slot, 77), slot);
            Check.True(Frames.ReadDhcpReply(ack, out type, out yiaddr, out xid), "ACK parses");
            Check.Equal(5, type, "REQUEST gets ACK");
            Check.BytesEqual(Frames.Ip(slot), yiaddr, "ACK yiaddr");
            Check.Equal(77u, xid, "xid");
            Check.True(Frames.IpChecksumOk(ack) && Frames.TransportChecksumOk(ack), "ACK checksums");
            Dictionary<int, byte[]> options = Frames.ReadOptions(ack, 42 + 240);
            Check.Equal(9, options.Count, "ACK has all nine options");
            Check.BytesEqual(new byte[] { 255, 255, 0, 0 }, options[1], "mask");
            Check.BytesEqual(Frames.GatewayIp, options[3], "router");

            // REQUEST without option 50 and 54 but with ciaddr = slot IP (a renewal): ACK.
            Frames.DhcpSpec renew = new Frames.DhcpSpec();
            renew.MessageType = 3;
            renew.ClientMac = Frames.Mac(slot);
            renew.Ciaddr = Frames.Ip(slot);
            renew.SourceIp = Frames.Ip(slot);
            Check.True(Frames.ReadDhcpReply(Answerer.BuildReply(Frames.Dhcp(renew), slot), out type, out yiaddr, out xid), "renewal answer parses");
            Check.Equal(5, type, "renewal gets ACK");

            // Bare REQUEST (nothing asked for): ACK.
            Frames.DhcpSpec bare = new Frames.DhcpSpec();
            bare.MessageType = 3;
            bare.ClientMac = Frames.Mac(slot);
            Check.True(Frames.ReadDhcpReply(Answerer.BuildReply(Frames.Dhcp(bare), slot), out type, out yiaddr, out xid), "bare request parses");
            Check.Equal(5, type, "bare REQUEST gets ACK");

            // The three ways to get a NAK.
            Frames.DhcpSpec wrongRequested = new Frames.DhcpSpec();
            wrongRequested.MessageType = 3;
            wrongRequested.ClientMac = Frames.Mac(slot);
            wrongRequested.RequestedIp = new byte[] { 192, 168, 1, 23 };
            Frames.DhcpSpec wrongCiaddr = new Frames.DhcpSpec();
            wrongCiaddr.MessageType = 3;
            wrongCiaddr.ClientMac = Frames.Mac(slot);
            wrongCiaddr.Ciaddr = new byte[] { 169, 254, 4, 4 };
            Frames.DhcpSpec wrongServer = new Frames.DhcpSpec();
            wrongServer.MessageType = 3;
            wrongServer.ClientMac = Frames.Mac(slot);
            wrongServer.RequestedIp = Frames.Ip(slot);
            wrongServer.ServerId = new byte[] { 192, 168, 1, 1 };
            Frames.DhcpSpec otherSlotIp = new Frames.DhcpSpec();
            otherSlotIp.MessageType = 3;
            otherSlotIp.ClientMac = Frames.Mac(slot);
            otherSlotIp.RequestedIp = Frames.Ip(slot + 1);
            Frames.DhcpSpec[] naks = { wrongRequested, wrongCiaddr, wrongServer, otherSlotIp };
            for (int i = 0; i < naks.Length; i++)
            {
                naks[i].Xid = (uint)(500 + i);
                byte[] nak = Answerer.BuildReply(Frames.Dhcp(naks[i]), slot);
                Check.True(Frames.ReadDhcpReply(nak, out type, out yiaddr, out xid), "NAK " + i + " parses");
                Check.Equal(6, type, "NAK " + i + " type");
                Check.BytesEqual(Frames.ZeroIp, yiaddr, "NAK " + i + " yiaddr is zero");
                Check.Equal((uint)(500 + i), xid, "NAK " + i + " xid");
                Check.BytesEqual(Frames.BroadcastMac, Bytes.Slice(nak, 0, 6), "NAK " + i + " is broadcast");
                byte[] expected = { 53, 1, 6, 54, 4, 10, 77, 0, 1, 255 };
                Check.BytesEqual(expected, Bytes.Slice(nak, 42 + 240, expected.Length), "NAK " + i + " options");
                for (int k = 42 + 240 + expected.Length; k < nak.Length; k++) Check.Equal(0, (int)nak[k], "NAK padding");
                Check.True(Frames.IpChecksumOk(nak) && Frames.TransportChecksumOk(nak), "NAK " + i + " checksums");
            }
        }

        private static void BroadcastFlagAndAllSlots()
        {
            for (int slot = 0; slot < 8; slot++)
            {
                Frames.DhcpSpec spec = new Frames.DhcpSpec();
                spec.MessageType = 1;
                spec.ClientMac = Frames.Mac(slot);
                spec.BroadcastFlag = (slot % 2) == 0;
                spec.Xid = (uint)(0x1000 + slot);
                byte[] offer = Answerer.BuildReply(Frames.Dhcp(spec), slot);
                int type;
                byte[] yiaddr;
                uint xid;
                Check.True(Frames.ReadDhcpReply(offer, out type, out yiaddr, out xid), "offer for slot " + slot);
                Check.Equal(2, type, "OFFER");
                Check.BytesEqual(new byte[] { 10, 77, 1, (byte)(slot + 1) }, yiaddr, "slot " + slot + " gets 10.77.1." + (slot + 1));
                Check.Equal((uint)(0x1000 + slot), xid, "xid");
                if (spec.BroadcastFlag)
                {
                    Check.BytesEqual(Frames.BroadcastMac, Bytes.Slice(offer, 0, 6), "broadcast flag -> broadcast frame");
                    Check.Equal(0x8000, Frames.U16(offer, 42 + 10), "flags echoed");
                }
                else
                {
                    Check.BytesEqual(Frames.Mac(slot), Bytes.Slice(offer, 0, 6), "no flag -> unicast frame");
                }
                Check.True(Frames.IpChecksumOk(offer) && Frames.TransportChecksumOk(offer), "checksums, slot " + slot);

                // Only the seat's own console is answered.
                for (int other = 0; other < 8; other++)
                {
                    if (other == slot) continue;
                    Check.IsNull(Answerer.BuildReply(Frames.Dhcp(spec), other), "slot " + other + " does not answer slot " + slot + "'s console");
                }
            }
        }

        private static void WhatIsNotAnswered()
        {
            const int slot = 2;
            byte[] discover = Frames.DhcpDiscover(slot, 9);

            Check.False(Answerer.IsAddressRequest(null), "null");
            Check.IsNull(Answerer.BuildReply(null, slot), "null");
            Check.False(Answerer.IsAddressRequest(new byte[0]), "empty");
            Check.IsNull(Answerer.BuildReply(discover, -1), "slot -1");
            Check.IsNull(Answerer.BuildReply(discover, 8), "slot 8");

            // Other DHCP message types: DECLINE 4, RELEASE 7, INFORM 8, and the server's own types.
            int[] types = { 0, 2, 4, 5, 6, 7, 8, 9, 255 };
            for (int i = 0; i < types.Length; i++)
            {
                Frames.DhcpSpec s = new Frames.DhcpSpec();
                s.MessageType = types[i];
                s.ClientMac = Frames.Mac(slot);
                byte[] f = Frames.Dhcp(s);
                Check.False(Answerer.IsAddressRequest(f), "message type " + types[i]);
                Check.IsNull(Answerer.BuildReply(f, slot), "message type " + types[i]);
            }

            Frames.DhcpSpec spec = new Frames.DhcpSpec();
            spec.ClientMac = Frames.Mac(slot);
            spec.BootpOp = 2;
            Check.False(Answerer.IsAddressRequest(Frames.Dhcp(spec)), "BOOTP reply op");
            spec = new Frames.DhcpSpec();
            spec.ClientMac = Frames.Mac(slot);
            spec.Magic = false;
            Check.False(Answerer.IsAddressRequest(Frames.Dhcp(spec)), "no magic cookie");
            spec = new Frames.DhcpSpec();
            spec.ClientMac = Frames.Mac(slot);
            spec.IncludeType = false;
            Check.False(Answerer.IsAddressRequest(Frames.Dhcp(spec)), "no message type option");

            // chaddr of a stranger: it is a request, but nobody's seat.
            spec = new Frames.DhcpSpec();
            spec.ClientMac = new byte[] { 0x00, 0x1A, 0x2B, 0x3C, 0x4D, 0x5E };
            byte[] stranger = Frames.Dhcp(spec);
            Check.True(Answerer.IsAddressRequest(stranger), "a stranger's DISCOVER is still a DISCOVER");
            for (int s = 0; s < 8; s++) Check.IsNull(Answerer.BuildReply(stranger, s), "no seat answers a stranger");

            // Wrong ports, wrong protocol, wrong hardware type.
            byte[] f2 = Frames.Clone(discover);
            Bytes.WriteU16(f2, 36, 68);
            Check.False(Answerer.IsAddressRequest(f2), "destination port 68");
            f2 = Frames.Clone(discover);
            Bytes.WriteU16(f2, 34, 67);
            Check.False(Answerer.IsAddressRequest(f2), "source port 67");
            f2 = Frames.Clone(discover);
            f2[23] = 6;
            Check.False(Answerer.IsAddressRequest(f2), "TCP");
            f2 = Frames.Clone(discover);
            f2[12] = 0x86; f2[13] = 0xDD;
            Check.False(Answerer.IsAddressRequest(f2), "not IPv4");
            f2 = Frames.Clone(discover);
            f2[42 + 1] = 6;
            Check.False(Answerer.IsAddressRequest(f2), "hardware type 6");
            f2 = Frames.Clone(discover);
            f2[42 + 2] = 16;
            Check.False(Answerer.IsAddressRequest(f2), "hardware length 16");
            f2 = Frames.Clone(discover);
            f2[20] = 0x20;
            Check.False(Answerer.IsAddressRequest(f2), "fragment");
            f2 = Frames.Clone(discover);
            Bytes.WriteU16(f2, 38, 7);
            Check.False(Answerer.IsAddressRequest(f2), "UDP length 7");
            f2 = Frames.Clone(discover);
            Bytes.WriteU16(f2, 38, 2000);
            Check.False(Answerer.IsAddressRequest(f2), "UDP length past the datagram");

            // Option list damage.
            f2 = Frames.Clone(discover);
            f2[42 + 240 + 1] = 2;
            Check.False(Answerer.IsAddressRequest(f2), "message type option with length 2");
            f2 = Frames.Clone(discover);
            f2[42 + 240 + 4] = 250;
            Check.False(Answerer.IsAddressRequest(f2), "an option that runs off the end");

            // Every truncation of a good request is simply "not a request".
            for (int n = 0; n < discover.Length; n++)
            {
                byte[] cut = Frames.Truncate(discover, n);
                Check.False(Answerer.IsAddressRequest(cut), "truncated to " + n);
                Check.IsNull(Answerer.BuildReply(cut, slot), "truncated to " + n);
            }
        }

        private static void GatewayArpReply()
        {
            const int slot = 6;
            byte[] request = Frames.ArpRequest(slot, Frames.GatewayIp);
            byte[] reply = Answerer.BuildGatewayArpReply(request);
            byte[] expected = new byte[60];
            byte[] head = {
                0x00, 0x09, 0xBF, 0x77, 0x01, 0x07,     // to the requester
                0x00, 0x09, 0xBF, 0x77, 0x00, 0x01,     // from the gateway
                0x08, 0x06,
                0x00, 0x01, 0x08, 0x00, 6, 4, 0x00, 0x02,
                0x00, 0x09, 0xBF, 0x77, 0x00, 0x01, 10, 77, 0, 1,
                0x00, 0x09, 0xBF, 0x77, 0x01, 0x07, 10, 77, 1, 7 };
            Buffer.BlockCopy(head, 0, expected, 0, head.Length);
            Check.BytesEqual(expected, reply, "gateway ARP reply");

            // A probe (sender 0.0.0.0) is answered to 0.0.0.0, as ARP requires.
            byte[] probe = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(slot), Frames.Mac(slot), Frames.ZeroIp, Frames.ZeroMac, Frames.GatewayIp);
            reply = Answerer.BuildGatewayArpReply(probe);
            Check.NotNull(reply, "probe for the gateway's address is answered");
            Check.BytesEqual(Frames.ZeroIp, Bytes.Slice(reply, 38, 4), "target IP echoed");

            Check.IsNull(Answerer.BuildGatewayArpReply(null), "null");
            Check.IsNull(Answerer.BuildGatewayArpReply(Frames.ArpRequest(slot, Frames.Ip(1))), "request for a console's address");
            Check.IsNull(Answerer.BuildGatewayArpReply(Frames.ArpReply(slot, 1)), "an ARP reply");
            byte[] replyOp = Frames.Arp(2, Frames.BroadcastMac, Frames.Mac(slot), Frames.Mac(slot), Frames.Ip(slot), Frames.ZeroMac, Frames.GatewayIp);
            Check.IsNull(Answerer.BuildGatewayArpReply(replyOp), "operation 2 naming the gateway");
            Check.IsNull(Answerer.BuildGatewayArpReply(Frames.DhcpDiscover(slot, 1)), "not ARP");
            for (int n = 0; n < request.Length; n++)
            {
                Check.IsNull(Answerer.BuildGatewayArpReply(Frames.Truncate(request, n)), "truncated to " + n);
            }
            Check.NotNull(Answerer.BuildGatewayArpReply(Frames.Pad(request, 60)), "padded request");
        }
    }
}
