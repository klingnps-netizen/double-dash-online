using System;
using System.Collections.Generic;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>Every row of CONTRACTS.md section 8, with hand-built frames.</summary>
    internal static class FilterTests
    {
        // I am slot 2. Members: 0, 2, 3, 5. Absent: 1, 4, 6, 7.
        private const int Me = 2;
        private const int Friend = 3;
        private const int Other = 5;
        private const int Absent = 1;
        private static readonly SlotTable Table = new SlotTable(Me, SlotTable.MaskOf(0, 2, 3, 5));
        private static readonly int Others = SlotTable.MaskOf(0, 3, 5);
        private static readonly IFrameFilter Filter = L2Factory.CreateFilter();

        public static void Register(TestRunner r)
        {
            r.Add("filter.game_size_source_ethertype", GameSizeSourceEtherType);
            r.Add("filter.game_arp", GameArp);
            r.Add("filter.game_ipv4_header", GameIpv4Header);
            r.Add("filter.game_ipv4_rules", GameIpv4Rules);
            r.Add("filter.peer_rules", PeerRules);
            r.Add("filter.strict_ports", StrictPorts);
            r.Add("filter.mss_clamp", MssClamp);
            r.Add("filter.local_traffic_never_forwarded", LocalTrafficNeverForwarded);
            r.Add("filter.null_and_odd_inputs", NullAndOddInputs);
            r.Add("filter.masks_follow_membership", MasksFollowMembership);
        }

        private static FilterOptions Loose()
        {
            return new FilterOptions();
        }

        private static FilterOptions Strict()
        {
            FilterOptions o = new FilterOptions();
            o.StrictPorts = true;
            return o;
        }

        private static FrameDecision G(byte[] frame)
        {
            return Filter.Classify(FrameDirection.FromGame, -1, frame, Table, Loose());
        }

        private static FrameDecision G(byte[] frame, FilterOptions o)
        {
            return Filter.Classify(FrameDirection.FromGame, -1, frame, Table, o);
        }

        private static FrameDecision P(int slot, byte[] frame)
        {
            return Filter.Classify(FrameDirection.FromPeer, slot, frame, Table, Loose());
        }

        private static FrameDecision P(int slot, byte[] frame, FilterOptions o)
        {
            return Filter.Classify(FrameDirection.FromPeer, slot, frame, Table, o);
        }

        internal static void Dropped(FrameDecision d, DropReason reason, string what)
        {
            Check.NotNull(d, what);
            Check.Equal(FrameAction.Drop, d.Action, what + " (action)");
            Check.Equal(reason, d.Reason, what + " (reason)");
        }

        internal static void Forwarded(FrameDecision d, int mask, bool duplicate, string what)
        {
            Check.NotNull(d, what);
            Check.Equal(FrameAction.Forward, d.Action, what + " (action, reason " + d.Reason + ")");
            Check.Equal(mask, d.TargetMask, what + " (mask)");
            Check.Equal(duplicate, d.Duplicate, what + " (duplicate)");
            Check.NotNull(d.Frame, what + " (frame)");
        }

        // ------------------------------------------------------------------ G1 - G4

        private static void GameSizeSourceEtherType()
        {
            Dropped(G(new byte[0]), DropReason.TooShort, "empty frame");
            Dropped(G(new byte[13]), DropReason.TooShort, "13 bytes");

            // Exactly 1300 bytes passes, 1301 does not.
            byte[] biggest = Frames.GameData(Me, Friend, 1300 - 42, 1);
            Check.Equal(1300, biggest.Length, "test frame size");
            Forwarded(G(biggest), 1 << Friend, true, "1300 bytes");
            byte[] tooBig = Frames.GameData(Me, Friend, 1301 - 42, 1);
            Dropped(G(tooBig), DropReason.TooBig, "1301 bytes");
            Dropped(G(new byte[2047]), DropReason.TooBig, "2047 bytes of zeros");

            // Source address must be my slot's.
            Dropped(G(Frames.GameData(Friend, Other, 20, 1)), DropReason.WrongSourceMac, "another member's address as source");
            byte[] fromGateway = Frames.GameData(Me, Friend, 20, 1);
            Buffer.BlockCopy(Frames.GatewayMac, 0, fromGateway, 6, 6);
            Dropped(G(fromGateway), DropReason.WrongSourceMac, "gateway address as source");
            byte[] fromStranger = Frames.GameData(Me, Friend, 20, 1);
            fromStranger[6] = 0x02; fromStranger[7] = 0x11; fromStranger[8] = 0x22;
            Dropped(G(fromStranger), DropReason.WrongSourceMac, "foreign address as source");
            byte[] slotNine = Frames.GameData(Me, Friend, 20, 1);
            slotNine[11] = 9;
            Dropped(G(slotNine), DropReason.WrongSourceMac, "address 00:09:bf:77:01:09");

            // Only ARP and IPv4.
            byte[] ipv6 = Frames.Eth(Frames.Mac(Friend), Frames.Mac(Me), 0x86DD, new byte[60]);
            Dropped(G(ipv6), DropReason.EtherType, "IPv6");
            byte[] vlan = Frames.Eth(Frames.Mac(Friend), Frames.Mac(Me), 0x8100, new byte[60]);
            Dropped(G(vlan), DropReason.EtherType, "VLAN tag");
            byte[] llc = Frames.Eth(Frames.BroadcastMac, Frames.Mac(Me), 0x0040, new byte[60]);
            Dropped(G(llc), DropReason.EtherType, "802.3 length field");

            // Header only.
            Dropped(G(Frames.Eth(Frames.Mac(Friend), Frames.Mac(Me), 0x0800, new byte[0])), DropReason.BadIpHeader, "IPv4 with no header");
            Dropped(G(Frames.Eth(Frames.BroadcastMac, Frames.Mac(Me), 0x0806, new byte[0])), DropReason.BadArp, "ARP with no body");
        }

        // ------------------------------------------------------------------ A1 - A7

        private static void GameArp()
        {
            byte[] request = Frames.ArpRequest(Me, Frames.Ip(Friend));
            FrameDecision d = G(request);
            Forwarded(d, Others, true, "A5 broadcast request");
            Check.True(object.ReferenceEquals(request, d.Frame), "ARP is forwarded untouched");

            Forwarded(G(Frames.Pad(request, 60)), Others, true, "A5 padded to 60 bytes");
            Forwarded(G(Frames.ArpRequest(Me, Frames.Ip(7))), Others, true, "A5 request for an empty seat's address still floods");

            byte[] probe = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Me), Frames.Mac(Me), Frames.ZeroIp, Frames.ZeroMac, Frames.Ip(Me));
            Forwarded(G(probe), Others, true, "A2/A5 address probe (sender 0.0.0.0)");
            byte[] gratuitous = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Me), Frames.Mac(Me), Frames.Ip(Me), Frames.ZeroMac, Frames.Ip(Me));
            Forwarded(G(gratuitous), Others, true, "gratuitous ARP");

            // A3: the gateway is answered locally.
            byte[] forGateway = Frames.ArpRequest(Me, Frames.GatewayIp);
            d = G(forGateway);
            Check.Equal(FrameAction.GatewayArp, d.Action, "A3 action");
            Check.Equal(0, d.TargetMask, "A3 goes to nobody");
            byte[] replyToGateway = Frames.Arp(2, Frames.GatewayMac, Frames.Mac(Me), Frames.Mac(Me), Frames.Ip(Me), Frames.GatewayMac, Frames.GatewayIp);
            Dropped(G(replyToGateway), DropReason.BadArp, "A4 ARP reply aimed at the gateway");

            // A4: target must be a slot address.
            Dropped(G(Frames.ArpRequest(Me, new byte[] { 192, 168, 1, 1 })), DropReason.BadArp, "A4 home-network target");
            Dropped(G(Frames.ArpRequest(Me, new byte[] { 10, 77, 1, 9 })), DropReason.BadArp, "A4 10.77.1.9");
            Dropped(G(Frames.ArpRequest(Me, new byte[] { 10, 77, 1, 0 })), DropReason.BadArp, "A4 10.77.1.0");
            Dropped(G(Frames.ArpRequest(Me, new byte[] { 10, 77, 2, 1 })), DropReason.BadArp, "A4 10.77.2.1");
            Dropped(G(Frames.ArpRequest(Me, new byte[] { 169, 254, 3, 4 })), DropReason.BadArp, "A4 self-assigned target");

            // A1: sender hardware address.
            byte[] wrongSha = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Me), Frames.Mac(Friend), Frames.Ip(Me), Frames.ZeroMac, Frames.Ip(Friend));
            Dropped(G(wrongSha), DropReason.BadArp, "A1 sender hardware address of another seat");
            // A2: sender IP.
            byte[] wrongSpa = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Me), Frames.Mac(Me), Frames.Ip(Friend), Frames.ZeroMac, Frames.Ip(Other));
            Dropped(G(wrongSpa), DropReason.WrongSourceIp, "A2 sender IP of another seat");
            byte[] selfAssigned = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Me), Frames.Mac(Me), new byte[] { 169, 254, 9, 9 }, Frames.ZeroMac, Frames.Ip(Other));
            Dropped(G(selfAssigned), DropReason.WrongSourceIp, "A2 self-assigned sender IP");
            byte[] gatewaySpa = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Me), Frames.Mac(Me), Frames.GatewayIp, Frames.ZeroMac, Frames.Ip(Other));
            Dropped(G(gatewaySpa), DropReason.WrongSourceIp, "A2 claiming the gateway's IP");

            // A6: unicast to a member.
            FilterOptions noDup = new FilterOptions();
            noDup.DuplicateUnicast = false;
            Forwarded(G(Frames.ArpReply(Me, Friend)), 1 << Friend, true, "A6 unicast reply, duplicate on");
            Forwarded(G(Frames.ArpReply(Me, Friend), noDup), 1 << Friend, false, "A6 unicast reply, duplicate off");
            Forwarded(G(request, noDup), Others, true, "A5 broadcast is duplicated even with dup_send off");

            // A7
            Dropped(G(Frames.ArpReply(Me, Absent)), DropReason.WrongDestination, "A7 to an empty seat");
            Dropped(G(Frames.ArpReply(Me, Me)), DropReason.WrongDestination, "A7 to myself");
            byte[] toGatewayMac = Frames.Arp(2, Frames.GatewayMac, Frames.Mac(Me), Frames.Mac(Me), Frames.Ip(Me), Frames.GatewayMac, Frames.Ip(Friend));
            Dropped(G(toGatewayMac), DropReason.WrongDestination, "A7 to the gateway's address");
            byte[] toGroup = Frames.Arp(1, Frames.SsdpMac, Frames.Mac(Me), Frames.Mac(Me), Frames.Ip(Me), Frames.ZeroMac, Frames.Ip(Friend));
            Dropped(G(toGroup), DropReason.WrongDestination, "A7 to a multicast address");

            // Malformed.
            byte[] bad = Frames.Clone(request);
            bad[15] = 6;
            Dropped(G(bad), DropReason.BadArp, "hardware type 6");
            bad = Frames.Clone(request);
            bad[16] = 0x86; bad[17] = 0xDD;
            Dropped(G(bad), DropReason.BadArp, "protocol type IPv6");
            bad = Frames.Clone(request);
            bad[18] = 8;
            Dropped(G(bad), DropReason.BadArp, "hardware size 8");
            bad = Frames.Clone(request);
            bad[19] = 16;
            Dropped(G(bad), DropReason.BadArp, "protocol size 16");
            bad = Frames.Clone(request);
            bad[21] = 3;
            Dropped(G(bad), DropReason.BadArp, "operation 3");
            bad = Frames.Clone(request);
            bad[21] = 0;
            Dropped(G(bad), DropReason.BadArp, "operation 0");
            Dropped(G(Frames.Truncate(request, 41)), DropReason.BadArp, "41 bytes");
            Dropped(G(Frames.Truncate(request, 14)), DropReason.BadArp, "header only");
        }

        // ------------------------------------------------------------------ IPv4 header

        private static void GameIpv4Header()
        {
            byte[] good = Frames.GameData(Me, Friend, 40, 7);
            Forwarded(G(good), 1 << Friend, true, "baseline");

            byte[] f = Frames.Clone(good);
            f[14] = 0x65;
            Dropped(G(f), DropReason.BadIpHeader, "version 6");
            f = Frames.Clone(good);
            f[14] = 0x44;
            Dropped(G(f), DropReason.BadIpHeader, "header length 16");
            f = Frames.Clone(good);
            f[14] = 0x40;
            Dropped(G(f), DropReason.BadIpHeader, "header length 0");
            f = Frames.Truncate(good, 40);
            f[14] = 0x4F;
            f[16] = 0; f[17] = 26;
            Dropped(G(f), DropReason.BadIpHeader, "header length 60 in a 40-byte frame");
            f = Frames.Clone(good);
            f[16] = 0xFF; f[17] = 0xFF;
            Dropped(G(f), DropReason.BadIpHeader, "total length 65535");
            f = Frames.Clone(good);
            Bytes.WriteU16(f, 16, good.Length - 14 + 1);
            Dropped(G(f), DropReason.BadIpHeader, "total length one more than the frame holds");
            f = Frames.Clone(good);
            Bytes.WriteU16(f, 16, 19);
            Dropped(G(f), DropReason.BadIpHeader, "total length under the header length");
            Dropped(G(Frames.Truncate(good, 33)), DropReason.BadIpHeader, "33 bytes");

            // Padding after the datagram is fine.
            Forwarded(G(Frames.Pad(good, good.Length + 18)), 1 << Friend, true, "trailing padding");

            // I1 fragments.
            f = Frames.Clone(good);
            f[20] = 0x20;
            Dropped(G(f), DropReason.IpFragment, "more-fragments flag");
            f = Frames.Clone(good);
            f[21] = 0x01;
            Dropped(G(f), DropReason.IpFragment, "fragment offset 1");
            f = Frames.Clone(good);
            f[20] = 0x1F; f[21] = 0xFF;
            Dropped(G(f), DropReason.IpFragment, "fragment offset 8191");
            f = Frames.Clone(good);
            f[20] = 0x40;
            Forwarded(G(f), 1 << Friend, true, "don't-fragment flag alone");

            // Transport header cut off.
            f = Frames.Clone(good);
            Bytes.WriteU16(f, 16, 20 + 4);
            Dropped(G(f), DropReason.BadIpHeader, "UDP header cut to 4 bytes");
            byte[] tcp = Frames.TcpData(Me, Friend, 40000, 1900, 10);
            Forwarded(G(tcp), 1 << Friend, true, "TCP baseline");
            f = Frames.Clone(tcp);
            Bytes.WriteU16(f, 16, 20 + 12);
            Dropped(G(f), DropReason.BadIpHeader, "TCP header cut to 12 bytes");
            f = Frames.Clone(tcp);
            f[34 + 12] = 0x40;
            Dropped(G(f), DropReason.BadIpHeader, "TCP data offset 16 bytes");
            f = Frames.Clone(tcp);
            f[34 + 12] = 0xF0;
            Dropped(G(f), DropReason.BadIpHeader, "TCP data offset past the end");

            // IP options: ports are read after a 24-byte header.
            byte[] udp = new byte[8 + 6];
            Bytes.WriteU16(udp, 0, 26512);
            Bytes.WriteU16(udp, 2, 26512);
            Bytes.WriteU16(udp, 4, udp.Length);
            byte[] ipPart = new byte[24 + udp.Length];
            ipPart[0] = 0x46;
            Bytes.WriteU16(ipPart, 2, ipPart.Length);
            ipPart[8] = 64;
            ipPart[9] = 17;
            Buffer.BlockCopy(Frames.Ip(Me), 0, ipPart, 12, 4);
            Buffer.BlockCopy(Frames.Ip(Friend), 0, ipPart, 16, 4);
            ipPart[20] = 1; ipPart[21] = 1; ipPart[22] = 1; ipPart[23] = 0;
            Buffer.BlockCopy(udp, 0, ipPart, 24, udp.Length);
            byte[] withOptions = Frames.Eth(Frames.Mac(Friend), Frames.Mac(Me), 0x0800, ipPart);
            Forwarded(G(withOptions), 1 << Friend, true, "24-byte IP header");
            FrameDecision strict = G(withOptions, Strict());
            Forwarded(strict, 1 << Friend, true, "24-byte IP header, ports read at the right place");
        }

        // ------------------------------------------------------------------ I2 - I9

        private static void GameIpv4Rules()
        {
            // I2: DHCP is local.
            FrameDecision d = G(Frames.DhcpDiscover(Me, 1));
            Check.Equal(FrameAction.Dhcp, d.Action, "I2 DISCOVER");
            Check.Equal(0, d.TargetMask, "I2 goes to nobody");
            Check.Equal(FrameAction.Dhcp, G(Frames.DhcpRequest(Me, 1)).Action, "I2 REQUEST");
            Frames.DhcpSpec renew = new Frames.DhcpSpec();
            renew.MessageType = 3;
            renew.ClientMac = Frames.Mac(Me);
            renew.SourceIp = Frames.Ip(Me);
            renew.Ciaddr = Frames.Ip(Me);
            Check.Equal(FrameAction.Dhcp, G(Frames.Dhcp(renew)).Action, "I2 renewal from the slot IP");
            Check.Equal(FrameAction.Dhcp, G(Frames.UdpUnicast(Me, Friend, 68, 67, 300)).Action, "I2 UDP 68->67 sent straight at a member stays local");
            Check.Equal(FrameAction.Dhcp, G(Frames.DhcpDiscover(Me, 1), Strict()).Action, "I2 in strict mode");
            Dropped(G(Frames.UdpBroadcast(Me, Frames.LimitedBroadcastIp, 67, 68, 300)), DropReason.LocalOnly, "a console playing DHCP server (broadcast)");
            Dropped(G(Frames.UdpUnicast(Me, Friend, 67, 68, 300)), DropReason.LocalOnly, "a console playing DHCP server (unicast)");

            // I3
            Dropped(G(Frames.Igmp(Me)), DropReason.Igmp, "I3 IGMP report");
            byte[] igmpNoAddress = Frames.Ipv4(Frames.SsdpMac, Frames.Mac(Me), Frames.ZeroIp, Frames.SsdpIp, 2, new byte[8]);
            Dropped(G(igmpNoAddress), DropReason.Igmp, "I3 IGMP before the console has an address");

            // I4
            byte[] wrongIp = Frames.Udp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Other), Frames.Ip(Friend), 26512, 26512, new byte[20]);
            Dropped(G(wrongIp), DropReason.WrongSourceIp, "I4 another seat's IP");
            byte[] linkLocal = Frames.Udp(Frames.SsdpMac, Frames.Mac(Me), new byte[] { 169, 254, 7, 7 }, Frames.SsdpIp, 1900, 1900, new byte[160]);
            Dropped(G(linkLocal), DropReason.WrongSourceIp, "I4 self-assigned 169.254 address");
            byte[] noIp = Frames.Udp(Frames.BroadcastMac, Frames.Mac(Me), Frames.ZeroIp, Frames.LimitedBroadcastIp, 5000, 5000, new byte[20]);
            Dropped(G(noIp), DropReason.WrongSourceIp, "I4 source 0.0.0.0 that is not DHCP");
            byte[] gatewayIp = Frames.Udp(Frames.Mac(Friend), Frames.Mac(Me), Frames.GatewayIp, Frames.Ip(Friend), 26512, 26512, new byte[20]);
            Dropped(G(gatewayIp), DropReason.WrongSourceIp, "I4 claiming the gateway's IP");
            byte[] realIp = Frames.Udp(Frames.Mac(Friend), Frames.Mac(Me), new byte[] { 192, 168, 1, 50 }, Frames.Ip(Friend), 26512, 26512, new byte[20]);
            Dropped(G(realIp), DropReason.WrongSourceIp, "I4 a home-network source IP");

            // I5
            Dropped(G(Frames.Icmp(Me, Friend)), DropReason.Protocol, "I5 ICMP");
            Dropped(G(Frames.Ipv4(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.Ip(Friend), 47, new byte[24])), DropReason.Protocol, "I5 GRE");

            // I6
            byte[] ssdp = Frames.Ssdp(Me, 1900, 200);
            d = G(ssdp);
            Forwarded(d, Others, true, "I6 discovery multicast");
            Check.True(object.ReferenceEquals(ssdp, d.Frame), "I6 frame untouched");
            Forwarded(G(Frames.Ssdp(Me, 3074, 200)), Others, true, "I6 from another source port");
            FilterOptions noDup = new FilterOptions();
            noDup.DuplicateUnicast = false;
            Forwarded(G(ssdp, noDup), Others, true, "I6 multicast is duplicated even with dup_send off");
            Forwarded(G(ssdp, Strict()), Others, true, "I6 in strict mode");
            byte[] otherGroup = Frames.Udp(Frames.SsdpMac, Frames.Mac(Me), Frames.Ip(Me), new byte[] { 239, 255, 255, 251 }, 1900, 1900, new byte[50]);
            Dropped(G(otherGroup), DropReason.WrongDestination, "I9 group address / IP mismatch");
            byte[] otherMulticast = Frames.Udp(new byte[] { 0x01, 0x00, 0x5E, 0x00, 0x00, 0xFB }, Frames.Mac(Me), Frames.Ip(Me), new byte[] { 224, 0, 0, 251 }, 5353, 5353, new byte[50]);
            Dropped(G(otherMulticast), DropReason.WrongDestination, "I9 mDNS multicast");
            byte[] ssdpWrongPort = Frames.Udp(Frames.SsdpMac, Frames.Mac(Me), Frames.Ip(Me), Frames.SsdpIp, 1900, 1901, new byte[50]);
            Dropped(G(ssdpWrongPort), DropReason.WrongDestination, "I9 group, port 1901");
            byte[] ssdpTcp = Frames.Tcp(Frames.SsdpMac, Frames.Mac(Me), Frames.Ip(Me), Frames.SsdpIp, 1900, 1900, 0x02, null, null);
            Dropped(G(ssdpTcp), DropReason.WrongDestination, "I9 TCP to the group");

            // I7
            Forwarded(G(Frames.UdpBroadcast(Me, Frames.LimitedBroadcastIp, 26512, 26512, 30)), Others, true, "I7 255.255.255.255");
            Forwarded(G(Frames.UdpBroadcast(Me, Frames.SubnetBroadcastIp, 26512, 26512, 30)), Others, true, "I7 10.77.255.255");
            Forwarded(G(Frames.UdpBroadcast(Me, Frames.SubnetBroadcastIp, 26512, 26512, 30), noDup), Others, true, "I7 duplicated even with dup_send off");
            Dropped(G(Frames.UdpBroadcast(Me, Frames.LimitedBroadcastIp, 26512, 26512, 30), Strict()), DropReason.Port, "I7 strict mode");
            Dropped(G(Frames.UdpBroadcast(Me, Frames.Ip(Friend), 26512, 26512, 30)), DropReason.WrongDestination, "I9 broadcast address with a unicast IP");
            Dropped(G(Frames.UdpBroadcast(Me, new byte[] { 192, 168, 1, 255 }, 26512, 26512, 30)), DropReason.WrongDestination, "I9 another network's broadcast");
            byte[] tcpBroadcast = Frames.Tcp(Frames.BroadcastMac, Frames.Mac(Me), Frames.Ip(Me), Frames.LimitedBroadcastIp, 1900, 1900, 0x02, null, null);
            Dropped(G(tcpBroadcast), DropReason.WrongDestination, "I9 TCP broadcast");
            byte[] subnetToUnicastMac = Frames.Udp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.SubnetBroadcastIp, 26512, 26512, new byte[30]);
            Dropped(G(subnetToUnicastMac), DropReason.WrongDestination, "I9 broadcast IP to a unicast address");

            // I8
            byte[] data = Frames.GameData(Me, Friend, 64, 3);
            d = G(data);
            Forwarded(d, 1 << Friend, true, "I8 game data, duplicate on");
            Check.True(object.ReferenceEquals(data, d.Frame), "I8 UDP untouched");
            Forwarded(G(data, noDup), 1 << Friend, false, "I8 game data, duplicate off");
            Forwarded(G(Frames.GameData(Me, 0, 64, 3)), 1 << 0, true, "I8 to the host");
            Forwarded(G(Frames.UdpUnicast(Me, Other, 4000, 5000, 10)), 1 << Other, true, "I8 any port when not strict");
            Forwarded(G(Frames.TcpData(Me, Other, 4000, 1900, 100)), 1 << Other, true, "I8 TCP");

            // I9
            Dropped(G(Frames.GameData(Me, Absent, 64, 3)), DropReason.WrongDestination, "I9 empty seat");
            Dropped(G(Frames.GameData(Me, Me, 64, 3)), DropReason.WrongDestination, "I9 to myself");
            byte[] mismatch = Frames.Udp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.Ip(Other), 26512, 26512, new byte[20]);
            Dropped(G(mismatch), DropReason.WrongDestination, "I9 address of one member, IP of another");
            byte[] toGateway = Frames.Udp(Frames.GatewayMac, Frames.Mac(Me), Frames.Ip(Me), Frames.GatewayIp, 5000, 53, new byte[20]);
            Dropped(G(toGateway), DropReason.WrongDestination, "I9 DNS question to the gateway");
            byte[] toInternet = Frames.Udp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), new byte[] { 8, 8, 8, 8 }, 5000, 53, new byte[20]);
            Dropped(G(toInternet), DropReason.WrongDestination, "I9 an internet IP behind a member's address");
            byte[] toInternetViaGateway = Frames.Tcp(Frames.GatewayMac, Frames.Mac(Me), Frames.Ip(Me), new byte[] { 93, 184, 216, 34 }, 40000, 80, 0x02, null, null);
            Dropped(G(toInternetViaGateway), DropReason.WrongDestination, "I9 an internet IP through the gateway");
            byte[] toHomeNetwork = Frames.Udp(Frames.BroadcastMac, Frames.Mac(Me), Frames.Ip(Me), new byte[] { 192, 168, 1, 1 }, 5000, 5000, new byte[20]);
            Dropped(G(toHomeNetwork), DropReason.WrongDestination, "I9 a home-network IP");
        }

        // ------------------------------------------------------------------ P1 - P14

        private static void PeerRules()
        {
            // P1
            Dropped(P(Friend, new byte[13]), DropReason.TooShort, "P1 short");
            Dropped(P(Friend, Frames.GameData(Friend, Me, 1301 - 42, 1)), DropReason.TooBig, "P1 big");
            Forwarded(P(Friend, Frames.GameData(Friend, Me, 1300 - 42, 1)), 0, false, "P1 1300 bytes");

            // P2: the sender slot is who the overlay says it is.
            byte[] good = Frames.GameData(Friend, Me, 50, 9);
            FrameDecision d = P(Friend, good);
            Forwarded(d, 0, false, "P13 game data for me");
            Check.True(object.ReferenceEquals(good, d.Frame), "delivered untouched");
            Dropped(P(Other, good), DropReason.WrongSourceMac, "P2 frame carries another member's address");
            Dropped(P(Absent, Frames.GameData(Absent, Me, 50, 9)), DropReason.WrongSourceMac, "P2 sender is not a member");
            Dropped(P(Me, Frames.GameData(Me, Me, 50, 9)), DropReason.WrongSourceMac, "P2 sender claims my own slot");
            Dropped(P(-1, good), DropReason.WrongSourceMac, "P2 slot -1");
            Dropped(P(8, good), DropReason.WrongSourceMac, "P2 slot 8");
            Dropped(P(int.MaxValue, good), DropReason.WrongSourceMac, "P2 huge slot");
            byte[] fromGateway = Frames.Clone(good);
            Buffer.BlockCopy(Frames.GatewayMac, 0, fromGateway, 6, 6);
            Dropped(P(Friend, fromGateway), DropReason.WrongSourceMac, "P2 gateway address as source");

            // P3
            Dropped(P(Friend, Frames.Eth(Frames.Mac(Me), Frames.Mac(Friend), 0x86DD, new byte[60])), DropReason.EtherType, "P3 IPv6");

            // P4 - P7
            byte[] request = Frames.ArpRequest(Friend, Frames.Ip(Me));
            Forwarded(P(Friend, request), 0, false, "P7 broadcast request");
            Forwarded(P(Friend, Frames.ArpReply(Friend, Me)), 0, false, "P7 reply to me");
            Dropped(P(Friend, Frames.ArpReply(Friend, Other)), DropReason.WrongDestination, "P14 reply for another member");
            Dropped(P(Friend, Frames.Truncate(request, 30)), DropReason.BadArp, "P4 short ARP");
            byte[] bad = Frames.Clone(request);
            bad[21] = 9;
            Dropped(P(Friend, bad), DropReason.BadArp, "P4 operation 9");
            byte[] wrongSha = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Friend), Frames.Mac(Other), Frames.Ip(Friend), Frames.ZeroMac, Frames.Ip(Me));
            Dropped(P(Friend, wrongSha), DropReason.BadArp, "P4 sender hardware address of another seat");
            byte[] poison = Frames.Arp(2, Frames.Mac(Me), Frames.Mac(Friend), Frames.Mac(Friend), Frames.Ip(Other), Frames.Mac(Me), Frames.Ip(Me));
            Dropped(P(Friend, poison), DropReason.WrongSourceIp, "P5 claiming another member's IP");
            byte[] claimGateway = Frames.Arp(2, Frames.Mac(Me), Frames.Mac(Friend), Frames.Mac(Friend), Frames.GatewayIp, Frames.Mac(Me), Frames.Ip(Me));
            Dropped(P(Friend, claimGateway), DropReason.WrongSourceIp, "P5 claiming the gateway's IP");
            Dropped(P(Friend, Frames.ArpRequest(Friend, Frames.GatewayIp)), DropReason.LocalOnly, "P6 request for the gateway");
            byte[] replyAboutGateway = Frames.Arp(2, Frames.Mac(Me), Frames.Mac(Friend), Frames.Mac(Friend), Frames.Ip(Friend), Frames.GatewayMac, Frames.GatewayIp);
            Dropped(P(Friend, replyAboutGateway), DropReason.LocalOnly, "P6 reply naming the gateway");
            byte[] probe = Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(Friend), Frames.Mac(Friend), Frames.ZeroIp, Frames.ZeroMac, Frames.Ip(Friend));
            Forwarded(P(Friend, probe), 0, false, "P5/P7 address probe");

            // P8
            byte[] f = Frames.Clone(good);
            f[14] = 0x35;
            Dropped(P(Friend, f), DropReason.BadIpHeader, "P8 version 3");
            f = Frames.Clone(good);
            f[20] = 0x20;
            Dropped(P(Friend, f), DropReason.IpFragment, "P8 fragment");

            // P9
            Dropped(P(Friend, Frames.DhcpDiscover(Friend, 5)), DropReason.LocalOnly, "P9 DHCP request from a peer");
            byte[] offer = L2Factory.CreateDhcpAnswerer().BuildReply(Frames.DhcpDiscover(Me, 5), Me);
            Check.NotNull(offer, "offer built");
            Dropped(P(Friend, offer), DropReason.WrongSourceMac, "P2 a DHCP answer as the gateway");
            byte[] forgedOffer = Frames.Udp(Frames.Mac(Me), Frames.Mac(Friend), Frames.Ip(Friend), Frames.Ip(Me), 67, 68, new byte[300]);
            Dropped(P(Friend, forgedOffer), DropReason.LocalOnly, "P9 DHCP answer from a peer's own address");
            byte[] forgedBroadcastOffer = Frames.Udp(Frames.BroadcastMac, Frames.Mac(Friend), Frames.Ip(Friend), Frames.LimitedBroadcastIp, 67, 68, new byte[300]);
            Dropped(P(Friend, forgedBroadcastOffer), DropReason.LocalOnly, "P9 broadcast DHCP answer from a peer");

            // P10 - P12
            Dropped(P(Friend, Frames.Igmp(Friend)), DropReason.Igmp, "P10");
            byte[] wrongIp = Frames.Udp(Frames.Mac(Me), Frames.Mac(Friend), Frames.Ip(Other), Frames.Ip(Me), 26512, 26512, new byte[20]);
            Dropped(P(Friend, wrongIp), DropReason.WrongSourceIp, "P11 another member's IP");
            byte[] gatewaySource = Frames.Udp(Frames.Mac(Me), Frames.Mac(Friend), Frames.GatewayIp, Frames.Ip(Me), 53, 5000, new byte[20]);
            Dropped(P(Friend, gatewaySource), DropReason.WrongSourceIp, "P11 the gateway's IP");
            Dropped(P(Friend, Frames.Icmp(Friend, Me)), DropReason.Protocol, "P12 ICMP");

            // P13
            Forwarded(P(Friend, Frames.Ssdp(Friend, 1900, 180)), 0, false, "P13 discovery multicast");
            Forwarded(P(Friend, Frames.UdpBroadcast(Friend, Frames.LimitedBroadcastIp, 26512, 26512, 20)), 0, false, "P13 broadcast");
            Forwarded(P(Friend, Frames.UdpBroadcast(Friend, Frames.SubnetBroadcastIp, 26512, 26512, 20)), 0, false, "P13 subnet broadcast");
            Dropped(P(Friend, Frames.UdpBroadcast(Friend, Frames.LimitedBroadcastIp, 26512, 26512, 20), Strict()), DropReason.Port, "P13 broadcast in strict mode");
            Forwarded(P(Friend, Frames.Ssdp(Friend, 1900, 180), Strict()), 0, false, "P13 discovery in strict mode");
            Forwarded(P(Friend, Frames.TcpData(Friend, Me, 1900, 40000, 500)), 0, false, "P13 TCP for me");

            // P14
            Dropped(P(Friend, Frames.GameData(Friend, Other, 50, 9)), DropReason.WrongDestination, "P14 for another member");
            byte[] mismatch = Frames.Udp(Frames.Mac(Me), Frames.Mac(Friend), Frames.Ip(Friend), Frames.Ip(Other), 26512, 26512, new byte[20]);
            Dropped(P(Friend, mismatch), DropReason.WrongDestination, "P14 my address, another member's IP");
            byte[] toHomeNetwork = Frames.Udp(Frames.Mac(Me), Frames.Mac(Friend), Frames.Ip(Friend), new byte[] { 192, 168, 1, 1 }, 5000, 80, new byte[20]);
            Dropped(P(Friend, toHomeNetwork), DropReason.WrongDestination, "P14 my address, a home-network IP");
            byte[] toGateway = Frames.Udp(Frames.GatewayMac, Frames.Mac(Friend), Frames.Ip(Friend), Frames.GatewayIp, 5000, 53, new byte[20]);
            Dropped(P(Friend, toGateway), DropReason.WrongDestination, "P14 to the gateway");
        }

        // ------------------------------------------------------------------ 8.4

        private static void StrictPorts()
        {
            FilterOptions strict = Strict();
            int[][] udpAllowed = {
                new int[] { 26512, 26512 }, new int[] { 26512, 40000 }, new int[] { 40000, 26512 },
                new int[] { 1900, 1900 }, new int[] { 1900, 3074 }, new int[] { 3074, 1900 } };
            int[][] udpDenied = { new int[] { 5000, 5001 }, new int[] { 26511, 26513 }, new int[] { 1901, 1899 }, new int[] { 53, 53 }, new int[] { 0, 0 } };
            int[][] tcpAllowed = { new int[] { 1900, 40000 }, new int[] { 40000, 1900 }, new int[] { 1900, 1900 } };
            int[][] tcpDenied = { new int[] { 26512, 26512 }, new int[] { 80, 40000 }, new int[] { 40000, 443 }, new int[] { 1901, 1901 } };

            for (int i = 0; i < udpAllowed.Length; i++)
            {
                string what = "UDP " + udpAllowed[i][0] + "->" + udpAllowed[i][1];
                Forwarded(G(Frames.UdpUnicast(Me, Friend, udpAllowed[i][0], udpAllowed[i][1], 20), strict), 1 << Friend, true, "game " + what);
                Forwarded(P(Friend, Frames.UdpUnicast(Friend, Me, udpAllowed[i][0], udpAllowed[i][1], 20), strict), 0, false, "peer " + what);
            }
            for (int i = 0; i < udpDenied.Length; i++)
            {
                string what = "UDP " + udpDenied[i][0] + "->" + udpDenied[i][1];
                Dropped(G(Frames.UdpUnicast(Me, Friend, udpDenied[i][0], udpDenied[i][1], 20), strict), DropReason.Port, "game " + what);
                Dropped(P(Friend, Frames.UdpUnicast(Friend, Me, udpDenied[i][0], udpDenied[i][1], 20), strict), DropReason.Port, "peer " + what);
                Forwarded(G(Frames.UdpUnicast(Me, Friend, udpDenied[i][0], udpDenied[i][1], 20)), 1 << Friend, true, "game, not strict, " + what);
                Forwarded(P(Friend, Frames.UdpUnicast(Friend, Me, udpDenied[i][0], udpDenied[i][1], 20)), 0, false, "peer, not strict, " + what);
            }
            for (int i = 0; i < tcpAllowed.Length; i++)
            {
                string what = "TCP " + tcpAllowed[i][0] + "->" + tcpAllowed[i][1];
                Forwarded(G(Frames.TcpData(Me, Friend, tcpAllowed[i][0], tcpAllowed[i][1], 20), strict), 1 << Friend, true, "game " + what);
                Forwarded(P(Friend, Frames.TcpData(Friend, Me, tcpAllowed[i][0], tcpAllowed[i][1], 20), strict), 0, false, "peer " + what);
            }
            for (int i = 0; i < tcpDenied.Length; i++)
            {
                string what = "TCP " + tcpDenied[i][0] + "->" + tcpDenied[i][1];
                Dropped(G(Frames.TcpData(Me, Friend, tcpDenied[i][0], tcpDenied[i][1], 20), strict), DropReason.Port, "game " + what);
                Dropped(P(Friend, Frames.TcpData(Friend, Me, tcpDenied[i][0], tcpDenied[i][1], 20), strict), DropReason.Port, "peer " + what);
            }

            // ARP is not subject to ports.
            Forwarded(G(Frames.ArpRequest(Me, Frames.Ip(Friend)), strict), Others, true, "ARP in strict mode");
            Forwarded(P(Friend, Frames.ArpReply(Friend, Me), strict), 0, false, "ARP from a peer in strict mode");
            // Address rules still come first.
            Dropped(G(Frames.GameData(Me, Absent, 20, 1), strict), DropReason.WrongDestination, "strict mode, empty seat");
        }

        // ------------------------------------------------------------------ 8.3

        private static void MssClamp()
        {
            bool[] nops = { false, true };
            for (int n = 0; n < nops.Length; n++)
            {
                string tag = nops[n] ? " (odd offset)" : " (even offset)";
                int mssOffset = 54 + (nops[n] ? 3 : 2);

                byte[] syn = Frames.TcpSyn(Me, Friend, 40001, 1460, nops[n]);
                Check.True(Frames.TransportChecksumOk(syn), "test SYN has a valid checksum" + tag);
                byte[] before = Frames.Clone(syn);
                FrameDecision d = G(syn);
                Forwarded(d, 1 << Friend, true, "SYN" + tag);
                Check.False(object.ReferenceEquals(syn, d.Frame), "a rewritten frame is a new array" + tag);
                Check.BytesEqual(before, syn, "the original array is not touched" + tag);
                Check.Equal(syn.Length, d.Frame.Length, "same length" + tag);
                Check.Equal(1200, Frames.U16(d.Frame, mssOffset), "MSS clamped" + tag);
                Check.True(Frames.TransportChecksumOk(d.Frame), "TCP checksum still valid" + tag);
                Check.True(Frames.IpChecksumOk(d.Frame), "IP checksum untouched and valid" + tag);
                // Nothing else changed.
                int differences = 0;
                for (int i = 0; i < syn.Length; i++)
                {
                    if (syn[i] != d.Frame[i]) differences++;
                }
                Check.True(differences <= 4, "only the MSS and the checksum changed" + tag);

                // From a peer as well.
                byte[] peerSyn = Frames.TcpSyn(Friend, Me, 40002, 1460, nops[n]);
                d = P(Friend, peerSyn);
                Forwarded(d, 0, false, "peer SYN" + tag);
                Check.Equal(1200, Frames.U16(d.Frame, mssOffset), "peer MSS clamped" + tag);
                Check.True(Frames.TransportChecksumOk(d.Frame), "peer TCP checksum valid" + tag);

                // At or under the limit: untouched, same array.
                int[] small = { 1200, 1199, 536, 1 };
                for (int i = 0; i < small.Length; i++)
                {
                    byte[] s = Frames.TcpSyn(Me, Friend, 40003, small[i], nops[n]);
                    d = G(s);
                    Check.True(object.ReferenceEquals(s, d.Frame), "MSS " + small[i] + " left alone" + tag);
                }

                // Many values: the incremental checksum always agrees with a full recomputation.
                Random random = new Random(77 + n);
                for (int i = 0; i < 400; i++)
                {
                    int mss = 1201 + random.Next(65535 - 1201);
                    int sourcePort = 1024 + random.Next(60000);
                    byte[] s = Frames.TcpSyn(Me, Friend, sourcePort, mss, nops[n]);
                    d = G(s);
                    Check.Equal(1200, Frames.U16(d.Frame, mssOffset), "MSS " + mss + tag);
                    Check.True(Frames.TransportChecksumOk(d.Frame), "checksum after clamping MSS " + mss + " from port " + sourcePort + tag);
                }
            }

            // SYN+ACK is clamped too.
            byte[] synAck = Frames.Tcp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.Ip(Friend), 1900, 40001, 0x12,
                new byte[] { 2, 4, 0x05, 0xB4 }, null);
            FrameDecision sa = G(synAck);
            Check.Equal(1200, Frames.U16(sa.Frame, 56), "SYN+ACK clamped");
            Check.True(Frames.TransportChecksumOk(sa.Frame), "SYN+ACK checksum");

            // Not a SYN: bytes that look like an MSS option are left alone.
            byte[] ack = Frames.Tcp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.Ip(Friend), 40001, 1900, 0x10,
                new byte[] { 2, 4, 0x05, 0xB4 }, null);
            Check.True(object.ReferenceEquals(ack, G(ack).Frame), "ACK left alone");
            byte[] plain = Frames.TcpData(Me, Friend, 40001, 1900, 300);
            Check.True(object.ReferenceEquals(plain, G(plain).Frame), "data segment left alone");
            byte[] synNoOptions = Frames.Tcp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.Ip(Friend), 40001, 1900, 0x02, null, null);
            Check.True(object.ReferenceEquals(synNoOptions, G(synNoOptions).Frame), "SYN without options left alone");

            // Broken option lists stop the walk and the frame passes unchanged.
            byte[][] brokenOptions = {
                new byte[] { 3, 0, 2, 4 },          // length 0
                new byte[] { 3, 1, 2, 4 },          // length 1
                new byte[] { 3, 9, 0, 0 },          // runs past the header
                new byte[] { 0, 2, 4, 0xFF },       // end-of-list first
                new byte[] { 1, 1, 1, 2 },          // MSS kind on the last byte
                new byte[] { 2, 3, 0xFF, 0xFF },    // MSS with the wrong length
                new byte[] { 2, 4, 0x05, 0xB4, 2, 4, 0xFF, 0xFF } };  // two MSS options: the first one decides
            for (int i = 0; i < brokenOptions.Length; i++)
            {
                byte[] s = Frames.Tcp(Frames.Mac(Friend), Frames.Mac(Me), Frames.Ip(Me), Frames.Ip(Friend), 40001, 1900, 0x02, brokenOptions[i], null);
                FrameDecision d = G(s);
                Forwarded(d, 1 << Friend, true, "option list " + i);
                if (i < brokenOptions.Length - 1)
                {
                    Check.True(object.ReferenceEquals(s, d.Frame), "broken option list " + i + " left alone");
                }
                else
                {
                    Check.Equal(1200, Frames.U16(d.Frame, 56), "first MSS clamped");
                    Check.True(Frames.TransportChecksumOk(d.Frame), "checksum with two MSS options");
                }
            }
        }

        // ------------------------------------------------------------------ nothing local ever crosses

        private static void LocalTrafficNeverForwarded()
        {
            IDhcpAnswerer answerer = L2Factory.CreateDhcpAnswerer();
            List<byte[]> local = new List<byte[]>();
            for (int slot = 0; slot < 8; slot++)
            {
                local.Add(Frames.DhcpDiscover(slot, 1));
                local.Add(Frames.DhcpRequest(slot, 2));
                local.Add(answerer.BuildReply(Frames.DhcpDiscover(slot, 3), slot));
                local.Add(answerer.BuildReply(Frames.DhcpRequest(slot, 4), slot));
                Frames.DhcpSpec nakSpec = new Frames.DhcpSpec();
                nakSpec.MessageType = 3;
                nakSpec.ClientMac = Frames.Mac(slot);
                nakSpec.RequestedIp = new byte[] { 192, 168, 0, 9 };
                local.Add(answerer.BuildReply(Frames.Dhcp(nakSpec), slot));
                local.Add(Frames.ArpRequest(slot, Frames.GatewayIp));
                local.Add(answerer.BuildGatewayArpReply(Frames.ArpRequest(slot, Frames.GatewayIp)));
                // Anything wearing the gateway's address or IP.
                local.Add(Frames.Udp(Frames.Mac((slot + 1) % 8), Frames.GatewayMac, Frames.GatewayIp, Frames.Ip((slot + 1) % 8), 53, 5000, new byte[30]));
                local.Add(Frames.Udp(Frames.Mac((slot + 1) % 8), Frames.Mac(slot), Frames.GatewayIp, Frames.Ip((slot + 1) % 8), 26512, 26512, new byte[30]));
                local.Add(Frames.Udp(Frames.BroadcastMac, Frames.GatewayMac, Frames.GatewayIp, Frames.LimitedBroadcastIp, 26512, 26512, new byte[30]));
                local.Add(Frames.Udp(Frames.SsdpMac, Frames.GatewayMac, Frames.GatewayIp, Frames.SsdpIp, 1900, 1900, new byte[30]));
                local.Add(Frames.Udp(Frames.GatewayMac, Frames.Mac(slot), Frames.Ip(slot), Frames.GatewayIp, 5000, 53, new byte[30]));
                local.Add(Frames.Arp(2, Frames.BroadcastMac, Frames.GatewayMac, Frames.GatewayMac, Frames.GatewayIp, Frames.BroadcastMac, Frames.GatewayIp));
                local.Add(Frames.UdpBroadcast(slot, Frames.LimitedBroadcastIp, 67, 68, 300));
                local.Add(Frames.UdpBroadcast(slot, Frames.LimitedBroadcastIp, 68, 67, 300));
            }

            FilterOptions[] modes = { Loose(), Strict() };
            int checkedCount = 0;
            for (int i = 0; i < local.Count; i++)
            {
                byte[] frame = local[i];
                Check.NotNull(frame, "test frame " + i);
                for (int m = 0; m < modes.Length; m++)
                {
                    for (int me = 0; me < 8; me++)
                    {
                        SlotTable everyone = new SlotTable(me, 0xFF);
                        FrameDecision d = Filter.Classify(FrameDirection.FromGame, -1, frame, everyone, modes[m]);
                        Check.NotEqual(FrameAction.Forward, d.Action, "local frame " + i + " from the game of slot " + me);
                        for (int peer = 0; peer < 8; peer++)
                        {
                            d = Filter.Classify(FrameDirection.FromPeer, peer, frame, everyone, modes[m]);
                            Check.Equal(FrameAction.Drop, d.Action, "local frame " + i + " from peer " + peer + " to slot " + me);
                            checkedCount++;
                        }
                    }
                }
            }
            Check.True(checkedCount > 10000, "enough combinations were tried");
        }

        // ------------------------------------------------------------------ odd inputs

        private static void NullAndOddInputs()
        {
            byte[] good = Frames.GameData(Me, Friend, 20, 1);
            Dropped(Filter.Classify(FrameDirection.FromGame, -1, null, Table, Loose()), DropReason.TooShort, "null frame");
            Dropped(Filter.Classify(FrameDirection.FromGame, -1, good, null, Loose()), DropReason.Held, "null table");
            Dropped(Filter.Classify(FrameDirection.FromPeer, Friend, good, null, Loose()), DropReason.Held, "null table, from peer");
            Forwarded(Filter.Classify(FrameDirection.FromGame, -1, good, Table, null), 1 << Friend, true, "null options mean defaults");
            Forwarded(Filter.Classify((FrameDirection)0, 99, good, Table, Loose()), 1 << Friend, true, "peer slot is ignored for frames from the game");
            // An unknown direction value is treated as "from a peer" (the stricter of the two).
            Dropped(Filter.Classify((FrameDirection)7, Friend, good, Table, Loose()), DropReason.WrongSourceMac, "unknown direction");

            // Pure: same answer twice, and the frame is not modified.
            byte[] copy = Frames.Clone(good);
            FrameDecision a = G(good);
            FrameDecision b = G(good);
            Check.Equal(a.Action, b.Action, "same action twice");
            Check.Equal(a.TargetMask, b.TargetMask, "same mask twice");
            Check.BytesEqual(copy, good, "frame untouched");
        }

        private static void MasksFollowMembership()
        {
            FilterOptions o = Loose();
            for (int me = 0; me < 8; me++)
            {
                for (int mask = 0; mask < 256; mask++)
                {
                    SlotTable t = new SlotTable(me, mask);
                    FrameDecision d = Filter.Classify(FrameDirection.FromGame, -1, Frames.ArpRequest(me, Frames.Ip((me + 1) % 8)), t, o);
                    Check.Equal(FrameAction.Forward, d.Action, "broadcast is forwarded");
                    Check.Equal(t.OthersMask, d.TargetMask, "broadcast goes to exactly the other members");
                    Check.Equal(0, d.TargetMask & (1 << me), "never to myself");
                    Check.Equal(0, d.TargetMask & ~t.MemberMask, "never to an empty seat");

                    d = Filter.Classify(FrameDirection.FromGame, -1, Frames.Ssdp(me, 1900, 150), t, o);
                    Check.Equal(t.OthersMask, d.TargetMask, "multicast goes to exactly the other members");

                    for (int to = 0; to < 8; to++)
                    {
                        d = Filter.Classify(FrameDirection.FromGame, -1, Frames.GameData(me, to, 16, 0), t, o);
                        bool expected = to != me && t.Has(to);
                        Check.Equal(expected, d.Action == FrameAction.Forward, "unicast " + me + "->" + to + " with members " + mask);
                        if (expected) Check.Equal(1 << to, d.TargetMask, "unicast mask");
                        else Check.Equal(DropReason.WrongDestination, d.Reason, "unicast drop reason");
                    }
                }
            }
        }
    }
}
