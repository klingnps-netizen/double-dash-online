using System;

namespace Ddo.NetL2
{
    /// <summary>
    /// The default-deny frame filter and switch decision of CONTRACTS.md section 8. Pure: no state,
    /// no clock, no I/O. Rule numbers in the comments (G1.., A1.., I1.., P1..) are that section's.
    /// </summary>
    internal sealed class FrameFilter : IFrameFilter
    {
        private static readonly FilterOptions DefaultOptions = new FilterOptions();
        private static long caughtExceptions;

        /// <summary>How often the safety net in Classify caught an exception. The self-tests require 0.</summary>
        internal static long CaughtExceptions { get { return System.Threading.Interlocked.Read(ref caughtExceptions); } }

        public FrameDecision Classify(FrameDirection direction, int peerSlot, byte[] frame, SlotTable table, FilterOptions options)
        {
            try
            {
                return ClassifyCore(direction, peerSlot, frame, table, options);
            }
            catch (Exception)
            {
                // Never reached by any input the self-tests could find (the fuzz tests call
                // ClassifyCore directly and check this counter), but the contract is "must never throw".
                System.Threading.Interlocked.Increment(ref caughtExceptions);
                return Drop(DropReason.BadIpHeader);
            }
        }

        internal static FrameDecision ClassifyCore(FrameDirection direction, int peerSlot, byte[] frame, SlotTable table, FilterOptions options)
        {
            // G1 / P1
            if (frame == null || frame.Length < Proto.MinGameFrameBytes) return Drop(DropReason.TooShort);
            // G2 / P1
            if (frame.Length > Proto.MaxGameFrameBytes) return Drop(DropReason.TooBig);
            if (table == null) return Drop(DropReason.Held);
            if (options == null) options = DefaultOptions;

            bool fromGame = direction == FrameDirection.FromGame;
            int mySlot = table.MySlot;
            int senderSlot = fromGame ? mySlot : peerSlot;

            if (!fromGame)
            {
                // A frame can only come from another member's console.
                if (!SlotAddress.IsValidSlot(peerSlot) || peerSlot == mySlot || !table.Has(peerSlot))
                {
                    return Drop(DropReason.WrongSourceMac);
                }
            }

            // G3 / P2 (the gateway address is not a slot address, so this rejects it too)
            if (SlotAddress.SlotOfMac(frame, L2Wire.EthSrc) != senderSlot) return Drop(DropReason.WrongSourceMac);

            // G4 / P3
            int etherType = L2Wire.U16(frame, L2Wire.EthType);
            if (etherType == L2Wire.EtherTypeArp) return ClassifyArp(fromGame, senderSlot, frame, table, options);
            if (etherType == L2Wire.EtherTypeIpv4) return ClassifyIpv4(fromGame, senderSlot, frame, table, options);
            return Drop(DropReason.EtherType);
        }

        private static FrameDecision ClassifyArp(bool fromGame, int senderSlot, byte[] frame, SlotTable table, FilterOptions options)
        {
            if (!L2Wire.IsWellFormedArp(frame)) return Drop(DropReason.BadArp);
            // A1 / P4
            if (SlotAddress.SlotOfMac(frame, L2Wire.ArpSenderMac) != senderSlot) return Drop(DropReason.BadArp);
            // A2 / P5
            if (!L2Wire.IsZero4(frame, L2Wire.ArpSenderIp) && SlotAddress.SlotOfIp(frame, L2Wire.ArpSenderIp) != senderSlot)
            {
                return Drop(DropReason.WrongSourceIp);
            }

            bool targetIsGateway = SlotAddress.IsGatewayIp(frame, L2Wire.ArpTargetIp);
            int mySlot = table.MySlot;

            if (fromGame)
            {
                // A3
                if (targetIsGateway && L2Wire.U16(frame, L2Wire.ArpOperation) == 1)
                {
                    FrameDecision local = new FrameDecision();
                    local.Action = FrameAction.GatewayArp;
                    local.Reason = DropReason.None;
                    local.Frame = frame;
                    return local;
                }
                // A4
                if (SlotAddress.SlotOfIp(frame, L2Wire.ArpTargetIp) < 0) return Drop(DropReason.BadArp);
                // A5
                if (SlotAddress.IsBroadcastMac(frame, L2Wire.EthDst)) return Forward(frame, table.OthersMask, true);
                // A6
                int target = SlotAddress.SlotOfMac(frame, L2Wire.EthDst);
                if (target >= 0 && target != mySlot && table.Has(target))
                {
                    return Forward(frame, 1 << target, options.DuplicateUnicast);
                }
                // A7
                return Drop(DropReason.WrongDestination);
            }

            // P6
            if (targetIsGateway) return Drop(DropReason.LocalOnly);
            // P7
            if (SlotAddress.IsBroadcastMac(frame, L2Wire.EthDst) || SlotAddress.SlotOfMac(frame, L2Wire.EthDst) == mySlot)
            {
                return Forward(frame, 0, false);
            }
            // P14
            return Drop(DropReason.WrongDestination);
        }

        private static FrameDecision ClassifyIpv4(bool fromGame, int senderSlot, byte[] frame, SlotTable table, FilterOptions options)
        {
            Ipv4Info ip;
            if (!L2Wire.TryReadIpv4(frame, out ip)) return Drop(DropReason.BadIpHeader);
            // I1 / P8
            if (ip.IsFragment) return Drop(DropReason.IpFragment);

            bool udp = ip.Protocol == L2Wire.IpProtoUdp;
            bool tcp = ip.Protocol == L2Wire.IpProtoTcp;
            int mySlot = table.MySlot;

            if (udp && ip.TransportOk)
            {
                bool request = ip.SourcePort == L2Wire.DhcpClientPort && ip.DestinationPort == L2Wire.DhcpServerPort;
                bool reply = ip.SourcePort == L2Wire.DhcpServerPort && ip.DestinationPort == L2Wire.DhcpClientPort;
                if (fromGame)
                {
                    // I2
                    if (request)
                    {
                        FrameDecision local = new FrameDecision();
                        local.Action = FrameAction.Dhcp;
                        local.Reason = DropReason.None;
                        local.Frame = frame;
                        return local;
                    }
                    // Not in the contract's table (it would fall to I7/I8 and be rejected by the
                    // receiver's P9): a console never plays DHCP server, and no DHCP may leave this PC.
                    if (reply) return Drop(DropReason.LocalOnly);
                }
                else
                {
                    // P9
                    if (request || reply) return Drop(DropReason.LocalOnly);
                }
            }

            // I3 / P10
            if (ip.Protocol == L2Wire.IpProtoIgmp) return Drop(DropReason.Igmp);
            // I4 / P11
            if (SlotAddress.SlotOfIp(frame, L2Wire.IpSrc) != senderSlot) return Drop(DropReason.WrongSourceIp);
            // I5 / P12
            if (!udp && !tcp) return Drop(DropReason.Protocol);
            // A UDP or TCP header that does not fit inside the datagram: malformed.
            if (!ip.TransportOk) return Drop(DropReason.BadIpHeader);

            bool toSsdpGroup = SlotAddress.IsSsdpMac(frame, L2Wire.EthDst)
                && Bytes.Same(frame, L2Wire.IpDst, SsdpIp, 0, 4);
            bool toBroadcast = SlotAddress.IsBroadcastMac(frame, L2Wire.EthDst)
                && (L2Wire.Is(frame, L2Wire.IpDst, 255, 255, 255, 255) || Bytes.Same(frame, L2Wire.IpDst, BroadcastIp, 0, 4));

            // I6 / P13
            if (toSsdpGroup && udp && ip.DestinationPort == Proto.GameDiscoveryPort)
            {
                return Forward(frame, fromGame ? table.OthersMask : 0, fromGame);
            }
            // I7 / P13
            if (toBroadcast && udp)
            {
                if (options.StrictPorts) return Drop(DropReason.Port);
                return Forward(frame, fromGame ? table.OthersMask : 0, fromGame);
            }

            // I8 / P13
            int targetByMac = SlotAddress.SlotOfMac(frame, L2Wire.EthDst);
            int targetByIp = SlotAddress.SlotOfIp(frame, L2Wire.IpDst);
            bool unicastOk;
            if (fromGame) unicastOk = targetByMac >= 0 && targetByMac != mySlot && table.Has(targetByMac) && targetByIp == targetByMac;
            else unicastOk = targetByMac == mySlot && targetByIp == mySlot;

            if (unicastOk)
            {
                if (options.StrictPorts && !PortAllowed(udp, ip.SourcePort, ip.DestinationPort)) return Drop(DropReason.Port);
                byte[] carried = tcp ? ClampMss(frame, ip) : frame;
                if (fromGame) return Forward(carried, 1 << targetByMac, options.DuplicateUnicast);
                return Forward(carried, 0, false);
            }

            // I9 / P14
            return Drop(DropReason.WrongDestination);
        }

        private static readonly byte[] SsdpIp = SlotAddress.SsdpIp();
        private static readonly byte[] BroadcastIp = SlotAddress.BroadcastIp();

        /// <summary>CONTRACTS.md 8.4.</summary>
        internal static bool PortAllowed(bool udp, int sourcePort, int destinationPort)
        {
            if (sourcePort == Proto.GameDiscoveryPort || destinationPort == Proto.GameDiscoveryPort) return true;
            if (udp && (sourcePort == Proto.GameDataPort || destinationPort == Proto.GameDataPort)) return true;
            return false;
        }

        /// <summary>
        /// CONTRACTS.md 8.3: in a TCP SYN, an MSS option above 1200 becomes 1200 and the TCP checksum
        /// is fixed incrementally (RFC 1624). Returns the same array when nothing changed, otherwise
        /// a new one. Malformed options stop the walk and leave the frame alone.
        /// </summary>
        internal static byte[] ClampMss(byte[] frame, Ipv4Info ip)
        {
            int l4 = ip.L4;
            if (ip.TcpHeaderLength <= 20) return frame;
            if ((frame[l4 + 13] & 0x02) == 0) return frame;

            int end = l4 + ip.TcpHeaderLength;
            int i = l4 + 20;
            while (i < end)
            {
                int kind = frame[i];
                if (kind == 0) break;
                if (kind == 1)
                {
                    i++;
                    continue;
                }
                if (i + 1 >= end) break;
                int length = frame[i + 1];
                if (length < 2 || i + length > end) break;
                if (kind == 2 && length == 4)
                {
                    int mss = L2Wire.U16(frame, i + 2);
                    if (mss > Proto.TcpMssClamp)
                    {
                        byte[] copy = new byte[frame.Length];
                        Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
                        copy[i + 2] = (byte)(Proto.TcpMssClamp >> 8);
                        copy[i + 3] = (byte)(Proto.TcpMssClamp & 0xFF);

                        // The checksum is a sum of 16-bit words counted from the TCP header. If the
                        // option value sits on an odd offset its bytes fall into two words; the
                        // ones-complement sum is byte-order independent, so swapping both values
                        // gives the right correction.
                        int oldWord = mss;
                        int newWord = Proto.TcpMssClamp;
                        if (((i + 2 - l4) & 1) != 0)
                        {
                            oldWord = Swap16(oldWord);
                            newWord = Swap16(newWord);
                        }
                        int checksum = L2Wire.U16(copy, l4 + 16);
                        uint sum = (uint)(~checksum & 0xFFFF) + (uint)(~oldWord & 0xFFFF) + (uint)newWord;
                        int updated = ~L2Wire.Fold(sum) & 0xFFFF;
                        copy[l4 + 16] = (byte)(updated >> 8);
                        copy[l4 + 17] = (byte)updated;
                        return copy;
                    }
                    return frame;
                }
                i += length;
            }
            return frame;
        }

        private static int Swap16(int value)
        {
            return ((value & 0xFF) << 8) | ((value >> 8) & 0xFF);
        }

        private static FrameDecision Drop(DropReason reason)
        {
            FrameDecision d = new FrameDecision();
            d.Action = FrameAction.Drop;
            d.Reason = reason;
            return d;
        }

        private static FrameDecision Forward(byte[] frame, int targetMask, bool duplicate)
        {
            FrameDecision d = new FrameDecision();
            d.Action = FrameAction.Forward;
            d.Reason = DropReason.None;
            d.TargetMask = targetMask;
            d.Duplicate = duplicate;
            d.Frame = frame;
            return d;
        }
    }
}
