using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ddo.Tests.Reference
{
    // =============================================================================================
    //  Reference fakes for the NetL2 package, written from CONTRACTS.md sections 3, 8, 9 and 10 by
    //  the test-rig builder. They exist so the rig can run and test itself before the product
    //  package is plugged in. They are NOT the product and nothing here is shipped.
    // =============================================================================================

    /// <summary>Default-deny frame filter, CONTRACTS.md section 8.</summary>
    public sealed class RefFrameFilter : IFrameFilter
    {
        public FrameDecision Classify(FrameDirection direction, int peerSlot, byte[] frame, SlotTable table, FilterOptions options)
        {
            try
            {
                if (frame == null || table == null) return Drop(DropReason.TooShort);
                if (options == null) options = new FilterOptions();
                if (direction == FrameDirection.FromGame) return FromGame(frame, table, options);
                return FromPeer(peerSlot, frame, table, options);
            }
            catch (IndexOutOfRangeException)
            {
                return Drop(DropReason.BadIpHeader);
            }
        }

        private static FrameDecision Drop(DropReason reason)
        {
            FrameDecision d = new FrameDecision();
            d.Action = FrameAction.Drop;
            d.Reason = reason;
            return d;
        }

        private static FrameDecision Forward(byte[] frame, int mask, bool duplicate)
        {
            FrameDecision d = new FrameDecision();
            d.Action = FrameAction.Forward;
            d.Frame = ClampMss(frame);
            d.TargetMask = mask;
            d.Duplicate = duplicate;
            return d;
        }

        private static FrameDecision Local(FrameAction action, byte[] frame)
        {
            FrameDecision d = new FrameDecision();
            d.Action = action;
            d.Frame = frame;
            return d;
        }

        private static bool ArpWellFormed(byte[] f)
        {
            if (f.Length < 42) return false;
            if (Bytes.ReadU16(f, 14) != 1 || Bytes.ReadU16(f, 16) != 0x0800) return false;
            if (f[18] != 6 || f[19] != 4) return false;
            int op = Bytes.ReadU16(f, 20);
            return op == 1 || op == 2;
        }

        private static bool IsZeroIp(byte[] f, int o)
        {
            return f[o] == 0 && f[o + 1] == 0 && f[o + 2] == 0 && f[o + 3] == 0;
        }

        /// <summary>0 = fine, otherwise the header is unusable. Sets ihl.</summary>
        private static bool IpWellFormed(byte[] f, out int ihl)
        {
            ihl = 0;
            if (f.Length < 34) return false;
            if ((f[14] >> 4) != 4) return false;
            ihl = (f[14] & 0x0F) * 4;
            if (ihl < 20 || 14 + ihl > f.Length) return false;
            int total = Bytes.ReadU16(f, 16);
            if (total < ihl || total > f.Length - 14) return false;
            return true;
        }

        private static bool IsBroadcastIp(byte[] f, int o)
        {
            if (f[o] == 255 && f[o + 1] == 255 && f[o + 2] == 255 && f[o + 3] == 255) return true;
            return f[o] == 10 && f[o + 1] == 77 && f[o + 2] == 255 && f[o + 3] == 255;
        }

        private static bool PortsAllowed(bool udp, int src, int dst)
        {
            if (udp) return src == Proto.GameDataPort || dst == Proto.GameDataPort || src == Proto.GameDiscoveryPort || dst == Proto.GameDiscoveryPort;
            return src == Proto.GameDiscoveryPort || dst == Proto.GameDiscoveryPort;
        }

        private static FrameDecision FromGame(byte[] f, SlotTable table, FilterOptions options)
        {
            if (f.Length < Proto.MinGameFrameBytes) return Drop(DropReason.TooShort);
            if (f.Length > Proto.MaxGameFrameBytes) return Drop(DropReason.TooBig);
            byte[] myMac = SlotAddress.Mac(table.MySlot);
            byte[] myIp = SlotAddress.Ip(table.MySlot);
            if (!Bytes.Same(f, 6, myMac, 0, 6)) return Drop(DropReason.WrongSourceMac);
            int etherType = Bytes.ReadU16(f, 12);

            if (etherType == 0x0806)
            {
                if (!ArpWellFormed(f)) return Drop(DropReason.BadArp);
                if (!Bytes.Same(f, 22, myMac, 0, 6)) return Drop(DropReason.BadArp);
                if (!IsZeroIp(f, 28) && !Bytes.Same(f, 28, myIp, 0, 4)) return Drop(DropReason.WrongSourceIp);
                if (SlotAddress.IsGatewayIp(f, 38) && Bytes.ReadU16(f, 20) == 1) return Local(FrameAction.GatewayArp, f);
                if (SlotAddress.SlotOfIp(f, 38) < 0) return Drop(DropReason.BadArp);
                if (SlotAddress.IsBroadcastMac(f, 0)) return Forward(f, table.OthersMask, true);
                int to = SlotAddress.SlotOfMac(f, 0);
                if (to >= 0 && to != table.MySlot && table.Has(to)) return Forward(f, 1 << to, options.DuplicateUnicast);
                return Drop(DropReason.WrongDestination);
            }
            if (etherType != 0x0800) return Drop(DropReason.EtherType);

            int ihl;
            if (!IpWellFormed(f, out ihl)) return Drop(DropReason.BadIpHeader);
            int frag = Bytes.ReadU16(f, 20);
            if ((frag & 0x2000) != 0 || (frag & 0x1FFF) != 0) return Drop(DropReason.IpFragment);
            int protocol = f[23];
            int l4 = 14 + ihl;
            int l4len = Bytes.ReadU16(f, 16) - ihl;
            bool udp = protocol == 17;
            bool tcp = protocol == 6;
            if (udp && l4len < 8) return Drop(DropReason.BadIpHeader);
            if (tcp && l4len < 20) return Drop(DropReason.BadIpHeader);
            int srcPort = (udp || tcp) ? Bytes.ReadU16(f, l4) : 0;
            int dstPort = (udp || tcp) ? Bytes.ReadU16(f, l4 + 2) : 0;

            if (udp && srcPort == 68 && dstPort == 67) return Local(FrameAction.Dhcp, f);
            if (protocol == 2) return Drop(DropReason.Igmp);
            if (!Bytes.Same(f, 26, myIp, 0, 4)) return Drop(DropReason.WrongSourceIp);
            if (!udp && !tcp) return Drop(DropReason.Protocol);

            if (SlotAddress.IsSsdpMac(f, 0) && Bytes.Same(f, 30, SlotAddress.SsdpIp(), 0, 4) && udp && dstPort == Proto.GameDiscoveryPort)
            {
                return Forward(f, table.OthersMask, true);
            }
            if (SlotAddress.IsBroadcastMac(f, 0) && IsBroadcastIp(f, 30) && udp)
            {
                if (options.StrictPorts) return Drop(DropReason.Port);
                return Forward(f, table.OthersMask, true);
            }
            int slot = SlotAddress.SlotOfMac(f, 0);
            if (slot >= 0 && slot != table.MySlot && table.Has(slot) && SlotAddress.SlotOfIp(f, 30) == slot)
            {
                if (options.StrictPorts && !PortsAllowed(udp, srcPort, dstPort)) return Drop(DropReason.Port);
                return Forward(f, 1 << slot, options.DuplicateUnicast);
            }
            return Drop(DropReason.WrongDestination);
        }

        private static FrameDecision FromPeer(int s, byte[] f, SlotTable table, FilterOptions options)
        {
            if (f.Length < Proto.MinGameFrameBytes) return Drop(DropReason.TooShort);
            if (f.Length > Proto.MaxGameFrameBytes) return Drop(DropReason.TooBig);
            if (!SlotAddress.IsValidSlot(s) || s == table.MySlot || !table.Has(s)) return Drop(DropReason.WrongSourceMac);
            byte[] hisMac = SlotAddress.Mac(s);
            byte[] hisIp = SlotAddress.Ip(s);
            byte[] myMac = SlotAddress.Mac(table.MySlot);
            byte[] myIp = SlotAddress.Ip(table.MySlot);
            if (!Bytes.Same(f, 6, hisMac, 0, 6)) return Drop(DropReason.WrongSourceMac);
            int etherType = Bytes.ReadU16(f, 12);

            if (etherType == 0x0806)
            {
                if (!ArpWellFormed(f)) return Drop(DropReason.BadArp);
                if (!Bytes.Same(f, 22, hisMac, 0, 6)) return Drop(DropReason.BadArp);
                if (!IsZeroIp(f, 28) && !Bytes.Same(f, 28, hisIp, 0, 4)) return Drop(DropReason.WrongSourceIp);
                if (SlotAddress.IsGatewayIp(f, 38)) return Drop(DropReason.LocalOnly);
                if (SlotAddress.IsBroadcastMac(f, 0) || Bytes.Same(f, 0, myMac, 0, 6)) return Forward(f, 0, false);
                return Drop(DropReason.WrongDestination);
            }
            if (etherType != 0x0800) return Drop(DropReason.EtherType);

            int ihl;
            if (!IpWellFormed(f, out ihl)) return Drop(DropReason.BadIpHeader);
            int frag = Bytes.ReadU16(f, 20);
            if ((frag & 0x2000) != 0 || (frag & 0x1FFF) != 0) return Drop(DropReason.IpFragment);
            int protocol = f[23];
            int l4 = 14 + ihl;
            int l4len = Bytes.ReadU16(f, 16) - ihl;
            bool udp = protocol == 17;
            bool tcp = protocol == 6;
            if (udp && l4len < 8) return Drop(DropReason.BadIpHeader);
            if (tcp && l4len < 20) return Drop(DropReason.BadIpHeader);
            int srcPort = (udp || tcp) ? Bytes.ReadU16(f, l4) : 0;
            int dstPort = (udp || tcp) ? Bytes.ReadU16(f, l4 + 2) : 0;

            if (udp && ((srcPort == 68 && dstPort == 67) || (srcPort == 67 && dstPort == 68))) return Drop(DropReason.LocalOnly);
            if (protocol == 2) return Drop(DropReason.Igmp);
            if (!Bytes.Same(f, 26, hisIp, 0, 4)) return Drop(DropReason.WrongSourceIp);
            if (!udp && !tcp) return Drop(DropReason.Protocol);

            if (SlotAddress.IsSsdpMac(f, 0) && Bytes.Same(f, 30, SlotAddress.SsdpIp(), 0, 4) && udp && dstPort == Proto.GameDiscoveryPort)
            {
                return Forward(f, 0, false);
            }
            if (SlotAddress.IsBroadcastMac(f, 0) && IsBroadcastIp(f, 30) && udp)
            {
                if (options.StrictPorts) return Drop(DropReason.Port);
                return Forward(f, 0, false);
            }
            if (Bytes.Same(f, 0, myMac, 0, 6) && Bytes.Same(f, 30, myIp, 0, 4))
            {
                if (options.StrictPorts && !PortsAllowed(udp, srcPort, dstPort)) return Drop(DropReason.Port);
                return Forward(f, 0, false);
            }
            return Drop(DropReason.WrongDestination);
        }

        /// <summary>CONTRACTS.md 8.3: an MSS option above 1200 in a TCP SYN is rewritten, checksum fixed (RFC 1624).</summary>
        private static byte[] ClampMss(byte[] f)
        {
            if (f.Length < 54 || Bytes.ReadU16(f, 12) != 0x0800 || f[23] != 6) return f;
            int ihl = (f[14] & 0x0F) * 4;
            int l4 = 14 + ihl;
            if (l4 + 20 > f.Length) return f;
            if ((f[l4 + 13] & 0x02) == 0) return f;
            int thl = (f[l4 + 12] >> 4) * 4;
            int end = l4 + thl;
            if (thl < 20 || end > f.Length) return f;
            int o = l4 + 20;
            while (o < end)
            {
                int kind = f[o];
                if (kind == 0) break;
                if (kind == 1) { o++; continue; }
                if (o + 1 >= end) break;
                int len = f[o + 1];
                if (len < 2 || o + len > end) break;
                if (kind == 2 && len == 4)
                {
                    int mss = Bytes.ReadU16(f, o + 2);
                    if (mss <= Proto.TcpMssClamp) return f;
                    byte[] copy = (byte[])f.Clone();
                    Bytes.WriteU16(copy, o + 2, Proto.TcpMssClamp);
                    uint sum = (uint)(~Bytes.ReadU16(f, l4 + 16) & 0xFFFF);
                    sum += (uint)(~mss & 0xFFFF);
                    sum += (uint)Proto.TcpMssClamp;
                    while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
                    Bytes.WriteU16(copy, l4 + 16, (int)(~sum & 0xFFFF));
                    return copy;
                }
                o += len;
            }
            return f;
        }
    }

    /// <summary>DHCP OFFER / ACK / NAK and the gateway ARP reply, CONTRACTS.md section 9.</summary>
    public sealed class RefDhcpAnswerer : IDhcpAnswerer
    {
        private static bool FindBootp(byte[] f, out int bootp)
        {
            bootp = 0;
            if (f == null || f.Length < 14 + 20 + 8 + 240) return false;
            if (Bytes.ReadU16(f, 12) != 0x0800 || (f[14] >> 4) != 4 || f[23] != 17) return false;
            int ihl = (f[14] & 0x0F) * 4;
            if (ihl < 20 || 14 + ihl + 8 + 240 > f.Length) return false;
            int udp = 14 + ihl;
            if (Bytes.ReadU16(f, udp) != 68 || Bytes.ReadU16(f, udp + 2) != 67) return false;
            bootp = udp + 8;
            if (f[bootp] != 1 || f[bootp + 1] != 1 || f[bootp + 2] != 6) return false;
            if (f[bootp + 236] != 0x63 || f[bootp + 237] != 0x82 || f[bootp + 238] != 0x53 || f[bootp + 239] != 0x63) return false;
            return true;
        }

        /// <summary>Offset of the value of a DHCP option, or -1. length gets its size.</summary>
        private static int FindOption(byte[] f, int bootp, int code, out int length)
        {
            length = 0;
            int o = bootp + 240;
            while (o < f.Length)
            {
                int c = f[o];
                if (c == 255) return -1;
                if (c == 0) { o++; continue; }
                if (o + 1 >= f.Length) return -1;
                int len = f[o + 1];
                if (o + 2 + len > f.Length) return -1;
                if (c == code)
                {
                    length = len;
                    return o + 2;
                }
                o += 2 + len;
            }
            return -1;
        }

        public bool IsAddressRequest(byte[] frame)
        {
            int bootp;
            if (!FindBootp(frame, out bootp)) return false;
            int len;
            int at = FindOption(frame, bootp, 53, out len);
            if (at < 0 || len != 1) return false;
            return frame[at] == 1 || frame[at] == 3;
        }

        public byte[] BuildReply(byte[] requestFrame, int slot)
        {
            int bootp;
            if (!SlotAddress.IsValidSlot(slot) || !FindBootp(requestFrame, out bootp)) return null;
            int len;
            int at = FindOption(requestFrame, bootp, 53, out len);
            if (at < 0 || len != 1) return null;
            int type = requestFrame[at];
            if (type != 1 && type != 3) return null;
            byte[] slotMac = SlotAddress.Mac(slot);
            byte[] slotIp = SlotAddress.Ip(slot);
            if (!Bytes.Same(requestFrame, bootp + 28, slotMac, 0, 6)) return null;

            bool ack = true;
            if (type == 3)
            {
                int a50 = FindOption(requestFrame, bootp, 50, out len);
                if (a50 >= 0 && (len != 4 || !Bytes.Same(requestFrame, a50, slotIp, 0, 4))) ack = false;
                bool ciZero = requestFrame[bootp + 12] == 0 && requestFrame[bootp + 13] == 0 && requestFrame[bootp + 14] == 0 && requestFrame[bootp + 15] == 0;
                if (!ciZero && !Bytes.Same(requestFrame, bootp + 12, slotIp, 0, 4)) ack = false;
                int a54 = FindOption(requestFrame, bootp, 54, out len);
                if (a54 >= 0 && (len != 4 || !SlotAddress.IsGatewayIp(requestFrame, a54))) ack = false;
            }

            byte[] b = new byte[300];
            b[0] = 2;
            b[1] = 1;
            b[2] = 6;
            Buffer.BlockCopy(requestFrame, bootp + 4, b, 4, 4);
            Buffer.BlockCopy(requestFrame, bootp + 10, b, 10, 2);
            if (ack) Buffer.BlockCopy(slotIp, 0, b, 16, 4);
            Buffer.BlockCopy(SlotAddress.GatewayIp(), 0, b, 20, 4);
            Buffer.BlockCopy(requestFrame, bootp + 28, b, 28, 16);
            b[236] = 0x63; b[237] = 0x82; b[238] = 0x53; b[239] = 0x63;
            int o = 240;
            b[o++] = 53; b[o++] = 1;
            b[o++] = (byte)(!ack ? 6 : (type == 1 ? 2 : 5));
            b[o++] = 54; b[o++] = 4; Buffer.BlockCopy(SlotAddress.GatewayIp(), 0, b, o, 4); o += 4;
            if (ack)
            {
                b[o++] = 51; b[o++] = 4; Bytes.WriteU32(b, o, Proto.DhcpLeaseSeconds); o += 4;
                b[o++] = 58; b[o++] = 4; Bytes.WriteU32(b, o, 302400); o += 4;
                b[o++] = 59; b[o++] = 4; Bytes.WriteU32(b, o, 529200); o += 4;
                b[o++] = 1; b[o++] = 4; Buffer.BlockCopy(SlotAddress.SubnetMask(), 0, b, o, 4); o += 4;
                b[o++] = 28; b[o++] = 4; Buffer.BlockCopy(SlotAddress.BroadcastIp(), 0, b, o, 4); o += 4;
                b[o++] = 3; b[o++] = 4; Buffer.BlockCopy(SlotAddress.GatewayIp(), 0, b, o, 4); o += 4;
                b[o++] = 6; b[o++] = 4; Buffer.BlockCopy(SlotAddress.GatewayIp(), 0, b, o, 4); o += 4;
            }
            b[o] = 255;

            bool broadcast = !ack || (Bytes.ReadU16(requestFrame, bootp + 10) & 0x8000) != 0;
            byte[] dstMac = broadcast ? SlotAddress.BroadcastMac() : slotMac;
            return FrameKit.UdpFrame(dstMac, SlotAddress.GatewayMac(), SlotAddress.GatewayIp(), new byte[] { 255, 255, 255, 255 }, 67, 68, b);
        }

        public byte[] BuildGatewayArpReply(byte[] f)
        {
            if (f == null || f.Length < 42) return null;
            if (Bytes.ReadU16(f, 12) != 0x0806 || Bytes.ReadU16(f, 20) != 1) return null;
            if (!SlotAddress.IsGatewayIp(f, 38)) return null;
            byte[] senderMac = Bytes.Slice(f, 22, 6);
            byte[] senderIp = Bytes.Slice(f, 28, 4);
            return FrameKit.Arp(senderMac, SlotAddress.GatewayMac(), 2, SlotAddress.GatewayMac(), SlotAddress.GatewayIp(), senderMac, senderIp);
        }
    }

    /// <summary>
    /// The virtual switch with its start barrier, CONTRACTS.md sections 8.5 and 10.
    /// One lock; events and calls into the port and the carrier happen outside it.
    /// </summary>
    public sealed class RefFrameSwitch : IFrameSwitch
    {
        private sealed class BarrierView : IStartBarrier
        {
            private readonly RefFrameSwitch owner;
            public BarrierView(RefFrameSwitch owner) { this.owner = owner; }
            public BarrierMode Mode
            {
                get { lock (owner.gate) { return owner.mode; } }
                set { owner.SetMode(value); }
            }
            public bool IsHolding { get { lock (owner.gate) { return owner.holding; } } }
            public long AskedAtMs { get { lock (owner.gate) { return owner.askedAtMs; } } }
            public bool Answered { get { lock (owner.gate) { return owner.answered; } } }
            public bool Expired { get { lock (owner.gate) { return owner.expired; } } }
            public void Hold() { owner.Hold(); }
            public void Release() { owner.Release(); }
        }

        private readonly object gate = new object();
        private readonly IClock clock;
        private readonly ILog log;
        private readonly IFrameFilter filter;
        private readonly IDhcpAnswerer dhcp;
        private readonly BarrierView barrier;
        private readonly SwitchStats stats = new SwitchStats();
        private readonly bool[] warned = new bool[8];
        private IDolphinPort port;
        private IFrameCarrier carrier;
        private SlotTable table;
        private FilterOptions filterOptions = new FilterOptions();
        private BarrierMode mode = BarrierMode.HoldDhcp;
        private bool holding = true;
        private bool answered;
        private bool expired;
        private long askedAtMs = -1;
        private byte[] heldRequest;
        private bool attached;
        private GameStage stage = GameStage.NotRunning;
        private bool sentData;
        private bool gotData;
        private int dataThisSecond;
        private long secondStartMs = -1;
        private int fastSeconds;
        private int slowSeconds;
        private FileStream capture;
        private bool disposed;

        public RefFrameSwitch(IClock clock, ILog log) : this(clock, log, new RefFrameFilter(), new RefDhcpAnswerer()) { }

        /// <summary>With a filter and address answerer of the caller's choice (the rig uses this to put a deliberately broken filter in).</summary>
        public RefFrameSwitch(IClock clock, ILog log, IFrameFilter filter, IDhcpAnswerer dhcp)
        {
            this.clock = clock;
            this.log = log;
            this.filter = filter;
            this.dhcp = dhcp;
            barrier = new BarrierView(this);
            for (int i = 0; i < stats.LastFrameFromSlotMs.Length; i++) stats.LastFrameFromSlotMs[i] = -1;
        }

        public event Action<GameStage> StageChanged;
        public event Action<SwitchWarning> Warning;

        public void Attach(IDolphinPort dolphinPort, IFrameCarrier frameCarrier)
        {
            port = dolphinPort;
            carrier = frameCarrier;
            port.FrameFromGame += OnFrameFromGame;
            port.ClientAttached += OnClientAttached;
            port.ClientLost += OnClientLost;
            carrier.FrameReceived += OnPeerFrame;
            if (port.IsClientAttached) OnClientAttached();
        }

        public void SetSlotTable(SlotTable newTable)
        {
            lock (gate) { table = newTable; }
        }

        public SlotTable SlotTable { get { lock (gate) { return table; } } }

        public void SetOptions(SwitchOptions options)
        {
            if (options == null) return;
            lock (gate) { filterOptions = options.Filter ?? new FilterOptions(); }
            SetMode(options.Barrier);
        }

        public IStartBarrier Barrier { get { return barrier; } }
        public GameStage Stage { get { lock (gate) { return stage; } } }

        public long WaitingMs
        {
            get
            {
                lock (gate)
                {
                    if (stage != GameStage.AskedForAddress || askedAtMs < 0) return 0;
                    return clock.NowMs - askedAtMs;
                }
            }
        }

        public SwitchStats GetStats()
        {
            lock (gate)
            {
                SwitchStats c = new SwitchStats();
                c.FromGameForwarded = stats.FromGameForwarded;
                c.FromGameDropped = stats.FromGameDropped;
                c.FromPeerDelivered = stats.FromPeerDelivered;
                c.FromPeerDropped = stats.FromPeerDropped;
                c.DhcpAnswers = stats.DhcpAnswers;
                c.GatewayArpAnswers = stats.GatewayArpAnswers;
                c.TooBig = stats.TooBig;
                c.DroppedByReason = (long[])stats.DroppedByReason.Clone();
                c.GameDataPerSecond = stats.GameDataPerSecond;
                c.LargestFrameFromGame = stats.LargestFrameFromGame;
                c.LastFrameFromSlotMs = (long[])stats.LastFrameFromSlotMs.Clone();
                return c;
            }
        }

        // ---- barrier ------------------------------------------------------------------------------

        private void SetMode(BarrierMode newMode)
        {
            byte[] answerNow = null;
            List<Action> after = new List<Action>();
            lock (gate)
            {
                if (mode == newMode) return;
                mode = newMode;
                if (newMode != BarrierMode.HoldDhcp && heldRequest != null && table != null)
                {
                    answerNow = dhcp.BuildReply(heldRequest, table.MySlot);
                    heldRequest = null;
                    if (answerNow != null)
                    {
                        answered = true;
                        stats.DhcpAnswers++;
                        SetStage(holding && newMode == BarrierMode.HoldFrames ? GameStage.AskedForAddress : GameStage.Searching, after);
                    }
                }
            }
            if (answerNow != null) port.Deliver(answerNow);
            Run(after);
        }

        public void Hold()
        {
            List<Action> after = new List<Action>();
            lock (gate)
            {
                holding = true;
                answered = false;
                expired = false;
                askedAtMs = -1;
                heldRequest = null;
                sentData = false;
                gotData = false;
                fastSeconds = 0;
                slowSeconds = 0;
                SetStage(attached ? GameStage.Booted : GameStage.NotRunning, after);
            }
            Run(after);
        }

        public void Release()
        {
            byte[] reply = null;
            List<Action> after = new List<Action>();
            lock (gate)
            {
                if (!holding) return;
                holding = false;
                sentData = false;
                gotData = false;
                reply = OpenLocked(after);
            }
            if (reply != null) port.Deliver(reply);
            Run(after);
        }

        /// <summary>Called with the lock held when the hold ends. Returns the DHCP answer to deliver, if any.</summary>
        private byte[] OpenLocked(List<Action> after)
        {
            byte[] reply = null;
            if (heldRequest != null && table != null)
            {
                reply = dhcp.BuildReply(heldRequest, table.MySlot);
                heldRequest = null;
                if (reply != null)
                {
                    answered = true;
                    stats.DhcpAnswers++;
                }
            }
            if (attached && answered) SetStage(GameStage.Searching, after);
            return reply;
        }

        // ---- frames ------------------------------------------------------------------------------

        private void OnClientAttached()
        {
            List<Action> after = new List<Action>();
            lock (gate)
            {
                attached = true;
                if (stage == GameStage.NotRunning) SetStage(GameStage.Booted, after);
            }
            Run(after);
        }

        private void OnClientLost(string why)
        {
            List<Action> after = new List<Action>();
            lock (gate)
            {
                attached = false;
                SetStage(GameStage.NotRunning, after);
            }
            Run(after);
        }

        private void OnFrameFromGame(byte[] frame)
        {
            if (frame == null) return;
            Capture(frame);
            byte[] deliver = null;
            byte[] send = null;
            int sendMask = 0;
            bool sendTwice = false;
            List<Action> after = new List<Action>();
            lock (gate)
            {
                if (frame.Length > stats.LargestFrameFromGame) stats.LargestFrameFromGame = frame.Length;
                if (table == null)
                {
                    CountDrop(true, DropReason.Held);
                }
                else
                {
                    FrameDecision d = filter.Classify(FrameDirection.FromGame, -1, frame, table, filterOptions);
                    if (d.Action == FrameAction.Dhcp)
                    {
                        deliver = HandleDhcpLocked(frame, after);
                    }
                    else if (d.Action == FrameAction.GatewayArp)
                    {
                        deliver = dhcp.BuildGatewayArpReply(frame);
                        if (deliver != null) stats.GatewayArpAnswers++;
                    }
                    else if (d.Action == FrameAction.Forward)
                    {
                        if (holding && mode != BarrierMode.Off)
                        {
                            CountDrop(true, DropReason.Held);
                        }
                        else
                        {
                            stats.FromGameForwarded++;
                            if (IsGameData(d.Frame))
                            {
                                dataThisSecond++;
                                sentData = true;
                                CheckLinked(after);
                            }
                            NotePorts(d.Frame);
                            send = d.Frame;
                            sendMask = d.TargetMask;
                            sendTwice = d.Duplicate;
                        }
                    }
                    else
                    {
                        CountDrop(true, d.Reason);
                        if (d.Reason == DropReason.TooBig)
                        {
                            stats.TooBig++;
                            Warn(SwitchWarningKind.FrameTooBig, Texts.FrameTooBig, after);
                        }
                        else if (d.Reason == DropReason.WrongSourceMac)
                        {
                            Warn(SwitchWarningKind.WrongGameAddress, "The game is using a network address that does not belong to this seat. Restart the game from the app.", after);
                        }
                        else if (d.Reason == DropReason.WrongSourceIp && frame.Length >= 34 && frame[26] == 169 && frame[27] == 254)
                        {
                            Warn(SwitchWarningKind.GameSelfAssigned, "The game gave up waiting for its address. Leave Online Race in the game and choose it again.", after);
                        }
                    }
                }
            }
            if (deliver != null) port.Deliver(deliver);
            if (send != null) carrier.SendFrame(sendMask, send, sendTwice);
            Run(after);
        }

        private byte[] HandleDhcpLocked(byte[] frame, List<Action> after)
        {
            if (!dhcp.IsAddressRequest(frame)) return null;
            if (mode == BarrierMode.HoldDhcp && holding)
            {
                heldRequest = frame;
                if (askedAtMs < 0) askedAtMs = clock.NowMs;
                SetStage(GameStage.AskedForAddress, after);
                return null;
            }
            byte[] reply = dhcp.BuildReply(frame, table.MySlot);
            if (reply == null) return null;
            stats.DhcpAnswers++;
            answered = true;
            if (askedAtMs < 0) askedAtMs = clock.NowMs;
            if (mode == BarrierMode.HoldFrames && holding)
            {
                SetStage(GameStage.AskedForAddress, after);
            }
            else
            {
                if (stage > GameStage.Searching)
                {
                    sentData = false;
                    gotData = false;
                }
                SetStage(GameStage.Searching, after);
            }
            return reply;
        }

        private void OnPeerFrame(int fromSlot, byte[] frame)
        {
            if (frame == null) return;
            Capture(frame);
            byte[] deliver = null;
            List<Action> after = new List<Action>();
            lock (gate)
            {
                if (table == null)
                {
                    CountDrop(false, DropReason.Held);
                }
                else
                {
                    FrameDecision d = filter.Classify(FrameDirection.FromPeer, fromSlot, frame, table, filterOptions);
                    if (d.Action == FrameAction.Forward)
                    {
                        if (holding && mode == BarrierMode.HoldFrames)
                        {
                            CountDrop(false, DropReason.Held);
                        }
                        else
                        {
                            stats.FromPeerDelivered++;
                            if (SlotAddress.IsValidSlot(fromSlot)) stats.LastFrameFromSlotMs[fromSlot] = clock.NowMs;
                            if (!holding && IsGameData(d.Frame))
                            {
                                gotData = true;
                                CheckLinked(after);
                            }
                            deliver = d.Frame;
                        }
                    }
                    else
                    {
                        CountDrop(false, d.Action == FrameAction.Drop ? d.Reason : DropReason.LocalOnly);
                    }
                }
            }
            if (deliver != null) port.Deliver(deliver);
            Run(after);
        }

        private static bool IsGameData(byte[] f)
        {
            if (f.Length < 42 || Bytes.ReadU16(f, 12) != 0x0800 || f[23] != 17) return false;
            int l4 = 14 + (f[14] & 0x0F) * 4;
            if (l4 + 4 > f.Length) return false;
            return Bytes.ReadU16(f, l4 + 2) == Proto.GameDataPort;
        }

        private readonly HashSet<long> seenPorts = new HashSet<long>();

        private void NotePorts(byte[] f)
        {
            if (filterOptions.StrictPorts || f.Length < 38 || Bytes.ReadU16(f, 12) != 0x0800) return;
            int protocol = f[23];
            if (protocol != 6 && protocol != 17) return;
            int l4 = 14 + (f[14] & 0x0F) * 4;
            if (l4 + 4 > f.Length) return;
            int src = Bytes.ReadU16(f, l4);
            int dst = Bytes.ReadU16(f, l4 + 2);
            long key = (long)protocol * 4294967296L + (long)src * 65536L + (long)dst;
            if (seenPorts.Count < 256 && seenPorts.Add(key))
            {
                log.App("l2", "New game port seen: " + (protocol == 6 ? "TCP " : "UDP ") + src + " to " + dst + ".");
            }
        }

        private void CheckLinked(List<Action> after)
        {
            if (!holding && sentData && gotData && stage == GameStage.Searching) SetStage(GameStage.Linked, after);
        }

        private void CountDrop(bool fromGame, DropReason reason)
        {
            if (fromGame) stats.FromGameDropped++;
            else stats.FromPeerDropped++;
            int i = (int)reason;
            if (i >= 0 && i < stats.DroppedByReason.Length) stats.DroppedByReason[i]++;
        }

        private void Warn(SwitchWarningKind kind, string text, List<Action> after)
        {
            int i = (int)kind;
            if (warned[i]) return;
            warned[i] = true;
            SwitchWarning w = new SwitchWarning();
            w.Kind = kind;
            w.Text = text;
            log.App("l2", text);
            after.Add(delegate
            {
                Action<SwitchWarning> h = Warning;
                if (h != null) h(w);
            });
        }

        private void SetStage(GameStage next, List<Action> after)
        {
            if (stage == next) return;
            stage = next;
            log.Online("l2", "The game on this PC is now: " + GameStageText.ToWire(next) + ".");
            after.Add(delegate
            {
                Action<GameStage> h = StageChanged;
                if (h != null) h(next);
            });
        }

        private static void Run(List<Action> after)
        {
            for (int i = 0; i < after.Count; i++) after[i]();
        }

        public void Tick()
        {
            byte[] reply = null;
            List<Action> after = new List<Action>();
            lock (gate)
            {
                long now = clock.NowMs;
                if (holding && mode == BarrierMode.HoldDhcp && askedAtMs >= 0 && now - askedAtMs >= Proto.BarrierMaxHoldMs)
                {
                    holding = false;
                    expired = true;
                    sentData = false;
                    gotData = false;
                    reply = OpenLocked(after);
                    Warn(SwitchWarningKind.BarrierExpired, "The game waited too long for the start and was let through early.", after);
                    warned[(int)SwitchWarningKind.BarrierExpired] = false;
                }
                if (secondStartMs < 0) secondStartMs = now;
                while (now - secondStartMs >= 1000)
                {
                    secondStartMs += 1000;
                    stats.GameDataPerSecond = dataThisSecond;
                    dataThisSecond = 0;
                    if (stats.GameDataPerSecond >= Proto.RacingRatePerSecond) { fastSeconds++; slowSeconds = 0; }
                    else if (stats.GameDataPerSecond < 5) { slowSeconds++; fastSeconds = 0; }
                    else { fastSeconds = 0; slowSeconds = 0; }
                    if (stage == GameStage.Linked && fastSeconds >= 3) SetStage(GameStage.Racing, after);
                    else if (stage == GameStage.Racing && slowSeconds >= 3) SetStage(GameStage.Linked, after);
                }
            }
            if (reply != null) port.Deliver(reply);
            Run(after);
        }

        // ---- capture -------------------------------------------------------------------------------

        public void SetCaptureFile(string pathOrNull)
        {
            lock (gate)
            {
                if (capture != null)
                {
                    capture.Dispose();
                    capture = null;
                }
                if (pathOrNull == null) return;
                capture = new FileStream(pathOrNull, FileMode.Create, FileAccess.Write, FileShare.Read);
                byte[] h = new byte[24];
                WriteLe32(h, 0, 0xA1B2C3D4);
                h[4] = 2; h[6] = 4;
                WriteLe32(h, 16, 65535);
                WriteLe32(h, 20, 1);
                capture.Write(h, 0, h.Length);
            }
        }

        private void Capture(byte[] frame)
        {
            lock (gate)
            {
                if (capture == null) return;
                long ms = clock.NowMs;
                byte[] h = new byte[16];
                WriteLe32(h, 0, (uint)(ms / 1000));
                WriteLe32(h, 4, (uint)(ms % 1000) * 1000);
                WriteLe32(h, 8, (uint)frame.Length);
                WriteLe32(h, 12, (uint)frame.Length);
                capture.Write(h, 0, 16);
                capture.Write(frame, 0, frame.Length);
            }
        }

        private static void WriteLe32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (port != null)
            {
                port.FrameFromGame -= OnFrameFromGame;
                port.ClientAttached -= OnClientAttached;
                port.ClientLost -= OnClientLost;
            }
            if (carrier != null) carrier.FrameReceived -= OnPeerFrame;
            SetCaptureFile(null);
        }
    }

    /// <summary>
    /// Stand-in for XLink Kai on loopback, CONTRACTS.md section 3. Runs over any ITransport: a real
    /// loopback UDP socket (live runs) or one end of a MemoryCable (simulated runs).
    /// </summary>
    public sealed class RefDolphinPort : IDolphinPort
    {
        private readonly object gate = new object();
        private readonly Func<ITransport> open;
        private readonly IClock clock;
        private readonly ILog log;
        private readonly DolphinPortStats stats = new DolphinPortStats();
        private ITransport transport;
        private IPEndPoint client;
        private long clientHeardMs = -1;
        private long lastKeepaliveMs = -1;
        private byte[] learnedMac;

        public RefDolphinPort(Func<ITransport> open, IClock clock, ILog log)
        {
            this.open = open;
            this.clock = clock;
            this.log = log;
        }

        public event FrameHandler FrameFromGame;
        public event Action ClientAttached;
        public event Action<string> ClientLost;

        public void Start()
        {
            lock (gate)
            {
                if (transport != null) return;
                try
                {
                    transport = open();
                }
                catch (SocketException e)
                {
                    throw new PortBusyException("The port the game needs is in use.", e);
                }
                catch (InvalidOperationException e)
                {
                    throw new PortBusyException("The port the game needs is in use.", e);
                }
                transport.Received += OnDatagram;
            }
            transport.Start();
            log.App("l2", "Listening for the game on this PC.");
        }

        public void Stop()
        {
            ITransport t;
            lock (gate)
            {
                t = transport;
                transport = null;
                client = null;
            }
            if (t != null)
            {
                t.Received -= OnDatagram;
                t.Dispose();
            }
        }

        public bool IsRunning { get { lock (gate) { return transport != null; } } }
        public IPEndPoint LocalEndPoint { get { lock (gate) { return transport == null ? null : transport.LocalEndPoint; } } }
        public bool IsClientAttached { get { lock (gate) { return client != null; } } }
        public byte[] LearnedMac { get { lock (gate) { return learnedMac == null ? null : (byte[])learnedMac.Clone(); } } }

        public DolphinPortStats GetStats()
        {
            lock (gate)
            {
                DolphinPortStats c = new DolphinPortStats();
                c.FramesFromGame = stats.FramesFromGame;
                c.FramesToGame = stats.FramesToGame;
                c.FramesTooBig = stats.FramesTooBig;
                c.DatagramsFromNonLoopback = stats.DatagramsFromNonLoopback;
                c.UnknownDatagrams = stats.UnknownDatagrams;
                c.LastHeardMs = stats.LastHeardMs;
                return c;
            }
        }

        private static bool StartsWith(byte[] d, string text)
        {
            if (d.Length < text.Length) return false;
            for (int i = 0; i < text.Length; i++) if (d[i] != (byte)text[i]) return false;
            return true;
        }

        private void OnDatagram(byte[] d, IPEndPoint from)
        {
            bool raiseAttached = false;
            string raiseLost = null;
            byte[] frame = null;
            byte[] reply = null;
            ITransport t;
            lock (gate)
            {
                t = transport;
                if (t == null || d == null || from == null) return;
                if (!IPAddress.IsLoopback(from.Address))
                {
                    stats.DatagramsFromNonLoopback++;
                    return;
                }
                long now = clock.NowMs;
                stats.LastHeardMs = now;
                bool fromClient = client != null && client.Equals(from);
                if (d.Length >= 4 && d[0] == (byte)'e' && d[1] == (byte)';' && d[2] == (byte)'e' && d[3] == (byte)';')
                {
                    frame = Bytes.Slice(d, 4, d.Length - 4);
                    if (client == null || (!fromClient && now - clientHeardMs >= 2000))
                    {
                        client = from;
                        fromClient = true;
                        raiseAttached = true;
                    }
                    if (learnedMac == null && frame.Length >= 12) learnedMac = Bytes.Slice(frame, 6, 6);
                    stats.FramesFromGame++;
                }
                else if (StartsWith(d, "connect;"))
                {
                    string text = Encoding.ASCII.GetString(d);
                    string[] parts = text.Split(';');
                    string id = parts.Length > 1 ? parts[1] : "";
                    client = from;
                    fromClient = true;
                    raiseAttached = true;
                    reply = Encoding.ASCII.GetBytes("connected;" + id + ";");
                    if (id.StartsWith("dolphin", StringComparison.Ordinal) && id.Length >= 7 + 17)
                    {
                        try
                        {
                            byte[] mac = Bytes.FromHex(id.Substring(7, 17));
                            if (mac.Length == 6) learnedMac = mac;
                        }
                        catch (FormatException) { }
                    }
                }
                else if (StartsWith(d, "keepalive"))
                {
                    // the echo of our keepalive: liveness only
                }
                else if (StartsWith(d, "disconnect;"))
                {
                    if (fromClient)
                    {
                        client = null;
                        fromClient = false;
                        raiseLost = "disconnect";
                    }
                }
                else
                {
                    stats.UnknownDatagrams++;
                }
                if (fromClient) clientHeardMs = now;
            }
            if (reply != null) t.Send(reply, 0, reply.Length, from);
            if (raiseAttached)
            {
                log.App("l2", "The game connected to the app.");
                Action a = ClientAttached;
                if (a != null) a();
            }
            if (frame != null)
            {
                FrameHandler h = FrameFromGame;
                if (h != null) h(frame);
            }
            if (raiseLost != null)
            {
                Action<string> l = ClientLost;
                if (l != null) l(raiseLost);
            }
        }

        public bool Deliver(byte[] frame)
        {
            ITransport t;
            IPEndPoint to;
            lock (gate)
            {
                t = transport;
                to = client;
                if (t == null || to == null || frame == null) return false;
                if (frame.Length > Proto.DolphinMaxFrameBytes)
                {
                    stats.FramesTooBig++;
                    return false;
                }
                stats.FramesToGame++;
            }
            byte[] d = new byte[4 + frame.Length];
            d[0] = (byte)'e'; d[1] = (byte)';'; d[2] = (byte)'e'; d[3] = (byte)';';
            Buffer.BlockCopy(frame, 0, d, 4, frame.Length);
            t.Send(d, 0, d.Length, to);
            return true;
        }

        public bool Osd(string text)
        {
            ITransport t;
            IPEndPoint to;
            lock (gate)
            {
                t = transport;
                to = client;
            }
            if (t == null || to == null || text == null) return false;
            StringBuilder sb = new StringBuilder("message;");
            for (int i = 0; i < text.Length && i < 120; i++)
            {
                char c = text[i];
                sb.Append(c >= 32 && c < 127 ? c : '?');
            }
            byte[] d = Encoding.ASCII.GetBytes(sb.ToString());
            t.Send(d, 0, d.Length, to);
            return true;
        }

        public void Tick()
        {
            ITransport t;
            IPEndPoint to = null;
            bool lost = false;
            lock (gate)
            {
                t = transport;
                if (t == null || client == null) return;
                long now = clock.NowMs;
                if (now - clientHeardMs >= Proto.DolphinLostMs)
                {
                    client = null;
                    lost = true;
                }
                else if (lastKeepaliveMs < 0 || now - lastKeepaliveMs >= Proto.DolphinKeepaliveMs)
                {
                    lastKeepaliveMs = now;
                    to = client;
                }
            }
            if (to != null)
            {
                byte[] k = Encoding.ASCII.GetBytes("keepalive;");
                t.Send(k, 0, k.Length, to);
            }
            if (lost)
            {
                log.App("l2", "The game stopped answering.");
                Action<string> l = ClientLost;
                if (l != null) l("silent");
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
