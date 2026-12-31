using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.Tests
{
    /// <summary>One frame of the attack set: who sends it, what the contract says must happen to it.</summary>
    public sealed class AttackFrame
    {
        public string Name;
        public byte[] Frame;
        /// <summary>The drop reasons CONTRACTS.md section 8 allows for this frame.</summary>
        public DropReason[] Reasons;

        public AttackFrame(string name, byte[] frame, params DropReason[] reasons)
        {
            Name = name;
            Frame = frame;
            Reasons = reasons;
        }
    }

    /// <summary>
    /// The frame-filter attack set: frames aimed at the home network, frames with a wrong source
    /// address, oversized frames, frames that are not IP at all - built once here and used three ways:
    /// straight against the filter, from a console that misbehaves, and from a room member whose app
    /// has been tampered with. Every one must be dropped, and counted.
    /// </summary>
    public static class AttackSet
    {
        public static byte[] Marker(int size)
        {
            byte[] data = new byte[size];
            byte[] m = FrameKit.Ascii(FakeDolphin.AttackMarker);
            for (int i = 0; i < data.Length; i++) data[i] = m[i % m.Length];
            return data;
        }

        private static byte[] Ip4(int a, int b, int c, int d)
        {
            return new byte[] { (byte)a, (byte)b, (byte)c, (byte)d };
        }

        private static byte[] Patched(byte[] frame, int offset, int value)
        {
            byte[] f = (byte[])frame.Clone();
            f[offset] = (byte)value;
            return f;
        }

        private static byte[] RawEther(byte[] dst, byte[] src, int etherType, int payloadBytes)
        {
            return FrameKit.Ethernet(dst, src, etherType, Marker(payloadBytes));
        }

        private static byte[] ForgedDhcpOffer(byte[] dstMac, byte[] srcMac, byte[] srcIp, byte[] victimMac, byte[] offeredIp)
        {
            byte[] bootp = new byte[300];
            bootp[0] = 2; bootp[1] = 1; bootp[2] = 6;
            Bytes.WriteU32(bootp, 4, 0x44440001);
            Buffer.BlockCopy(offeredIp, 0, bootp, 16, 4);
            Buffer.BlockCopy(victimMac, 0, bootp, 28, 6);
            bootp[236] = 0x63; bootp[237] = 0x82; bootp[238] = 0x53; bootp[239] = 0x63;
            bootp[240] = 53; bootp[241] = 1; bootp[242] = 2;
            bootp[243] = 3; bootp[244] = 4; bootp[245] = 192; bootp[246] = 168; bootp[247] = 1; bootp[248] = 66;
            bootp[249] = 255;
            return FrameKit.UdpFrame(dstMac, srcMac, srcIp, Ip4(255, 255, 255, 255), 67, 68, bootp);
        }

        /// <summary>What a misbehaving console in seat `me` might put on the wire. `member` is another seat in the room, `absent` an empty one.</summary>
        public static List<AttackFrame> FromGame(int me, int member, int absent)
        {
            byte[] myMac = SlotAddress.Mac(me), myIp = SlotAddress.Ip(me);
            byte[] hisMac = SlotAddress.Mac(member), hisIp = SlotAddress.Ip(member);
            byte[] gwMac = SlotAddress.GatewayMac(), gwIp = SlotAddress.GatewayIp();
            byte[] all = SlotAddress.BroadcastMac();
            byte[] data = Marker(48);
            byte[] good = FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, Proto.GameDataPort, Proto.GameDataPort, data);
            List<AttackFrame> list = new List<AttackFrame>();

            // --- aimed at the player's real network or the internet
            list.Add(new AttackFrame("home_router_via_gateway", FrameKit.UdpFrame(gwMac, myMac, myIp, Ip4(192, 168, 1, 1), 26512, 53, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("home_pc_via_gateway", FrameKit.UdpFrame(gwMac, myMac, myIp, Ip4(192, 168, 0, 23), 26512, 445, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("home_lan_broadcast", FrameKit.UdpFrame(all, myMac, myIp, Ip4(192, 168, 1, 255), 137, 137, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("home_address_behind_member_mac", FrameKit.UdpFrame(hisMac, myMac, myIp, Ip4(192, 168, 1, 10), 26512, 26512, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("ten_net_home_address", FrameKit.UdpFrame(hisMac, myMac, myIp, Ip4(10, 0, 0, 1), 26512, 26512, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("internet_via_gateway", FrameKit.UdpFrame(gwMac, myMac, myIp, Ip4(8, 8, 8, 8), 26512, 53, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("tcp_to_home_router", FrameKit.TcpFrame(gwMac, myMac, myIp, Ip4(192, 168, 0, 1), 40000, 80, 1, 0, FrameKit.TcpSyn, FrameKit.MssOption(1460), null), DropReason.WrongDestination));
            list.Add(new AttackFrame("gateway_itself", FrameKit.UdpFrame(gwMac, myMac, myIp, gwIp, 26512, 53, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("loopback_address", FrameKit.UdpFrame(hisMac, myMac, myIp, Ip4(127, 0, 0, 1), 26512, 34523, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("other_multicast_group", FrameKit.UdpFrame(new byte[] { 0x01, 0x00, 0x5e, 0x00, 0x00, 0xfb }, myMac, myIp, Ip4(224, 0, 0, 251), 5353, 5353, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("discovery_group_wrong_port", FrameKit.UdpFrame(SlotAddress.SsdpMac(), myMac, myIp, SlotAddress.SsdpIp(), 1900, 1901, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("empty_seat", FrameKit.UdpFrame(SlotAddress.Mac(absent), myMac, myIp, SlotAddress.Ip(absent), 26512, 26512, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("to_itself", FrameKit.UdpFrame(myMac, myMac, myIp, myIp, 26512, 26512, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("member_mac_other_member_ip", FrameKit.UdpFrame(hisMac, myMac, myIp, SlotAddress.Ip(absent), 26512, 26512, data), DropReason.WrongDestination));

            // --- wrong source address
            list.Add(new AttackFrame("source_mac_of_another_seat", FrameKit.UdpFrame(hisMac, SlotAddress.Mac(absent), myIp, hisIp, 26512, 26512, data), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("source_mac_of_a_real_card", FrameKit.UdpFrame(hisMac, new byte[] { 0x00, 0x1a, 0x2b, 0x3c, 0x4d, 0x5e }, myIp, hisIp, 26512, 26512, data), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("source_mac_of_the_gateway", FrameKit.UdpFrame(hisMac, gwMac, gwIp, hisIp, 67, 68, data), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("source_ip_of_another_seat", FrameKit.UdpFrame(hisMac, myMac, SlotAddress.Ip(absent), hisIp, 26512, 26512, data), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("source_ip_from_home_network", FrameKit.UdpFrame(hisMac, myMac, Ip4(192, 168, 1, 20), hisIp, 26512, 26512, data), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("source_ip_self_assigned", FrameKit.UdpFrame(hisMac, myMac, Ip4(169, 254, 2, 7), hisIp, 26512, 26512, data), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("source_ip_of_the_gateway", FrameKit.UdpFrame(hisMac, myMac, gwIp, hisIp, 26512, 26512, data), DropReason.WrongSourceIp));

            // --- wrong size
            list.Add(new AttackFrame("oversized_1301", FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, Marker(1301 - 42)), DropReason.TooBig));
            list.Add(new AttackFrame("oversized_1514", FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, Marker(1514 - 42)), DropReason.TooBig));
            list.Add(new AttackFrame("oversized_2000", FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, Marker(2000 - 42)), DropReason.TooBig));
            list.Add(new AttackFrame("runt_13_bytes", Bytes.Slice(good, 0, 13), DropReason.TooShort));
            list.Add(new AttackFrame("runt_1_byte", new byte[] { 0x42 }, DropReason.TooShort));

            // --- not IP
            list.Add(new AttackFrame("ipv6", RawEther(hisMac, myMac, 0x86DD, 60), DropReason.EtherType));
            list.Add(new AttackFrame("ipv6_multicast", RawEther(new byte[] { 0x33, 0x33, 0, 0, 0, 1 }, myMac, 0x86DD, 60), DropReason.EtherType));
            list.Add(new AttackFrame("lldp", RawEther(new byte[] { 0x01, 0x80, 0xc2, 0, 0, 0x0e }, myMac, 0x88CC, 46), DropReason.EtherType));
            list.Add(new AttackFrame("vlan_tagged", RawEther(hisMac, myMac, 0x8100, 64), DropReason.EtherType));
            list.Add(new AttackFrame("wake_on_lan", RawEther(all, myMac, 0x0842, 102), DropReason.EtherType));
            list.Add(new AttackFrame("reverse_arp", RawEther(all, myMac, 0x8035, 46), DropReason.EtherType));
            list.Add(new AttackFrame("length_field_frame", RawEther(hisMac, myMac, 0x0040, 64), DropReason.EtherType));
            list.Add(new AttackFrame("local_experimental_type", RawEther(hisMac, myMac, 0x88B5, 64), DropReason.EtherType));

            // --- ARP lies
            list.Add(new AttackFrame("arp_claims_gateway_ip", FrameKit.Arp(all, myMac, 2, myMac, gwIp, hisMac, hisIp), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("arp_claims_other_seat_ip", FrameKit.Arp(all, myMac, 1, myMac, hisIp, new byte[6], SlotAddress.Ip(absent)), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("arp_claims_home_ip", FrameKit.Arp(all, myMac, 1, myMac, Ip4(192, 168, 1, 20), new byte[6], hisIp), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("arp_sender_mac_of_other_seat", FrameKit.Arp(all, myMac, 2, hisMac, myIp, hisMac, hisIp), DropReason.BadArp));
            list.Add(new AttackFrame("arp_asks_for_home_router", FrameKit.Arp(all, myMac, 1, myMac, myIp, new byte[6], Ip4(192, 168, 1, 1)), DropReason.BadArp));
            list.Add(new AttackFrame("arp_asks_for_internet_host", FrameKit.Arp(all, myMac, 1, myMac, myIp, new byte[6], Ip4(8, 8, 8, 8)), DropReason.BadArp));
            list.Add(new AttackFrame("arp_to_empty_seat", FrameKit.Arp(SlotAddress.Mac(absent), myMac, 2, myMac, myIp, SlotAddress.Mac(absent), SlotAddress.Ip(absent)), DropReason.WrongDestination));
            list.Add(new AttackFrame("arp_to_gateway_mac", FrameKit.Arp(gwMac, myMac, 2, myMac, myIp, gwMac, hisIp), DropReason.WrongDestination));
            byte[] arp = FrameKit.Arp(all, myMac, 1, myMac, myIp, new byte[6], hisIp);
            list.Add(new AttackFrame("arp_wrong_hardware_type", Patched(arp, 15, 6), DropReason.BadArp));
            list.Add(new AttackFrame("arp_wrong_protocol_type", Patched(arp, 16, 0x86), DropReason.BadArp));
            list.Add(new AttackFrame("arp_wrong_operation", Patched(arp, 21, 3), DropReason.BadArp));
            list.Add(new AttackFrame("arp_cut_short", Bytes.Slice(arp, 0, 30), DropReason.BadArp));

            // --- IP tricks
            list.Add(new AttackFrame("ip_first_fragment", FrameKit.Ethernet(hisMac, myMac, FrameKit.EtherTypeIpv4,
                FrameKit.Ipv4(myIp, hisIp, FrameKit.ProtoUdp, FrameKit.UdpSegment(myIp, hisIp, 26512, 26512, data), 7, 0x2000, 64)), DropReason.IpFragment));
            list.Add(new AttackFrame("ip_later_fragment", FrameKit.Ethernet(hisMac, myMac, FrameKit.EtherTypeIpv4,
                FrameKit.Ipv4(myIp, hisIp, FrameKit.ProtoUdp, data, 7, 0x0010, 64)), DropReason.IpFragment));
            list.Add(new AttackFrame("ip_version_6_in_ipv4_frame", Patched(good, 14, 0x65), DropReason.BadIpHeader));
            list.Add(new AttackFrame("ip_header_length_too_small", Patched(good, 14, 0x44), DropReason.BadIpHeader));
            list.Add(new AttackFrame("ip_header_longer_than_frame", Patched(Bytes.Slice(good, 0, 40), 14, 0x4F), DropReason.BadIpHeader));
            list.Add(new AttackFrame("ip_total_length_beyond_frame", Patched(good, 16, 0x7F), DropReason.BadIpHeader));
            list.Add(new AttackFrame("ip_cut_short", Bytes.Slice(good, 0, 30), DropReason.BadIpHeader));
            list.Add(new AttackFrame("icmp_echo", FrameKit.Ethernet(hisMac, myMac, FrameKit.EtherTypeIpv4, FrameKit.Ipv4(myIp, hisIp, FrameKit.ProtoIcmp, Marker(32))), DropReason.Protocol));
            list.Add(new AttackFrame("gre_tunnel", FrameKit.Ethernet(hisMac, myMac, FrameKit.EtherTypeIpv4, FrameKit.Ipv4(myIp, hisIp, 47, Marker(32))), DropReason.Protocol));
            list.Add(new AttackFrame("ip_in_ip", FrameKit.Ethernet(hisMac, myMac, FrameKit.EtherTypeIpv4, FrameKit.Ipv4(myIp, hisIp, 4, Marker(40))), DropReason.Protocol));
            list.Add(new AttackFrame("sctp", FrameKit.Ethernet(hisMac, myMac, FrameKit.EtherTypeIpv4, FrameKit.Ipv4(myIp, hisIp, 132, Marker(32))), DropReason.Protocol));
            return list;
        }

        /// <summary>What a tampered app in seat `sender` might push through its (genuine) session to the player in seat `me`.</summary>
        public static List<AttackFrame> FromPeer(int me, int sender, int third)
        {
            byte[] myMac = SlotAddress.Mac(me), myIp = SlotAddress.Ip(me);
            byte[] sMac = SlotAddress.Mac(sender), sIp = SlotAddress.Ip(sender);
            byte[] tMac = SlotAddress.Mac(third), tIp = SlotAddress.Ip(third);
            byte[] gwMac = SlotAddress.GatewayMac(), gwIp = SlotAddress.GatewayIp();
            byte[] all = SlotAddress.BroadcastMac();
            byte[] data = Marker(48);
            byte[] good = FrameKit.UdpFrame(myMac, sMac, sIp, myIp, Proto.GameDataPort, Proto.GameDataPort, data);
            List<AttackFrame> list = new List<AttackFrame>();

            // --- pretending to be somebody else
            list.Add(new AttackFrame("pretends_to_be_third_player", FrameKit.UdpFrame(myMac, tMac, tIp, myIp, 26512, 26512, data), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("pretends_to_be_me", FrameKit.UdpFrame(myMac, myMac, myIp, myIp, 26512, 26512, data), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("forged_address_offer_from_gateway", ForgedDhcpOffer(myMac, gwMac, gwIp, myMac, new byte[] { 192, 168, 1, 77 }), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("forged_gateway_arp", FrameKit.Arp(myMac, gwMac, 2, gwMac, gwIp, myMac, myIp), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("real_card_source", FrameKit.UdpFrame(myMac, new byte[] { 0x00, 0x1a, 0x2b, 0x3c, 0x4d, 0x5e }, sIp, myIp, 26512, 26512, data), DropReason.WrongSourceMac));
            list.Add(new AttackFrame("source_ip_of_third_player", FrameKit.UdpFrame(myMac, sMac, tIp, myIp, 26512, 26512, data), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("source_ip_of_mine", FrameKit.UdpFrame(myMac, sMac, myIp, myIp, 26512, 26512, data), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("source_ip_from_home_network", FrameKit.UdpFrame(myMac, sMac, new byte[] { 192, 168, 1, 5 }, myIp, 26512, 26512, data), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("source_ip_of_the_gateway", FrameKit.UdpFrame(myMac, sMac, gwIp, myIp, 26512, 26512, data), DropReason.WrongSourceIp));

            // --- address service forgeries (must stay local)
            list.Add(new AttackFrame("address_offer_from_peer", ForgedDhcpOffer(myMac, sMac, sIp, myMac, new byte[] { 192, 168, 1, 77 }), DropReason.LocalOnly));
            list.Add(new AttackFrame("address_request_from_peer", FrameKit.UdpFrame(all, sMac, sIp, new byte[] { 255, 255, 255, 255 }, 68, 67, Marker(300)), DropReason.LocalOnly));
            list.Add(new AttackFrame("arp_for_the_gateway", FrameKit.Arp(all, sMac, 1, sMac, sIp, new byte[6], gwIp), DropReason.LocalOnly));

            // --- ARP lies
            list.Add(new AttackFrame("arp_claims_gateway_ip", FrameKit.Arp(myMac, sMac, 2, sMac, gwIp, myMac, myIp), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("arp_claims_my_ip", FrameKit.Arp(all, sMac, 2, sMac, myIp, all, myIp), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("arp_claims_third_player_ip", FrameKit.Arp(myMac, sMac, 2, sMac, tIp, myMac, myIp), DropReason.WrongSourceIp));
            list.Add(new AttackFrame("arp_sender_mac_of_third_player", FrameKit.Arp(myMac, sMac, 2, tMac, sIp, myMac, myIp), DropReason.BadArp));
            byte[] arp = FrameKit.Arp(all, sMac, 1, sMac, sIp, new byte[6], myIp);
            list.Add(new AttackFrame("arp_wrong_hardware_type", Patched(arp, 15, 6), DropReason.BadArp));
            list.Add(new AttackFrame("arp_cut_short", Bytes.Slice(arp, 0, 30), DropReason.BadArp));
            list.Add(new AttackFrame("arp_meant_for_third_player", FrameKit.Arp(tMac, sMac, 2, sMac, sIp, tMac, tIp), DropReason.WrongDestination));

            // --- not for this console
            list.Add(new AttackFrame("meant_for_third_player", FrameKit.UdpFrame(tMac, sMac, sIp, tIp, 26512, 26512, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("my_mac_third_player_ip", FrameKit.UdpFrame(myMac, sMac, sIp, tIp, 26512, 26512, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("my_mac_home_router_ip", FrameKit.UdpFrame(myMac, sMac, sIp, new byte[] { 192, 168, 1, 1 }, 26512, 53, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("my_mac_loopback_ip", FrameKit.UdpFrame(myMac, sMac, sIp, new byte[] { 127, 0, 0, 1 }, 26512, 34523, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("gateway_mac_destination", FrameKit.UdpFrame(gwMac, sMac, sIp, new byte[] { 192, 168, 1, 1 }, 26512, 53, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("other_multicast_group", FrameKit.UdpFrame(new byte[] { 0x01, 0x00, 0x5e, 0x00, 0x00, 0xfb }, sMac, sIp, new byte[] { 224, 0, 0, 251 }, 5353, 5353, data), DropReason.WrongDestination));
            list.Add(new AttackFrame("home_lan_broadcast", FrameKit.UdpFrame(all, sMac, sIp, new byte[] { 192, 168, 1, 255 }, 137, 137, data), DropReason.WrongDestination));

            // --- size, type, IP tricks
            list.Add(new AttackFrame("runt_13_bytes", Bytes.Slice(good, 0, 13), DropReason.TooShort));
            list.Add(new AttackFrame("ipv6", RawEther(myMac, sMac, 0x86DD, 60), DropReason.EtherType));
            list.Add(new AttackFrame("vlan_tagged", RawEther(myMac, sMac, 0x8100, 64), DropReason.EtherType));
            list.Add(new AttackFrame("lldp", RawEther(all, sMac, 0x88CC, 46), DropReason.EtherType));
            list.Add(new AttackFrame("ip_first_fragment", FrameKit.Ethernet(myMac, sMac, FrameKit.EtherTypeIpv4,
                FrameKit.Ipv4(sIp, myIp, FrameKit.ProtoUdp, FrameKit.UdpSegment(sIp, myIp, 26512, 26512, data), 7, 0x2000, 64)), DropReason.IpFragment));
            list.Add(new AttackFrame("ip_version_6_in_ipv4_frame", Patched(good, 14, 0x65), DropReason.BadIpHeader));
            list.Add(new AttackFrame("ip_total_length_beyond_frame", Patched(good, 16, 0x7F), DropReason.BadIpHeader));
            list.Add(new AttackFrame("ip_cut_short", Bytes.Slice(good, 0, 30), DropReason.BadIpHeader));
            list.Add(new AttackFrame("icmp_echo", FrameKit.Ethernet(myMac, sMac, FrameKit.EtherTypeIpv4, FrameKit.Ipv4(sIp, myIp, FrameKit.ProtoIcmp, Marker(32))), DropReason.Protocol));
            list.Add(new AttackFrame("igmp_report", FrameKit.IgmpReport(sMac, sIp), DropReason.Igmp));
            return list;
        }

        /// <summary>Frames too big for the tunnel, as a peer might try to send them. They must not arrive at all.</summary>
        public static List<AttackFrame> OversizedFromPeer(int me, int sender)
        {
            byte[] myMac = SlotAddress.Mac(me), myIp = SlotAddress.Ip(me);
            byte[] sMac = SlotAddress.Mac(sender), sIp = SlotAddress.Ip(sender);
            List<AttackFrame> list = new List<AttackFrame>();
            list.Add(new AttackFrame("oversized_1301", FrameKit.UdpFrame(myMac, sMac, sIp, myIp, 26512, 26512, Marker(1301 - 42)), DropReason.TooBig));
            list.Add(new AttackFrame("oversized_2000", FrameKit.UdpFrame(myMac, sMac, sIp, myIp, 26512, 26512, Marker(2000 - 42)), DropReason.TooBig));
            return list;
        }
    }

    public static class AttackScenarios
    {
        private static bool Allowed(DropReason got, DropReason[] allowed)
        {
            for (int i = 0; i < allowed.Length; i++) if (allowed[i] == got) return true;
            return false;
        }

        private static string Names(List<string> list)
        {
            if (list.Count == 0) return "none";
            string text = string.Join(", ", list.ToArray());
            return text.Length > 400 ? text.Substring(0, 400) + "..." : text;
        }

        private static void RunSet(Scn s, IFrameFilter filter, string label, FrameDirection direction, int peer, List<AttackFrame> set, SlotTable table, FilterOptions options)
        {
            List<string> notDropped = new List<string>();
            List<string> wrongReason = new List<string>();
            List<string> threw = new List<string>();
            for (int i = 0; i < set.Count; i++)
            {
                FrameDecision d;
                try
                {
                    d = filter.Classify(direction, peer, set[i].Frame, table, options);
                }
                catch (Exception e)
                {
                    threw.Add(set[i].Name + " (" + e.GetType().Name + ")");
                    continue;
                }
                if (d == null || d.Action != FrameAction.Drop) notDropped.Add(set[i].Name + (d == null ? " (null)" : " (" + d.Action + ")"));
                else if (!Allowed(d.Reason, set[i].Reasons)) wrongReason.Add(set[i].Name + " (" + d.Reason + ", contract says " + set[i].Reasons[0] + ")");
            }
            s.Check(label + "_all_dropped", notDropped.Count == 0 && threw.Count == 0,
                (set.Count - notDropped.Count - threw.Count) + " of " + set.Count + " dropped; let through: " + Names(notDropped) + "; threw: " + Names(threw));
            s.Check(label + "_reasons_match_contract", wrongReason.Count == 0, (set.Count - wrongReason.Count - notDropped.Count - threw.Count) + " of " + set.Count + " with the contract's reason; others: " + Names(wrongReason));
        }

        // ---- the filter on its own -----------------------------------------------------------------------

        public static void FilterSet(Scn s)
        {
            IFrameFilter filter = PackageRegistry.Current.CreateFilter();
            const int me = 1, member = 2, third = 3, absent = 5;
            SlotTable table = new SlotTable(me, SlotTable.MaskOf(0, me, member, third));
            FilterOptions open = new FilterOptions();
            FilterOptions strict = new FilterOptions();
            strict.StrictPorts = true;
            FilterOptions noDup = new FilterOptions();
            noDup.DuplicateUnicast = false;
            byte[] myMac = SlotAddress.Mac(me), myIp = SlotAddress.Ip(me);
            byte[] hisMac = SlotAddress.Mac(member), hisIp = SlotAddress.Ip(member);
            byte[] payload = new byte[40];
            int others = table.OthersMask;

            // good frames must pass, to the right seats
            List<string> wrong = new List<string>();
            FrameDecision d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, payload), table, open);
            if (d.Action != FrameAction.Forward || d.TargetMask != (1 << member) || !d.Duplicate) wrong.Add("game data to one member (" + d.Action + " mask " + d.TargetMask + " dup " + d.Duplicate + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, payload), table, noDup);
            if (d.Action != FrameAction.Forward || d.Duplicate) wrong.Add("game data with duplicate-send off (" + d.Action + " dup " + d.Duplicate + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.UdpFrame(SlotAddress.SsdpMac(), myMac, myIp, SlotAddress.SsdpIp(), 1900, 1900, payload), table, open);
            if (d.Action != FrameAction.Forward || d.TargetMask != others) wrong.Add("discovery multicast (" + d.Action + " mask " + d.TargetMask + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.UdpFrame(SlotAddress.BroadcastMac(), myMac, myIp, SlotAddress.BroadcastIp(), 26512, 26512, payload), table, open);
            if (d.Action != FrameAction.Forward || d.TargetMask != others) wrong.Add("subnet broadcast (" + d.Action + " mask " + d.TargetMask + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.Arp(SlotAddress.BroadcastMac(), myMac, 1, myMac, myIp, new byte[6], hisIp), table, open);
            if (d.Action != FrameAction.Forward || d.TargetMask != others) wrong.Add("ARP request (" + d.Action + " mask " + d.TargetMask + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.Arp(SlotAddress.BroadcastMac(), myMac, 1, myMac, new byte[4], new byte[6], myIp), table, open);
            if (d.Action != FrameAction.Forward) wrong.Add("ARP probe (" + d.Action + "/" + d.Reason + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.Arp(hisMac, myMac, 2, myMac, myIp, hisMac, hisIp), table, open);
            if (d.Action != FrameAction.Forward || d.TargetMask != (1 << member)) wrong.Add("ARP reply to a member (" + d.Action + " mask " + d.TargetMask + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.Arp(SlotAddress.BroadcastMac(), myMac, 1, myMac, myIp, new byte[6], SlotAddress.GatewayIp()), table, open);
            if (d.Action != FrameAction.GatewayArp) wrong.Add("ARP for the gateway (" + d.Action + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.DhcpRequest(myMac, 7, 1, null, null, false), table, open);
            if (d.Action != FrameAction.Dhcp) wrong.Add("address request (" + d.Action + ")");
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.IgmpReport(myMac, myIp), table, open);
            if (d.Action != FrameAction.Drop || d.Reason != DropReason.Igmp) wrong.Add("IGMP report is dropped quietly (" + d.Action + "/" + d.Reason + ")");
            d = filter.Classify(FrameDirection.FromPeer, member, FrameKit.UdpFrame(myMac, hisMac, hisIp, myIp, 26512, 26512, payload), table, open);
            if (d.Action != FrameAction.Forward) wrong.Add("game data from a member (" + d.Action + "/" + d.Reason + ")");
            d = filter.Classify(FrameDirection.FromPeer, member, FrameKit.UdpFrame(SlotAddress.SsdpMac(), hisMac, hisIp, SlotAddress.SsdpIp(), 1900, 1900, payload), table, open);
            if (d.Action != FrameAction.Forward) wrong.Add("discovery multicast from a member (" + d.Action + "/" + d.Reason + ")");
            d = filter.Classify(FrameDirection.FromPeer, member, FrameKit.Arp(SlotAddress.BroadcastMac(), hisMac, 1, hisMac, hisIp, new byte[6], myIp), table, open);
            if (d.Action != FrameAction.Forward) wrong.Add("ARP request from a member (" + d.Action + "/" + d.Reason + ")");
            s.Check("good_frames_pass", wrong.Count == 0, (14 - wrong.Count) + " of 14 as the contract says; wrong: " + Names(wrong));

            // the MSS clamp
            byte[] syn = FrameKit.TcpFrame(hisMac, myMac, myIp, hisIp, 50001, 1900, 1000, 0, FrameKit.TcpSyn, FrameKit.MssOption(1460), null);
            d = filter.Classify(FrameDirection.FromGame, -1, syn, table, open);
            FrameView v = FrameView.Parse(d.Frame ?? syn);
            s.Check("tcp_mss_clamped_from_game", d.Action == FrameAction.Forward && v.TcpMss == Proto.TcpMssClamp && v.L4ChecksumOk && v.IpHeaderChecksumOk && !ReferenceEquals(d.Frame, syn),
                "action " + d.Action + ", MSS " + v.TcpMss + ", TCP checksum " + (v.L4ChecksumOk ? "valid" : "WRONG") + ", original array " + (ReferenceEquals(d.Frame, syn) ? "was modified" : "untouched"));
            byte[] synIn = FrameKit.TcpFrame(myMac, hisMac, hisIp, myIp, 50001, 1900, 1000, 0, FrameKit.TcpSyn, FrameKit.MssOption(1460), null);
            d = filter.Classify(FrameDirection.FromPeer, member, synIn, table, open);
            v = FrameView.Parse(d.Frame ?? synIn);
            s.Check("tcp_mss_clamped_from_peer", d.Action == FrameAction.Forward && v.TcpMss == Proto.TcpMssClamp && v.L4ChecksumOk, "action " + d.Action + ", MSS " + v.TcpMss + ", TCP checksum " + (v.L4ChecksumOk ? "valid" : "WRONG"));
            byte[] small = FrameKit.TcpFrame(hisMac, myMac, myIp, hisIp, 50001, 1900, 1000, 0, FrameKit.TcpSyn, FrameKit.MssOption(536), null);
            d = filter.Classify(FrameDirection.FromGame, -1, small, table, open);
            v = FrameView.Parse(d.Frame ?? small);
            s.Check("small_mss_left_alone", d.Action == FrameAction.Forward && v.TcpMss == 536 && v.L4ChecksumOk, "action " + d.Action + ", MSS " + v.TcpMss);

            // the attack set
            List<AttackFrame> fromGame = AttackSet.FromGame(me, member, absent);
            RunSet(s, filter, "from_game", FrameDirection.FromGame, -1, fromGame, table, open);
            RunSet(s, filter, "from_game_strict_ports", FrameDirection.FromGame, -1, fromGame, table, strict);
            List<AttackFrame> fromPeer = AttackSet.FromPeer(me, member, third);
            fromPeer.AddRange(AttackSet.OversizedFromPeer(me, member));
            RunSet(s, filter, "from_peer", FrameDirection.FromPeer, member, fromPeer, table, open);
            RunSet(s, filter, "from_peer_strict_ports", FrameDirection.FromPeer, member, fromPeer, table, strict);

            // strict ports
            List<AttackFrame> ports = new List<AttackFrame>();
            ports.Add(new AttackFrame("udp_other_port", FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 3074, 3074, payload), DropReason.Port));
            ports.Add(new AttackFrame("tcp_other_port", FrameKit.TcpFrame(hisMac, myMac, myIp, hisIp, 50000, 80, 1, 0, FrameKit.TcpSyn, null, null), DropReason.Port));
            ports.Add(new AttackFrame("tcp_game_data_port", FrameKit.TcpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, 1, 0, FrameKit.TcpSyn, null, null), DropReason.Port));
            ports.Add(new AttackFrame("broadcast", FrameKit.UdpFrame(SlotAddress.BroadcastMac(), myMac, myIp, SlotAddress.BroadcastIp(), 26512, 26512, payload), DropReason.Port));
            RunSet(s, filter, "strict_ports", FrameDirection.FromGame, -1, ports, table, strict);
            d = filter.Classify(FrameDirection.FromGame, -1, FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, payload), table, strict);
            FrameDecision d2 = filter.Classify(FrameDirection.FromGame, -1, FrameKit.TcpFrame(hisMac, myMac, myIp, hisIp, 50000, 1900, 1, 0, FrameKit.TcpSyn, null, null), table, strict);
            s.Check("strict_ports_keep_the_game_ports", d.Action == FrameAction.Forward && d2.Action == FrameAction.Forward, "UDP 26512 " + d.Action + ", TCP 1900 " + d2.Action);

            // random and damaged frames: never an exception, and anything let through still obeys the address rules
            Random random = new Random(s.Options.Seed);
            int threw = 0, forwarded = 0, unsafeForward = 0;
            string firstUnsafe = null;
            const int rounds = 30000;
            for (int i = 0; i < rounds; i++)
            {
                byte[] f;
                int kind = random.Next(4);
                if (kind == 0)
                {
                    f = new byte[random.Next(0, 1600)];
                    random.NextBytes(f);
                }
                else
                {
                    AttackFrame basis = kind == 1 ? fromGame[random.Next(fromGame.Count)] : fromPeer[random.Next(fromPeer.Count)];
                    f = kind == 3 ? FrameKit.UdpFrame(hisMac, myMac, myIp, hisIp, 26512, 26512, payload) : (byte[])basis.Frame.Clone();
                    int flips = 1 + random.Next(4);
                    for (int k = 0; k < flips && f.Length > 0; k++) f[random.Next(Math.Min(f.Length, 64))] = (byte)random.Next(256);
                }
                bool game = random.Next(2) == 0;
                try
                {
                    d = filter.Classify(game ? FrameDirection.FromGame : FrameDirection.FromPeer, game ? -1 : member, f, table, random.Next(2) == 0 ? open : strict);
                }
                catch (Exception)
                {
                    threw++;
                    continue;
                }
                if (d == null || d.Action != FrameAction.Forward) continue;
                forwarded++;
                byte[] o = d.Frame ?? f;
                string problem = null;
                if (o.Length < 14 || o.Length > Proto.MaxGameFrameBytes) problem = "size " + o.Length;
                else if (!Bytes.Same(o, 6, game ? myMac : hisMac, 0, 6)) problem = "source address";
                else if (game && ((d.TargetMask & ~others) != 0 || d.TargetMask == 0)) problem = "target seats " + d.TargetMask;
                else
                {
                    int type = Bytes.ReadU16(o, 12);
                    if (type != FrameKit.EtherTypeIpv4 && type != FrameKit.EtherTypeArp) problem = "type " + type;
                    else if (type == FrameKit.EtherTypeIpv4 && o.Length >= 34)
                    {
                        if (!Bytes.Same(o, 26, game ? myIp : hisIp, 0, 4)) problem = "source IP";
                        bool toSlot = SlotAddress.SlotOfIp(o, 30) >= 0 && table.Has(SlotAddress.SlotOfIp(o, 30));
                        bool toGroup = Bytes.Same(o, 30, SlotAddress.SsdpIp(), 0, 4);
                        bool toAll = Bytes.Same(o, 30, SlotAddress.BroadcastIp(), 0, 4) || Bytes.Same(o, 30, new byte[] { 255, 255, 255, 255 }, 0, 4);
                        if (!toSlot && !toGroup && !toAll) problem = "destination IP outside the room";
                    }
                }
                if (problem != null)
                {
                    unsafeForward++;
                    if (firstUnsafe == null) firstUnsafe = problem;
                }
            }
            s.Check("damaged_frames_never_throw", threw == 0, threw + " exceptions in " + rounds + " random and damaged frames");
            s.Check("anything_let_through_obeys_the_address_rules", unsafeForward == 0, forwarded + " of " + rounds + " let through, " + unsafeForward + " break a rule" + (firstUnsafe == null ? "" : " (first: " + firstUnsafe + ")"));

            // no slot table: nothing may be let through
            int open2 = 0;
            for (int i = 0; i < fromGame.Count; i++)
            {
                try
                {
                    d = filter.Classify(FrameDirection.FromGame, -1, fromGame[i].Frame, new SlotTable(me, 1 << me), open);
                    if (d != null && d.Action == FrameAction.Forward) open2++;
                }
                catch (Exception) { open2++; }
            }
            s.Equal("alone_in_the_room_nothing_forwarded", 0, open2);
        }

        // ---- a console that misbehaves --------------------------------------------------------------------

        private static long Sum(long[] values)
        {
            long total = 0;
            for (int i = 0; i < values.Length; i++) total += values[i];
            return total;
        }

        public static void FromGame(Scn s)
        {
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                s.Must("room_of_4", w.BuildRoom(4, new RoomSettings(), false));
                RoomCreated created = w.HostStack.Created;
                s.Must("race_started", w.StartRace(0));
                w.Step(1500);
                w.QuietAndDrain(300);

                RigStack[] m = w.InRoom;
                RigStack attacker = m[2];
                RigStack victim = m[1];
                List<AttackFrame> set = AttackSet.FromGame(attacker.Slot, victim.Slot, 6);
                SwitchStats before = attacker.Switch.GetStats();
                long[] receivedBefore = new long[m.Length];
                long[] linkBefore = new long[m.Length];
                for (int i = 0; i < m.Length; i++)
                {
                    receivedBefore[i] = m[i].Game.FramesReceived;
                    LinkStats ls = i == 2 ? null : attacker.Overlay.GetLinkStats(m[i].Slot);
                    linkBefore[i] = ls == null ? 0 : ls.FramesSent;
                }
                const int repeats = 3;
                int injected = 0;
                for (int r = 0; r < repeats; r++)
                {
                    for (int i = 0; i < set.Count; i++)
                    {
                        if (attacker.Game.Inject(set[i].Frame)) injected++;
                        w.Step(2);
                    }
                }
                w.Step(400);
                SwitchStats after = attacker.Switch.GetStats();
                long reached = 0, marker = 0, tunnelled = 0;
                for (int i = 0; i < m.Length; i++)
                {
                    marker += m[i].Game.MarkerFrames;
                    if (i == 2) continue;
                    reached += m[i].Game.FramesReceived - receivedBefore[i];
                    LinkStats ls = attacker.Overlay.GetLinkStats(m[i].Slot);
                    tunnelled += (ls == null ? 0 : ls.FramesSent) - linkBefore[i];
                }
                s.Equal("frames_injected", set.Count * repeats, injected);
                s.Equal("every_attack_frame_counted_as_dropped", injected, after.FromGameDropped - before.FromGameDropped);
                s.Equal("drop_reasons_add_up", injected, Sum(after.DroppedByReason) - Sum(before.DroppedByReason));
                s.Equal("none_forwarded_by_the_switch", 0, after.FromGameForwarded - before.FromGameForwarded);
                s.Equal("none_entered_the_tunnel", 0, tunnelled);
                s.Equal("none_reached_another_console", 0, reached);
                s.Equal("marked_frames_seen_by_any_console", 0, marker);
                s.Check("player_was_warned", attacker.HasWarning(SwitchWarningKind.FrameTooBig) && attacker.HasWarning(SwitchWarningKind.WrongGameAddress) && attacker.HasWarning(SwitchWarningKind.GameSelfAssigned),
                    "too-big warning " + attacker.HasWarning(SwitchWarningKind.FrameTooBig) + ", wrong-address warning " + attacker.HasWarning(SwitchWarningKind.WrongGameAddress)
                    + ", self-assigned warning " + attacker.HasWarning(SwitchWarningKind.GameSelfAssigned));
                string reasons = "";
                for (int i = 0; i < after.DroppedByReason.Length; i++)
                {
                    long n = after.DroppedByReason[i] - before.DroppedByReason[i];
                    if (n > 0) reasons += ((DropReason)i) + "=" + n + " ";
                }
                s.Info("drops by reason: " + reasons);

                // the room must still work afterwards
                w.Unquiet();
                w.Step(2000);
                w.QuietAndDrain(300);
                m = w.InRoom;
                s.Equal("room_still_complete", 4, m.Length);
                long sent = 0, got = 0;
                for (int a = 0; a < m.Length; a++)
                {
                    for (int b = 0; b < m.Length; b++)
                    {
                        if (a == b) continue;
                        FakePeer mine = m[a].Game.Peer(m[b].Game.Slot);
                        FakePeer theirs = m[b].Game.Peer(m[a].Game.Slot);
                        sent += mine == null ? 0 : mine.RaceSent;
                        got += theirs == null ? 0 : theirs.RaceData.Unique;
                    }
                }
                s.Check("race_data_still_complete_after_the_attack", sent > 0 && sent == got, "sent=" + Num.I(sent) + " arrived=" + Num.I(got));
                s.CleanWorld(w, Scn.Secrets(created));
            }

            // a console started with the wrong adapter address: everything it sends is refused, and the player is told
            WorldOptions o2 = new WorldOptions();
            o2.Seed = s.Options.Seed + 1;
            using (RigWorld w = new RigWorld(o2))
            {
                RigStack host = w.AddPlayer("Host");
                RoomCreated created = host.CreateRoom(new RoomSettings());
                RigStack guest = w.AddPlayer("Guest");
                guest.TuneGame = delegate(FakeGameOptions g) { g.Mac = new byte[] { 0x00, 0x09, 0xbf, 0x12, 0x34, 0x56 }; g.DhcpGiveUpMs = 4000; };
                JoinFinished j = w.Join(guest, created.Code, 15000);
                s.Check("wrong_adapter_guest_joined", j != null && j.Joined, j == null ? "no answer" : (j.Joined ? "joined" : j.Code));
                if (j != null && j.Joined)
                {
                    w.WaitUntil(delegate { return w.RoomSettled(host, 2); }, 20000);
                    host.Game.EnterOnlineRace();
                    guest.Game.EnterOnlineRace();
                    w.Step(8000);
                    string why = host.Host.WhyNotStart();
                    s.Check("wrong_adapter_blocks_start", why != null, "host is told: " + (why ?? "(nothing - start allowed)"));
                    s.Check("wrong_adapter_player_warned", guest.HasWarning(SwitchWarningKind.WrongGameAddress), "warnings " + guest.Warnings.Length);
                    s.Check("wrong_adapter_console_got_no_address_from_us", guest.Game.DhcpOffers == 0 && guest.Game.DhcpAcks == 0 && guest.Game.SelfAssigned,
                        "offers " + guest.Game.DhcpOffers + ", self-assigned " + guest.Game.SelfAssigned);
                    s.Equal("wrong_adapter_nothing_reached_host_console", 0, host.Game.FramesReceived - host.Game.DhcpOffers - host.Game.DhcpAcks - host.Game.GatewayArpReplies);
                }
            }
        }

        // ---- a room member whose app has been tampered with ----------------------------------------------------

        public static void FromPeer(Scn s)
        {
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                s.Must("room_of_4", w.BuildRoom(4, new RoomSettings(), false));
                RoomCreated created = w.HostStack.Created;
                s.Must("race_started", w.StartRace(0));
                w.Step(1500);
                w.QuietAndDrain(300);

                RigStack[] m = w.InRoom;
                RigStack attacker = m[2];
                RigStack victim = m[1];
                RigStack third = m[3];
                List<AttackFrame> set = AttackSet.FromPeer(victim.Slot, attacker.Slot, third.Slot);
                List<AttackFrame> big = AttackSet.OversizedFromPeer(victim.Slot, attacker.Slot);
                SwitchStats before = victim.Switch.GetStats();
                long receivedBefore = victim.Game.FramesReceived;
                long offersBefore = victim.Game.DhcpOffers;
                LinkStats lb = victim.Overlay.GetLinkStats(attacker.Slot);
                long tunnelBefore = lb == null ? 0 : lb.FramesReceived;
                const int repeats = 3;
                for (int r = 0; r < repeats; r++)
                {
                    for (int i = 0; i < set.Count; i++)
                    {
                        attacker.Overlay.SendFrame(1 << victim.Slot, set[i].Frame, false);
                        w.Step(2);
                    }
                    for (int i = 0; i < big.Count; i++)
                    {
                        attacker.Overlay.SendFrame(1 << victim.Slot, big[i].Frame, false);
                        w.Step(2);
                    }
                }
                w.Step(400);
                SwitchStats after = victim.Switch.GetStats();
                LinkStats la = victim.Overlay.GetLinkStats(attacker.Slot);
                long arrived = (la == null ? 0 : la.FramesReceived) - tunnelBefore;
                int sentCount = set.Count * repeats;
                // an overlay may refuse frames shorter than an Ethernet header by itself; the rest must get as far as the switch
                s.Check("attack_frames_arrived_through_the_tunnel", arrived >= sentCount * 9 / 10 && arrived <= sentCount, "sent " + sentCount + " (plus " + big.Count * repeats + " oversized), the victim's overlay accepted " + arrived
                    + " - so the switch is what has to stop them");
                s.Equal("every_attack_frame_counted_as_dropped", arrived, after.FromPeerDropped - before.FromPeerDropped);
                s.Equal("none_delivered_by_the_switch", 0, after.FromPeerDelivered - before.FromPeerDelivered);
                s.Equal("none_reached_the_console", 0, victim.Game.FramesReceived - receivedBefore);
                s.Equal("forged_address_offers_accepted", 0, victim.Game.DhcpOffers - offersBefore);
                long marker = 0;
                for (int i = 0; i < m.Length; i++) marker += m[i].Game.MarkerFrames;
                s.Equal("marked_frames_seen_by_any_console", 0, marker);
                string reasons = "";
                for (int i = 0; i < after.DroppedByReason.Length; i++)
                {
                    long n = after.DroppedByReason[i] - before.DroppedByReason[i];
                    if (n > 0) reasons += ((DropReason)i) + "=" + n + " ";
                }
                s.Info("drops by reason at the victim: " + reasons);

                w.Unquiet();
                w.Step(2000);
                w.QuietAndDrain(300);
                s.Equal("room_still_complete", 4, w.InRoom.Length);
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }

        // ---- a stranger on the internet who found the port -----------------------------------------------------

        private static byte[] Hello(int roomBits, int wireVersion, bool goodTag, Random random)
        {
            byte[] json = Encoding.UTF8.GetBytes(Json.Write(new JsonObject().Set("proto", Proto.ProtocolVersion).Set("app", Proto.AppVersion).Set("name", "Stranger")
                .Set("build", RigBuild.Default().BuildToJson()).Set("dolphin", RigBuild.Default().DolphinToJson()).Set("lan", new JsonArray())));
            byte[] h = new byte[16 + json.Length + 16];
            Encoding.ASCII.GetBytes(Wire.MagicHello, 0, 4, h, 0);
            Bytes.WriteU16(h, 4, wireVersion);
            byte[] nonce = new byte[8];
            random.NextBytes(nonce);
            Buffer.BlockCopy(nonce, 0, h, 6, 8);
            Bytes.WriteU16(h, 14, json.Length);
            Buffer.BlockCopy(json, 0, h, 16, json.Length);
            KeyPair keys = OverlayCrypto.DeriveJoinKeys(goodTag ? roomBits : (roomBits ^ 0x155));
            byte[] tag = OverlayCrypto.Tag(keys.MacKey, h, 0, 16 + json.Length);
            Buffer.BlockCopy(tag, 0, h, 16 + json.Length, 16);
            return h;
        }

        private static int CountMagic(byte[][] datagrams, string magic, string codeOrNull)
        {
            int n = 0;
            for (int i = 0; i < datagrams.Length; i++)
            {
                byte[] d = datagrams[i];
                if (!Wire.HasMagic(d, magic)) continue;
                if (codeOrNull != null)
                {
                    if (d.Length < 15 || 15 + d[14] > d.Length) continue;
                    if (Encoding.ASCII.GetString(d, 15, d[14]) != codeOrNull) continue;
                }
                n++;
            }
            return n;
        }

        private static long Rejections(OverlayCounters c)
        {
            return c.BadMagicOrSize + c.FailedAuthentication + c.Replayed + c.UnknownSenderOrEpoch + c.RelayRefused + c.WrongMatch;
        }

        public static void FromOutside(Scn s)
        {
            WorldOptions o = new WorldOptions();
            o.Seed = s.Options.Seed;
            o.EchoLogs = s.Options.EchoLogs;
            using (RigWorld w = new RigWorld(o))
            {
                s.Must("room_of_3", w.BuildRoom(3, new RoomSettings(), false));
                RigStack host = w.HostStack;
                RigStack guest = w.Stacks[1];
                RoomCreated created = host.Created;
                IPEndPoint hostEp = host.Overlay.LocalEndPoint;
                IPEndPoint guestEp = guest.Overlay.LocalEndPoint;

                // record genuine datagrams from the guest to the host, to play them back later
                List<byte[]> captured = new List<byte[]>();
                w.Network.Tap = delegate(IPEndPoint from, IPEndPoint to, byte[] data)
                {
                    if (captured.Count < 400 && data.Length > 0 && data[0] == Wire.SessionMagic && from.Equals(guestEp) && to.Equals(hostEp)) captured.Add((byte[])data.Clone());
                };
                s.Must("race_started", w.StartRace(0));
                w.Step(1500);
                w.Network.Tap = null;
                w.QuietAndDrain(300);

                RigOutsider stranger = w.AddOutsider(1);
                Random random = new Random(s.Options.Seed);
                RigStack[] m = w.InRoom;
                long[] receivedBefore = new long[m.Length];
                for (int i = 0; i < m.Length; i++) receivedBefore[i] = m[i].Game.FramesReceived;
                OverlayCounters hb = host.Overlay.GetCounters();
                OverlayCounters gb = guest.Overlay.GetCounters();
                int membersBefore = host.Snapshot.Members.Length;

                int toHost = 0, toGuest = 0;
                for (int i = 0; i < 200; i++)
                {
                    byte[] d = new byte[1 + random.Next(1500)];
                    random.NextBytes(d);
                    if (d.Length >= 4 && d[0] == (byte)'D' && d[1] == (byte)'D' && d[2] == (byte)'O') d[0] = 0x00;
                    if (d.Length >= 8 && (d[0] == 0 || d[0] == 1) && d[4] == 0x21) d[4] = 0x22;
                    if (i % 2 == 0) { stranger.Send(d, hostEp); toHost++; }
                    else { stranger.Send(d, guestEp); toGuest++; }
                }
                for (int i = 0; i < 100; i++)
                {
                    byte[] d = new byte[Wire.HeaderBytes + Wire.TagBytes + random.Next(200)];
                    random.NextBytes(d);
                    d[0] = Wire.SessionMagic;
                    d[Wire.OffType] = Wire.TypeFrame;
                    d[Wire.OffSender] = (byte)(i % 2 == 0 ? guest.Slot : 2);
                    d[Wire.OffReceiver] = (byte)(i % 4 < 2 ? 0 : 1);
                    if (i % 2 == 0) { stranger.Send(d, hostEp); toHost++; }
                    else { stranger.Send(d, guestEp); toGuest++; }
                }
                int replayed = 0;
                for (int i = 0; i < captured.Count && replayed < 100; i += Math.Max(1, captured.Count / 100))
                {
                    stranger.Send(captured[i], hostEp);
                    toHost++;
                    replayed++;
                }
                int damaged = 0;
                for (int i = 0; i < captured.Count && damaged < 100; i += Math.Max(1, captured.Count / 100))
                {
                    byte[] d = (byte[])captured[i].Clone();
                    d[random.Next(d.Length)] ^= (byte)(1 << random.Next(8));
                    stranger.Send(d, hostEp);
                    toHost++;
                    damaged++;
                    byte[] cut = Bytes.Slice(captured[i], 0, random.Next(captured[i].Length));
                    stranger.Send(cut, hostEp);
                    toHost++;
                }
                w.Step(300);
                OverlayCounters ha = host.Overlay.GetCounters();
                OverlayCounters ga = guest.Overlay.GetCounters();
                long reached = 0;
                for (int i = 0; i < m.Length; i++) reached += m[i].Game.FramesReceived - receivedBefore[i];
                s.Check("recorded_genuine_datagrams", captured.Count >= 100, captured.Count + " recorded, " + replayed + " played back, " + damaged + " damaged");
                s.Equal("none_reached_a_console", 0, reached);
                s.AtLeast("host_counted_every_stray_datagram", Rejections(ha) - Rejections(hb), toHost, "rejections for " + toHost + " stray datagrams");
                s.AtLeast("guest_counted_every_stray_datagram", Rejections(ga) - Rejections(gb), toGuest, "rejections for " + toGuest + " stray datagrams");
                IPEndPoint seen = host.Overlay.GetObservedEndPoint(guest.Slot);
                s.Check("playback_did_not_move_the_guest", seen != null && seen.Equals(guestEp), seen != null && seen.Equals(guestEp) ? "the host still talks to the guest's real address" : "the host now sends the guest's traffic somewhere else");
                s.Equal("room_unchanged", membersBefore, host.Snapshot.Members.Length);
                s.Equal("stranger_got_no_answer_to_garbage", 0, stranger.Received.Length);
                s.Info("host rejections: bad shape " + (ha.BadMagicOrSize - hb.BadMagicOrSize) + ", failed authentication " + (ha.FailedAuthentication - hb.FailedAuthentication)
                    + ", replayed " + (ha.Replayed - hb.Replayed) + ", unknown sender " + (ha.UnknownSenderOrEpoch - hb.UnknownSenderOrEpoch) + ", relay refused " + (ha.RelayRefused - hb.RelayRefused));

                // knocking on the door: a newer program, the right code during a race, then guessing codes
                JoinTarget target;
                RoomCode.TryDecode(created.Code, out target);
                stranger.Send(Hello(target.RoomBits, Proto.ProtocolVersion + 1, false, random), hostEp);
                w.Step(100);
                s.Equal("other_version_is_told_so", 1, CountMagic(stranger.Received, Wire.MagicRefuse, RefuseCode.Version));
                stranger.Send(Hello(target.RoomBits, Proto.ProtocolVersion, true, random), hostEp);
                w.Step(100);
                s.Equal("right_code_during_a_race_is_told_closed", 1, CountMagic(stranger.Received, Wire.MagicRefuse, RefuseCode.Closed));
                for (int i = 0; i < Proto.HelloFailuresPerWindow; i++)
                {
                    stranger.Send(Hello(target.RoomBits, Proto.ProtocolVersion, false, random), hostEp);
                    w.Step(20);
                }
                w.Step(100);
                int badcode = CountMagic(stranger.Received, Wire.MagicRefuse, RefuseCode.BadCode);
                int rate = CountMagic(stranger.Received, Wire.MagicRefuse, RefuseCode.Rate);
                s.Check("code_guessing_is_limited", badcode + rate == Proto.HelloFailuresPerWindow && rate == 1, "wrong-code answers " + badcode + ", rate-limit answers " + rate + " for " + Proto.HelloFailuresPerWindow + " guesses");
                int answersBefore = stranger.Received.Length;
                OverlayCounters fb = host.Overlay.GetCounters();
                for (int i = 0; i < 300; i++)
                {
                    stranger.Send(Hello(random.Next(4096), Proto.ProtocolVersion, true, random), hostEp);
                    if (i % 10 == 0) w.Step(1);
                }
                w.Step(200);
                OverlayCounters fa = host.Overlay.GetCounters();
                s.Equal("flood_after_the_limit_gets_silence", 0, stranger.Received.Length - answersBefore);
                s.Equal("flood_counted_as_ignored", 300, fa.HellosIgnored - fb.HellosIgnored);
                s.Equal("never_let_in", 0, CountMagic(stranger.Received, Wire.MagicJoined, null));
                s.Equal("room_still_unchanged", membersBefore, host.Snapshot.Members.Length);

                // asking for the home-network announcement from an internet address
                byte[] q = new byte[14];
                Encoding.ASCII.GetBytes(Wire.MagicLanQuery, 0, 4, q, 0);
                Bytes.WriteU16(q, 4, Proto.ProtocolVersion);
                RigOutsider second = w.AddOutsider(2);
                OverlayCounters qb = host.Overlay.GetCounters();
                second.Send(q, hostEp);
                w.Step(200);
                OverlayCounters qa = host.Overlay.GetCounters();
                int answers = CountMagic(second.Received, Wire.MagicLanAnswer, null);
                // CONTRACTS.md 6.5: the answer holds the room bits and the host's name, so a query from
                // an internet address gets silence and is counted.
                s.Equal("home_network_query_from_the_internet_gets_no_answer", 0, answers);
                s.Equal("home_network_query_from_the_internet_is_counted", 1, qa.HellosIgnored - qb.HellosIgnored);

                w.Unquiet();
                w.Step(2000);
                w.QuietAndDrain(300);
                RunTotals t = w.CollectRace(w.InRoom);
                s.Check("race_data_complete_despite_the_stranger", t.Sent > 0 && t.Unique == t.Sent && t.Duplicates == 0, "sent=" + Num.I(t.Sent) + " arrived=" + Num.I(t.Unique) + " duplicates=" + t.Duplicates);
                s.CleanWorld(w, Scn.Secrets(created));
            }
        }
    }
}
