using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// Random, mutated and truncated input into every parser in the package. The parsers are
    /// called directly (below the "never throw" safety nets), so an exception fails the test;
    /// every decision that lets a frame through is checked against the rules that must hold
    /// for anything that crosses the internet or reaches the game.
    /// All randomness is seeded: a failure can be run again.
    /// </summary>
    internal static class FuzzTests
    {
        public static void Register(TestRunner r)
        {
            r.Add("fuzz.filter_random_and_mutated", FilterRandomAndMutated);
            r.Add("fuzz.filter_every_truncation", FilterEveryTruncation);
            r.Add("fuzz.dhcp_answerer", DhcpAnswererFuzz);
            r.Add("fuzz.dolphin_port_datagrams", DolphinPortDatagrams);
            r.Add("fuzz.switch_end_to_end", SwitchEndToEnd);
            r.Add("fuzz.switch_four_threads", SwitchFourThreads);
        }

        // ------------------------------------------------------------------ material

        /// <summary>Valid frames of every kind the game sends, from the given seat.</summary>
        internal static List<byte[]> Corpus(int from, int to)
        {
            IDhcpAnswerer answerer = L2Factory.CreateDhcpAnswerer();
            List<byte[]> c = new List<byte[]>();
            c.Add(Frames.DhcpDiscover(from, 0x01020304));
            c.Add(Frames.DhcpRequest(from, 0x01020305));
            c.Add(Frames.ArpRequest(from, Frames.GatewayIp));
            c.Add(Frames.ArpRequest(from, Frames.Ip(to)));
            c.Add(Frames.ArpReply(from, to));
            c.Add(Frames.Arp(1, Frames.BroadcastMac, Frames.Mac(from), Frames.Mac(from), Frames.ZeroIp, Frames.ZeroMac, Frames.Ip(from)));
            c.Add(Frames.GameData(from, to, 20, 1));
            c.Add(Frames.GameData(from, to, 400, 2));
            c.Add(Frames.GameData(from, to, 1258, 3));
            c.Add(Frames.Ssdp(from, 1900, 150));
            c.Add(Frames.Ssdp(from, 40000, 90));
            c.Add(Frames.UdpBroadcast(from, Frames.SubnetBroadcastIp, 26512, 26512, 30));
            c.Add(Frames.UdpBroadcast(from, Frames.LimitedBroadcastIp, 1900, 1900, 30));
            c.Add(Frames.UdpUnicast(from, to, 1900, 1900, 60));
            c.Add(Frames.TcpSyn(from, to, 49152, 1460, false));
            c.Add(Frames.TcpSyn(from, to, 49153, 1460, true));
            c.Add(Frames.TcpSyn(from, to, 49154, 536, false));
            c.Add(Frames.TcpData(from, to, 49152, 1900, 300));
            c.Add(Frames.TcpData(from, to, 1900, 49152, 0));
            c.Add(Frames.Igmp(from));
            c.Add(Frames.Icmp(from, to));
            c.Add(Frames.Pad(Frames.ArpRequest(from, Frames.Ip(to)), 60));
            // Things only the local stand-ins produce: they must never be accepted from anybody.
            c.Add(answerer.BuildReply(Frames.DhcpDiscover(from, 7), from));
            c.Add(answerer.BuildGatewayArpReply(Frames.ArpRequest(from, Frames.GatewayIp)));
            return c;
        }

        private static byte[] RandomBytes(Random rng, int length)
        {
            byte[] b = new byte[length];
            rng.NextBytes(b);
            return b;
        }

        private static int RandomLength(Random rng)
        {
            int pick = rng.Next(100);
            if (pick < 10) return rng.Next(0, 15);
            if (pick < 50) return rng.Next(14, 80);
            if (pick < 85) return rng.Next(60, 400);
            if (pick < 97) return rng.Next(300, 1301);
            return rng.Next(1290, 2200);
        }

        /// <summary>A frame that is wrong in an interesting way.</summary>
        internal static byte[] Strange(Random rng, List<byte[]>[] corpora)
        {
            int how = rng.Next(100);
            if (how < 15) return RandomBytes(rng, RandomLength(rng));

            if (how < 30)
            {
                // A correct Ethernet header from a random seat, random EtherType bias, random rest.
                byte[] f = RandomBytes(rng, Math.Max(14, RandomLength(rng)));
                Buffer.BlockCopy(rng.Next(4) == 0 ? Frames.BroadcastMac : Frames.Mac(rng.Next(8)), 0, f, 0, 6);
                Buffer.BlockCopy(Frames.Mac(rng.Next(8)), 0, f, 6, 6);
                int type = rng.Next(3);
                f[12] = 0x08;
                f[13] = (byte)(type == 0 ? 0x00 : type == 1 ? 0x06 : rng.Next(256));
                if (type == 0 && f.Length > 34)
                {
                    // Mostly plausible IPv4 header fields.
                    f[14] = (byte)(rng.Next(5) == 0 ? rng.Next(256) : 0x45);
                    if (rng.Next(3) != 0) Bytes.WriteU16(f, 16, rng.Next(2) == 0 ? f.Length - 14 : rng.Next(0, 2000));
                    if (rng.Next(3) != 0) { f[20] = 0; f[21] = 0; }
                    int p = rng.Next(6);
                    f[23] = (byte)(p == 0 ? 17 : p == 1 ? 6 : p == 2 ? 2 : p == 3 ? 1 : rng.Next(256));
                    if (rng.Next(2) == 0) Buffer.BlockCopy(Frames.Ip(rng.Next(8)), 0, f, 26, 4);
                    if (rng.Next(2) == 0) Buffer.BlockCopy(Frames.Ip(rng.Next(8)), 0, f, 30, 4);
                }
                return f;
            }

            // A valid frame, damaged.
            List<byte[]> corpus = corpora[rng.Next(corpora.Length)];
            byte[] g = Frames.Clone(corpus[rng.Next(corpus.Count)]);
            if (how < 40) return g;
            int flips = 1 + rng.Next(how < 80 ? 2 : 8);
            for (int i = 0; i < flips; i++)
            {
                int at = rng.Next(3) == 0 ? rng.Next(g.Length) : rng.Next(Math.Min(g.Length, 62));
                int what = rng.Next(4);
                if (what == 0) g[at] = (byte)rng.Next(256);
                else if (what == 1) g[at] ^= (byte)(1 << rng.Next(8));
                else if (what == 2) g[at] = 0xFF;
                else g[at] = 0;
            }
            int shape = rng.Next(10);
            if (shape == 0) g = Frames.Truncate(g, rng.Next(g.Length + 1));
            else if (shape == 1) g = Frames.Pad(g, g.Length + rng.Next(1, 600));
            return g;
        }

        private static List<byte[]>[] AllCorpora()
        {
            List<byte[]>[] all = new List<byte[]>[8];
            for (int s = 0; s < 8; s++) all[s] = Corpus(s, (s + 3) % 8);
            return all;
        }

        /// <summary>pairs[a][b]: what seat a's console sends when its partner is seat b.</summary>
        private static List<byte[]>[][] AllPairs()
        {
            List<byte[]>[][] pairs = new List<byte[]>[8][];
            for (int a = 0; a < 8; a++)
            {
                pairs[a] = new List<byte[]>[8];
                for (int b = 0; b < 8; b++)
                {
                    if (a != b) pairs[a][b] = Corpus(a, b);
                }
            }
            return pairs;
        }

        private static string Hex(byte[] f)
        {
            if (f == null) return "null";
            return f.Length + " bytes " + Bytes.ToHex(Bytes.Slice(f, 0, Math.Min(f.Length, 80)));
        }

        // ------------------------------------------------------------------ the rules for anything let through

        /// <summary>
        /// Returns null when the decision is acceptable, or what is wrong with it. Written against
        /// CONTRACTS.md section 8 with its own little parser, not the filter's.
        /// </summary>
        internal static string Judge(FrameDirection direction, int peerSlot, byte[] input, byte[] inputBefore, SlotTable table, FilterOptions options, FrameDecision d)
        {
            if (d == null) return "no decision";
            if (input != null)
            {
                if (input.Length != inputBefore.Length) return "input length changed";
                for (int i = 0; i < input.Length; i++)
                {
                    if (input[i] != inputBefore[i]) return "the filter changed the caller's frame";
                }
            }
            if (d.Action == FrameAction.Drop)
            {
                if (d.Reason == DropReason.None) return "a drop without a reason";
                return null;
            }
            if (d.Reason != DropReason.None) return "a reason on a frame that was not dropped";
            if (table == null) return "something passed without a room";
            byte[] f = d.Frame;
            if (f == null) return "passed without a frame";
            if (input == null) return "a null frame passed";
            if (f.Length != input.Length) return "length changed";
            if (f.Length < 14 || f.Length > Proto.MaxGameFrameBytes) return "size outside 14..1300 passed";

            bool fromGame = direction == FrameDirection.FromGame;
            int me = table.MySlot;
            int sender = fromGame ? me : peerSlot;
            if (!fromGame && (!table.Has(peerSlot) || peerSlot == me)) return "accepted from somebody who is not another member";
            if (SlotAddress.SlotOfMac(f, 6) != sender) return "source address is not the sender's";
            int etherType = (f[12] << 8) | f[13];
            bool arp = etherType == 0x0806;
            if (!arp && etherType != 0x0800) return "EtherType passed: " + etherType.ToString("x4");
            if (SlotAddress.IsGatewayMac(f, 0)) return "a frame to the gateway's adapter address passed";

            bool group = (f[0] & 1) != 0;
            int toSlot = SlotAddress.SlotOfMac(f, 0);

            int protocol = -1;
            int sourcePort = -1;
            int destinationPort = -1;
            if (arp)
            {
                if (f.Length < 42) return "short ARP passed";
                if (SlotAddress.SlotOfMac(f, 22) != sender) return "ARP sender address is not the sender's";
                bool zeroSpa = f[28] == 0 && f[29] == 0 && f[30] == 0 && f[31] == 0;
                if (!zeroSpa && SlotAddress.SlotOfIp(f, 28) != sender) return "ARP sender IP is not the sender's";
            }
            else
            {
                if (f.Length < 34) return "short IPv4 passed";
                if ((f[14] >> 4) != 4) return "not version 4";
                int ihl = (f[14] & 0x0F) * 4;
                if (ihl < 20 || 14 + ihl > f.Length) return "bad header length passed";
                if ((((f[20] << 8) | f[21]) & 0x3FFF) != 0) return "a fragment passed";
                // (A DHCP request legitimately carries source IP 0.0.0.0: rule I2 comes before I4.)
                if (d.Action != FrameAction.Dhcp && SlotAddress.SlotOfIp(f, 26) != sender) return "source IP is not the sender's";
                if (SlotAddress.IsGatewayIp(f, 30) && d.Action == FrameAction.Forward) return "a packet to the gateway passed";
                protocol = f[23];
                if (protocol != 17 && protocol != 6) return "protocol passed: " + protocol;
                int l4 = 14 + ihl;
                if (l4 + 4 > f.Length) return "no room for ports";
                sourcePort = (f[l4] << 8) | f[l4 + 1];
                destinationPort = (f[l4 + 2] << 8) | f[l4 + 3];
            }

            if (d.Action == FrameAction.Dhcp)
            {
                if (!fromGame) return "DHCP handled for a peer";
                if (protocol != 17 || sourcePort != 68 || destinationPort != 67) return "not a DHCP request";
                return null;
            }
            if (d.Action == FrameAction.GatewayArp)
            {
                if (!fromGame) return "gateway ARP handled for a peer";
                if (!arp || !SlotAddress.IsGatewayIp(f, 38) || ((f[20] << 8) | f[21]) != 1) return "not an ARP request for the gateway";
                return null;
            }
            if (d.Action != FrameAction.Forward) return "unknown action";

            // Nothing local may cross.
            if (arp && SlotAddress.IsGatewayIp(f, 38)) return "ARP for the gateway crossed";
            if (arp && SlotAddress.IsGatewayIp(f, 28)) return "ARP from the gateway's IP crossed";
            if (protocol == 17 && ((sourcePort == 68 && destinationPort == 67) || (sourcePort == 67 && destinationPort == 68))) return "DHCP crossed";
            if (options != null && options.StrictPorts && !arp)
            {
                // 8.4: UDP 26512 or 1900 (either end), TCP 1900 (either end). I7: no UDP broadcast at all.
                bool ok = sourcePort == 1900 || destinationPort == 1900;
                if (protocol == 17 && (sourcePort == 26512 || destinationPort == 26512)) ok = true;
                if (!group && !ok) return "strict ports let " + sourcePort + " to " + destinationPort + " through";
                if (group && SlotAddress.IsBroadcastMac(f, 0)) return "strict ports let a UDP broadcast through";
                if (group && destinationPort != 1900) return "strict ports let a multicast to port " + destinationPort + " through";
            }
            if (!arp && group && protocol != 17) return "a TCP frame to a group address passed";

            if (fromGame)
            {
                if ((d.TargetMask & (1 << me)) != 0) return "target mask includes me";
                if ((d.TargetMask & ~table.OthersMask) != 0) return "target mask includes an empty seat";
                if (group)
                {
                    if (!SlotAddress.IsBroadcastMac(f, 0) && !SlotAddress.IsSsdpMac(f, 0)) return "an unknown group address passed";
                    if (d.TargetMask != table.OthersMask) return "a broadcast must go to every other member";
                    if (!d.Duplicate) return "a broadcast must always be sent twice";
                }
                else
                {
                    if (toSlot < 0 || toSlot == me || !table.Has(toSlot)) return "unicast to somebody who is not another member";
                    if (d.TargetMask != (1 << toSlot)) return "unicast must go to the owner of the address only";
                    bool wanted = options == null || options.DuplicateUnicast;
                    if (d.Duplicate != wanted) return "unicast duplicate does not follow the room setting";
                    if (!arp && SlotAddress.SlotOfIp(f, 30) != toSlot) return "destination IP and adapter address disagree";
                }
            }
            else
            {
                if (d.TargetMask != 0 || d.Duplicate) return "a frame for my game carries a target mask";
                if (group)
                {
                    if (!SlotAddress.IsBroadcastMac(f, 0) && !SlotAddress.IsSsdpMac(f, 0)) return "an unknown group address was accepted";
                }
                else
                {
                    if (toSlot != me) return "a frame for another console was accepted";
                    if (!arp && SlotAddress.SlotOfIp(f, 30) != me) return "destination IP is not mine";
                }
            }

            // A rewritten frame: only a TCP SYN's segment size and the checksum may differ.
            if (!object.ReferenceEquals(f, input))
            {
                if (protocol != 6) return "a frame that is not TCP was rewritten";
                int different = 0;
                for (int i = 0; i < f.Length; i++)
                {
                    if (f[i] != input[i]) different++;
                }
                if (different == 0 || different > 4) return "a rewrite changed " + different + " bytes";
            }
            return null;
        }

        // ------------------------------------------------------------------ filter

        private static void FilterRandomAndMutated()
        {
            const int seed = 771001;
            Random rng = new Random(seed);
            List<byte[]>[] corpora = AllCorpora();
            List<byte[]>[][] pairs = AllPairs();
            List<byte[]>[] one = new List<byte[]>[1];
            long[] reasons = new long[16];
            long[] actions = new long[8];
            long rewritten = 0;
            const int iterations = 600000;

            for (int i = 0; i < iterations; i++)
            {
                SlotTable table = rng.Next(40) == 0 ? null : new SlotTable(rng.Next(8), rng.Next(256));
                FilterOptions options = null;
                if (rng.Next(10) != 0)
                {
                    options = new FilterOptions();
                    options.StrictPorts = rng.Next(3) == 0;
                    options.DuplicateUnicast = rng.Next(2) == 0;
                }
                FrameDirection direction = rng.Next(2) == 0 ? FrameDirection.FromGame : FrameDirection.FromPeer;
                int peerSlot = rng.Next(20) == 0 ? rng.Next(-3, 12) : rng.Next(8);
                byte[] frame;
                int rightSender = table == null ? -1 : (direction == FrameDirection.FromGame ? table.MySlot : peerSlot);
                int rightTarget = table == null ? -1 : (direction == FrameDirection.FromGame ? (table.MySlot + 1 + rng.Next(7)) % 8 : table.MySlot);
                if (rng.Next(2000) == 0) frame = null;
                else if (SlotAddress.IsValidSlot(rightSender) && rightSender != rightTarget && rng.Next(2) == 0)
                {
                    // What the sender's console would really send to that target (then, usually, damaged):
                    // these get deep into the rules.
                    one[0] = pairs[rightSender][rightTarget];
                    frame = Strange(rng, one);
                }
                else
                {
                    frame = Strange(rng, corpora);
                    if (frame.Length >= 12 && SlotAddress.IsValidSlot(rightSender) && rng.Next(2) == 0)
                    {
                        Buffer.BlockCopy(Frames.Mac(rightSender), 0, frame, 6, 6);
                    }
                }
                byte[] before = frame == null ? null : Frames.Clone(frame);

                FrameDecision d;
                try
                {
                    d = FrameFilter.ClassifyCore(direction, peerSlot, frame, table, options);
                }
                catch (Exception e)
                {
                    Check.Fail("seed " + seed + ", iteration " + i + ": " + e.GetType().Name + " for " + direction + " " + Hex(before));
                    return;
                }
                string wrong = Judge(direction, peerSlot, frame, before, table, options, d);
                if (wrong != null)
                {
                    Check.Fail("seed " + seed + ", iteration " + i + ": " + wrong + " (" + direction + ", peer " + peerSlot + ", me "
                        + (table == null ? -1 : table.MySlot) + ", members " + (table == null ? 0 : table.MemberMask) + ") " + Hex(before));
                }
                actions[(int)d.Action]++;
                reasons[(int)d.Reason]++;
                if (d.Action == FrameAction.Forward && !object.ReferenceEquals(d.Frame, frame)) rewritten++;

                // Pure: the same input gives the same answer.
                if (i % 16 == 0)
                {
                    FrameDecision again = FrameFilter.ClassifyCore(direction, peerSlot, frame, table, options);
                    Check.True(again.Action == d.Action && again.Reason == d.Reason && again.TargetMask == d.TargetMask && again.Duplicate == d.Duplicate,
                        "seed " + seed + ", iteration " + i + ": the same input gave a different answer");
                }
            }

            // The fuzz must have reached every rule, or it proves little.
            for (int reason = 1; reason <= 14; reason++)
            {
                Check.True(reasons[reason] > 0, "the fuzz reached drop reason " + (DropReason)reason);
            }
            Check.True(actions[(int)FrameAction.Forward] > 20000, "the fuzz produced frames that pass (" + actions[(int)FrameAction.Forward] + ")");
            Check.True(actions[(int)FrameAction.Dhcp] > 100, "the fuzz produced DHCP requests");
            Check.True(actions[(int)FrameAction.GatewayArp] > 100, "the fuzz produced gateway ARP requests");
            Check.True(rewritten > 10, "the fuzz produced TCP SYNs that were clamped (" + rewritten + ")");
            Check.Equal(0L, FrameFilter.CaughtExceptions, "the filter's safety net was never needed");
            Console.WriteLine("  fuzz: " + iterations + " frames through the filter; " + actions[(int)FrameAction.Forward] + " passed, "
                + actions[(int)FrameAction.Drop] + " dropped, " + actions[(int)FrameAction.Dhcp] + " DHCP, "
                + actions[(int)FrameAction.GatewayArp] + " gateway ARP, " + rewritten + " rewritten; no exception, no rule broken.");
        }

        private static void FilterEveryTruncation()
        {
            IFrameFilter filter = L2Factory.CreateFilter();
            FilterOptions options = new FilterOptions();
            FilterOptions strict = new FilterOptions();
            strict.StrictPorts = true;
            long checkedCount = 0;
            for (int from = 0; from < 8; from += 3)
            {
                int to = (from + 3) % 8;
                SlotTable mine = new SlotTable(from, 0xFF);
                SlotTable theirs = new SlotTable(to, 0xFF);
                List<byte[]> corpus = Corpus(from, to);
                for (int k = 0; k < corpus.Count; k++)
                {
                    byte[] whole = corpus[k];
                    for (int n = 0; n <= whole.Length + 2; n++)
                    {
                        byte[] cut = n <= whole.Length ? Frames.Truncate(whole, n) : Frames.Pad(whole, n);
                        for (int pass = 0; pass < 4; pass++)
                        {
                            FrameDirection direction = pass < 2 ? FrameDirection.FromGame : FrameDirection.FromPeer;
                            SlotTable table = pass < 2 ? mine : theirs;
                            FilterOptions o = (pass & 1) == 0 ? options : strict;
                            byte[] before = Frames.Clone(cut);
                            FrameDecision d;
                            try
                            {
                                d = FrameFilter.ClassifyCore(direction, from, cut, table, o);
                            }
                            catch (Exception e)
                            {
                                Check.Fail("frame " + k + " cut to " + n + ": " + e.GetType().Name);
                                return;
                            }
                            string wrong = Judge(direction, from, cut, before, table, o, d);
                            if (wrong != null) Check.Fail("frame " + k + " cut to " + n + " (" + direction + "): " + wrong);
                            if (n < 14) Check.True(d.Action == FrameAction.Drop && d.Reason == DropReason.TooShort, "frame " + k + " cut to " + n + " is too short");
                            // The public face gives the same answer.
                            FrameDecision same = filter.Classify(direction, from, cut, table, o);
                            Check.True(same.Action == d.Action && same.Reason == d.Reason, "Classify and its core agree");
                            checkedCount++;
                        }
                    }
                }
            }
            Check.True(checkedCount > 50000, "enough cases (" + checkedCount + ")");
            Check.Equal(0L, FrameFilter.CaughtExceptions, "the filter's safety net was never needed");
        }

        // ------------------------------------------------------------------ DHCP

        private static void DhcpAnswererFuzz()
        {
            const int seed = 771002;
            Random rng = new Random(seed);
            IDhcpAnswerer answerer = L2Factory.CreateDhcpAnswerer();
            List<byte[]>[] corpora = AllCorpora();
            long requests = 0;
            long replies = 0;
            long naks = 0;
            long arpReplies = 0;
            const int iterations = 300000;

            for (int i = 0; i < iterations; i++)
            {
                byte[] frame;
                int slot = rng.Next(8);
                int how = rng.Next(10);
                if (how < 6)
                {
                    // A request with random fields and options.
                    Frames.DhcpSpec spec = new Frames.DhcpSpec();
                    spec.MessageType = rng.Next(4) == 0 ? rng.Next(256) : (rng.Next(2) == 0 ? 1 : 3);
                    spec.ClientMac = rng.Next(8) == 0 ? RandomBytes(rng, 6) : Frames.Mac(rng.Next(3) == 0 ? rng.Next(8) : slot);
                    spec.Xid = (uint)rng.Next();
                    spec.BroadcastFlag = rng.Next(2) == 0;
                    if (rng.Next(3) == 0) spec.Ciaddr = rng.Next(2) == 0 ? Frames.Ip(slot) : RandomBytes(rng, 4);
                    if (rng.Next(2) == 0) spec.RequestedIp = rng.Next(3) != 0 ? Frames.Ip(slot) : RandomBytes(rng, 4);
                    if (rng.Next(2) == 0) spec.ServerId = rng.Next(3) != 0 ? Frames.GatewayIp : RandomBytes(rng, 4);
                    if (rng.Next(20) == 0) spec.Magic = false;
                    if (rng.Next(20) == 0) spec.IncludeType = false;
                    if (rng.Next(30) == 0) spec.BootpOp = rng.Next(256);
                    frame = Frames.Dhcp(spec);
                    int damage = rng.Next(6);
                    if (damage == 0)
                    {
                        int flips = 1 + rng.Next(6);
                        for (int k = 0; k < flips; k++) frame[rng.Next(frame.Length)] = (byte)rng.Next(256);
                    }
                    else if (damage == 1)
                    {
                        // Damage in the option area, where the lengths live.
                        int flips = 1 + rng.Next(4);
                        for (int k = 0; k < flips; k++)
                        {
                            int at = 42 + 240 + rng.Next(Math.Max(1, frame.Length - 282));
                            if (at < frame.Length) frame[at] = (byte)rng.Next(256);
                        }
                    }
                    else if (damage == 2) frame = Frames.Truncate(frame, rng.Next(frame.Length + 1));
                }
                else if (how < 8)
                {
                    frame = Strange(rng, corpora);
                }
                else
                {
                    frame = RandomBytes(rng, RandomLength(rng));
                }
                byte[] before = Frames.Clone(frame);

                bool parsed;
                bool isRequest;
                byte[] reply;
                byte[] arpReply;
                try
                {
                    DhcpAnswerer.Request request;
                    parsed = DhcpAnswerer.TryParse(frame, out request);
                    isRequest = answerer.IsAddressRequest(frame);
                    reply = answerer.BuildReply(frame, slot);
                    arpReply = answerer.BuildGatewayArpReply(frame);
                }
                catch (Exception e)
                {
                    Check.Fail("seed " + seed + ", iteration " + i + ": " + e.GetType().Name + " for " + Hex(before));
                    return;
                }
                Check.BytesEqual(before, frame, "the answerer does not change the request");
                Check.Equal(parsed, isRequest, "seed " + seed + ", iteration " + i + ": TryParse and IsAddressRequest agree");
                if (isRequest) requests++;
                if (reply != null)
                {
                    replies++;
                    if (!isRequest) Check.Fail("seed " + seed + ", iteration " + i + ": a reply to something that is not a request");
                    Check.Equal(342, reply.Length, "reply size");
                    Check.True(Frames.IpChecksumOk(reply) && Frames.TransportChecksumOk(reply), "seed " + seed + ", iteration " + i + ": reply checksums");
                    Check.BytesEqual(Frames.GatewayMac, Bytes.Slice(reply, 6, 6), "reply comes from the gateway");
                    Check.BytesEqual(Frames.Mac(slot), Bytes.Slice(reply, 42 + 28, 6), "reply names this seat's console");
                    int type;
                    byte[] yiaddr;
                    uint xid;
                    Check.True(Frames.ReadDhcpReply(reply, out type, out yiaddr, out xid), "reply parses");
                    if (type == 6)
                    {
                        naks++;
                        Check.BytesEqual(Frames.ZeroIp, yiaddr, "NAK gives no address");
                    }
                    else
                    {
                        Check.True(type == 2 || type == 5, "OFFER or ACK");
                        Check.BytesEqual(Frames.Ip(slot), yiaddr, "only ever this seat's address");
                    }
                }
                if (arpReply != null)
                {
                    arpReplies++;
                    Check.Equal(60, arpReply.Length, "ARP reply size");
                    Check.BytesEqual(Frames.GatewayMac, Bytes.Slice(arpReply, 22, 6), "ARP reply names the gateway's adapter");
                    Check.BytesEqual(Frames.GatewayIp, Bytes.Slice(arpReply, 28, 4), "ARP reply names the gateway's IP");
                    Check.BytesEqual(Bytes.Slice(before, 22, 6), Bytes.Slice(arpReply, 0, 6), "ARP reply goes back to the request's sender address");
                    Check.BytesEqual(Bytes.Slice(before, 22, 10), Bytes.Slice(arpReply, 32, 10), "ARP reply's target is the request's sender");
                    Check.True(SlotAddress.IsGatewayIp(before, 38) && before[20] == 0 && before[21] == 1, "only a request for the gateway is answered");
                }
            }
            Check.True(requests > 10000, "the fuzz produced requests (" + requests + ")");
            Check.True(replies > 5000, "the fuzz produced replies (" + replies + ")");
            Check.True(naks > 100, "the fuzz produced NAKs (" + naks + ")");
            Check.True(arpReplies > 100, "the fuzz produced gateway ARP replies (" + arpReplies + ")");
            Check.Equal(0L, DhcpAnswerer.CaughtExceptions, "the answerer's safety net was never needed");
            Console.WriteLine("  fuzz: " + iterations + " frames through the DHCP answerer; " + requests + " requests, " + replies
                + " replies (" + naks + " NAK), " + arpReplies + " gateway ARP replies; no exception.");
        }

        // ------------------------------------------------------------------ Dolphin port

        private static void DolphinPortDatagrams()
        {
            const int seed = 771003;
            Random rng = new Random(seed);
            FakeClock clock = new FakeClock(50000);
            MemoryLog log = new MemoryLog();
            DolphinPortOptions o = new DolphinPortOptions();
            o.Port = 0;
            DolphinPort port = (DolphinPort)L2Factory.CreateDolphinPort(o, clock, log);
            DolphinPortOptions ho = new DolphinPortOptions();
            ho.BindAddress = "127.0.0.23";
            ho.Port = 0;
            DolphinHub hub = L2Factory.CreateDolphinHub(ho, clock, log);
            long raised = 0;
            long attachedEvents = 0;
            long lostEvents = 0;
            port.FrameFromGame += delegate(byte[] f)
            {
                raised++;
                if (f == null || f.Length > Proto.DolphinMaxFrameBytes) throw new InvalidOperationException("bad frame raised");
            };
            port.ClientAttached += delegate { attachedEvents++; };
            port.ClientLost += delegate(string why) { lostEvents++; };
            string[] prefixes = { "connect;", "connect;dolphin00:09:bf:77:01:0", "e;e;", "keepalive", "keepalive;", "disconnect;", "disconnected;",
                "message;", "setting;chat;", "connected;", "e;", "c", "" };

            using (FakeDolphin sinkA = new FakeDolphin(new IPEndPoint(IPAddress.Loopback, 9)))
            using (FakeDolphin sinkB = new FakeDolphin(new IPEndPoint(IPAddress.Loopback, 9)))
            {
                sinkA.KeepFrames = false;
                sinkB.KeepFrames = false;
                sinkA.EchoKeepalive = false;
                sinkB.EchoKeepalive = false;
                IPEndPoint[] senders = { sinkA.LocalEndPoint, sinkA.LocalEndPoint, sinkA.LocalEndPoint, sinkB.LocalEndPoint,
                    new IPEndPoint(IPAddress.Parse("192.168.50.7"), 34523), null };
                try
                {
                    port.Start();
                    hub.Start();
                    const int iterations = 60000;
                    for (int i = 0; i < iterations; i++)
                    {
                        int op = rng.Next(100);
                        try
                        {
                            if (op < 80)
                            {
                                byte[] head = Encoding.ASCII.GetBytes(prefixes[rng.Next(prefixes.Length)]);
                                int tailLength = rng.Next(10) == 0 ? rng.Next(1900, 2300) : rng.Next(0, 120);
                                byte[] tail = RandomBytes(rng, tailLength);
                                if (rng.Next(3) == 0)
                                {
                                    for (int k = 0; k < tail.Length; k++) tail[k] = (byte)(0x21 + tail[k] % 0x5E);
                                }
                                if (rng.Next(4) == 0 && tail.Length > 2) tail[rng.Next(tail.Length)] = (byte)';';
                                byte[] datagram = new byte[head.Length + tail.Length];
                                Buffer.BlockCopy(head, 0, datagram, 0, head.Length);
                                Buffer.BlockCopy(tail, 0, datagram, head.Length, tail.Length);
                                int length = rng.Next(30) == 0 ? rng.Next(-2, datagram.Length + 3) : datagram.Length;
                                IPEndPoint from = senders[rng.Next(senders.Length)];
                                if (rng.Next(4) == 0) hub.HandleDatagram(datagram, length, from);
                                else port.HandleDatagram(datagram, length, from);
                            }
                            else if (op < 88)
                            {
                                clock.Advance(rng.Next(0, 4000));
                                port.Tick();
                                for (int s = 0; s < 8; s++) hub.GetPort(s).Tick();
                            }
                            else if (op < 94)
                            {
                                byte[] frame = rng.Next(20) == 0 ? null : RandomBytes(rng, rng.Next(10) == 0 ? rng.Next(2000, 2100) : rng.Next(0, 400));
                                port.Deliver(frame);
                                hub.GetPort(rng.Next(8)).Deliver(frame);
                            }
                            else if (op < 98)
                            {
                                string text = rng.Next(10) == 0 ? null : new string((char)rng.Next(1, 0x3000), rng.Next(0, 300));
                                port.Osd(text);
                                hub.GetPort(rng.Next(8)).Osd(text);
                            }
                            else
                            {
                                port.GetStats();
                                byte[] mac = port.LearnedMac;
                                if (mac != null && mac.Length != 6) Check.Fail("a learned address that is not 6 bytes");
                                if (rng.Next(20) == 0)
                                {
                                    port.Stop();
                                    port.Start();
                                }
                            }
                        }
                        catch (CheckFailedException)
                        {
                            throw;
                        }
                        catch (Exception e)
                        {
                            Check.Fail("seed " + seed + ", iteration " + i + " (operation " + op + "): " + e.GetType().Name);
                        }
                    }

                    DolphinPortStats stats = port.GetStats();
                    Check.Equal(stats.FramesFromGame, raised, "every counted frame was raised, and nothing else");
                    Check.True(raised > 1000, "the fuzz produced frames (" + raised + ")");
                    Check.True(attachedEvents > 100, "the fuzz attached games (" + attachedEvents + ")");
                    Check.True(lostEvents > 10, "the fuzz lost games (" + lostEvents + ")");
                    Check.True(stats.DatagramsFromNonLoopback > 1000, "datagrams that did not come from this PC were counted");
                    Check.True(stats.FramesTooBig > 0, "oversized frames were counted");
                    Check.False(log.Contains("A problem while handling game traffic"), "no handler ever failed");

                    // After all that, it still works.
                    port.Stop();
                    port.Start();
                    using (FakeDolphin real = new FakeDolphin(port.LocalEndPoint))
                    {
                        long before = raised;
                        real.Connect("00:09:bf:77:01:01");
                        Check.True(real.WaitText("connected;dolphin00:09:bf:77:01:01;", 1, 3000), "a real game can still attach");
                        real.SendFrame(Frames.GameData(0, 1, 20, 1));
                        Check.True(Wait.Until(delegate { return Volatile.Read(ref raised) == before + 1; }, 3000), "and its frames arrive");
                    }
                    Thread.Sleep(50);
                    Check.False(sinkA.SawDisconnected || sinkB.SawDisconnected, "nothing ever made the port say 'disconnected'");
                    PortTests.AssertNoAddresses(log);
                }
                finally
                {
                    port.Dispose();
                    hub.Dispose();
                }
            }
        }

        // ------------------------------------------------------------------ the switch, end to end

        /// <summary>An overlay stand-in that checks every frame the switch hands it.</summary>
        private sealed class CheckingCarrier : IFrameCarrier
        {
            public FrameSwitch Owner;
            public long Sends;
            public string Error;
            public event PeerFrameHandler FrameReceived;

            public void SendFrame(int targetMask, byte[] frame, bool duplicate)
            {
                Interlocked.Increment(ref Sends);
                SlotTable t = Owner.SlotTable;
                if (frame == null || frame.Length < 14 || frame.Length > Proto.MaxGameFrameBytes) Error = "a frame of a wrong size was sent";
                else if (t != null && SlotAddress.SlotOfMac(frame, 6) != t.MySlot) Error = "a frame without my console's address was sent";
                else if (SlotAddress.IsGatewayMac(frame, 0) || SlotAddress.IsGatewayMac(frame, 6)) Error = "a gateway frame was sent";
                else if (t != null && (targetMask & (1 << t.MySlot)) != 0) Error = "a frame was sent to myself";
                else if (L2Wire.IsUdp(frame, 68, 67) || L2Wire.IsUdp(frame, 67, 68)) Error = "DHCP was sent";
                else if (((frame[0] & 1) != 0) && !duplicate) Error = "a broadcast was not flagged for duplication";
            }

            public void PeerSends(int fromSlot, byte[] frame)
            {
                PeerFrameHandler h = FrameReceived;
                if (h != null) h(fromSlot, frame);
            }
        }

        private static string JudgeDelivered(byte[] f)
        {
            if (f == null || f.Length < 14 || f.Length > Proto.MaxGameFrameBytes) return "a frame of a wrong size was given to the game";
            if (SlotAddress.IsGatewayMac(f, 6))
            {
                // Only the two local answers carry the gateway's address.
                if (f.Length == 60 && f[12] == 0x08 && f[13] == 0x06) return null;
                if (f.Length == 342 && L2Wire.IsUdp(f, 67, 68)) return null;
                return "an unknown frame with the gateway's address was given to the game";
            }
            if (SlotAddress.SlotOfMac(f, 6) < 0) return "a frame from an unknown adapter address was given to the game";
            if (L2Wire.IsUdp(f, 67, 68) || L2Wire.IsUdp(f, 68, 67)) return "a peer's DHCP was given to the game";
            return null;
        }

        private static void SwitchEndToEnd()
        {
            const int seed = 771004;
            Random rng = new Random(seed);
            List<byte[]>[] corpora = AllCorpora();
            List<byte[]>[][] pairs = AllPairs();
            List<byte[]>[] one = new List<byte[]>[1];
            FakeClock clock = new FakeClock(1000);
            MemoryLog log = new MemoryLog();
            FakePort port = new FakePort();
            port.KeepDelivered = false;
            CheckingCarrier carrier = new CheckingCarrier();
            FrameSwitch sw = (FrameSwitch)L2Factory.CreateSwitch(clock, log);
            carrier.Owner = sw;
            string deliveredError = null;
            port.OnDeliver = delegate(byte[] f)
            {
                string wrong = JudgeDelivered(f);
                if (wrong == null)
                {
                    SlotTable t = sw.SlotTable;
                    if (t != null && !SlotAddress.IsGatewayMac(f, 6) && SlotAddress.SlotOfMac(f, 6) == t.MySlot) wrong = "my own console's frame was given back to the game";
                }
                if (wrong != null && deliveredError == null) deliveredError = wrong;
            };
            long stageEvents = 0;
            long warnings = 0;
            sw.StageChanged += delegate(GameStage s) { stageEvents++; };
            sw.Warning += delegate(SwitchWarning wng) { warnings++; };
            sw.Attach(port, carrier);
            sw.SetSlotTable(new SlotTable(2, 0xFF));
            sw.Hold();
            port.AttachGame();
            const int iterations = 300000;

            for (int i = 0; i < iterations; i++)
            {
                int op = rng.Next(1000);
                try
                {
                    if (op < 600)
                    {
                        SlotTable t = sw.SlotTable;
                        byte[] frame;
                        if (rng.Next(3000) == 0) frame = null;
                        else if (t != null && rng.Next(2) == 0)
                        {
                            // What this seat's console would really send (then, usually, damaged).
                            one[0] = pairs[t.MySlot][(t.MySlot + 1 + rng.Next(7)) % 8];
                            frame = Strange(rng, one);
                        }
                        else
                        {
                            frame = Strange(rng, corpora);
                            if (frame.Length >= 12 && t != null && rng.Next(3) != 0) Buffer.BlockCopy(Frames.Mac(t.MySlot), 0, frame, 6, 6);
                        }
                        port.GameSends(frame);
                    }
                    else if (op < 950)
                    {
                        SlotTable t = sw.SlotTable;
                        int from = rng.Next(30) == 0 ? rng.Next(-2, 12) : rng.Next(8);
                        byte[] frame;
                        if (rng.Next(3000) == 0) frame = null;
                        else if (t != null && SlotAddress.IsValidSlot(from) && from != t.MySlot && rng.Next(2) == 0)
                        {
                            // What that seat's console would really send to mine (then, usually, damaged).
                            one[0] = pairs[from][t.MySlot];
                            frame = Strange(rng, one);
                        }
                        else
                        {
                            frame = Strange(rng, corpora);
                            if (frame.Length >= 12 && SlotAddress.IsValidSlot(from) && rng.Next(3) != 0) Buffer.BlockCopy(Frames.Mac(from), 0, frame, 6, 6);
                        }
                        carrier.PeerSends(from, frame);
                    }
                    else if (op < 960) sw.Hold();
                    else if (op < 972) sw.Release();
                    else if (op < 977) sw.SetSlotTable(rng.Next(5) == 0 ? null : new SlotTable(rng.Next(8), rng.Next(256)));
                    else if (op < 982)
                    {
                        SwitchOptions so = null;
                        if (rng.Next(6) != 0)
                        {
                            so = new SwitchOptions();
                            so.Barrier = (BarrierMode)rng.Next(3);
                            so.Filter.StrictPorts = rng.Next(3) == 0;
                            so.Filter.DuplicateUnicast = rng.Next(2) == 0;
                            if (rng.Next(10) == 0) so.Filter = null;
                        }
                        sw.SetOptions(so);
                    }
                    else if (op < 992)
                    {
                        clock.Advance(rng.Next(4) == 0 ? rng.Next(0, 30000) : rng.Next(0, 50));
                        sw.Tick();
                    }
                    else if (op < 994) port.AttachGame();
                    else if (op < 996) port.LoseGame(rng.Next(2) == 0 ? "silent" : "disconnect");
                    else if (op < 998) sw.Barrier.Mode = (BarrierMode)rng.Next(3);
                    else
                    {
                        sw.GetStats();
                        GameStage stage = sw.Stage;
                        long waiting = sw.WaitingMs;
                        if (waiting < 0) Check.Fail("negative waiting time");
                        if ((int)stage < 0 || (int)stage > (int)GameStage.Racing) Check.Fail("a stage that does not exist");
                    }
                }
                catch (CheckFailedException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    Check.Fail("seed " + seed + ", iteration " + i + " (operation " + op + "): " + e.GetType().Name + " " + e.StackTrace);
                }
                if (carrier.Error != null) Check.Fail("seed " + seed + ", iteration " + i + ": " + carrier.Error);
                if (deliveredError != null) Check.Fail("seed " + seed + ", iteration " + i + ": " + deliveredError);
                if (i % 5000 == 0) SwitchTests.CheckAccounting(sw, "iteration " + i);
            }

            SwitchTests.CheckAccounting(sw, "end");
            SwitchStats st = sw.GetStats();
            SwitchCounters c = sw.GetCounters();
            Check.Equal(st.FromGameForwarded + c.SaidAgain, Interlocked.Read(ref carrier.Sends), "every forwarded frame was one send, and nothing else was sent");
            Check.Equal(st.FromPeerDelivered + st.DhcpAnswers + st.GatewayArpAnswers, port.DeliveredCount, "everything given to the game is accounted for");
            Check.Equal(0L, c.HandlerFaults, "no handler fault");
            Check.True(st.FromGameForwarded > 1000, "frames were forwarded (" + st.FromGameForwarded + ")");
            Check.True(st.FromPeerDelivered > 1000, "frames were delivered (" + st.FromPeerDelivered + ")");
            Check.True(st.DhcpAnswers > 50, "addresses were given (" + st.DhcpAnswers + ")");
            Check.True(st.GatewayArpAnswers > 50, "gateway ARP was answered (" + st.GatewayArpAnswers + ")");
            Check.True(stageEvents > 100, "stages changed (" + stageEvents + ")");
            Check.True(warnings > 3, "warnings were raised (" + warnings + ")");
            for (int reason = 1; reason <= 14; reason++)
            {
                Check.True(st.DroppedByReason[reason] > 0, "the fuzz reached drop reason " + (DropReason)reason);
            }
            Check.Equal(0L, FrameFilter.CaughtExceptions, "the filter's safety net was never needed");
            Check.Equal(0L, DhcpAnswerer.CaughtExceptions, "the answerer's safety net was never needed");
            PortTests.AssertNoAddresses(log);
            sw.Dispose();
            Console.WriteLine("  fuzz: " + iterations + " operations on one switch; " + c.FromGameTotal + " frames from the game ("
                + st.FromGameForwarded + " forwarded), " + c.FromPeerTotal + " from peers (" + st.FromPeerDelivered
                + " delivered), " + st.DhcpAnswers + " address answers; accounting exact, no exception.");
        }

        /// <summary>
        /// The real thread model: the game's frames, two peers' frames and the timer all arrive on
        /// different threads at once while the room changes its mind. Must not deadlock, must not
        /// throw, and the counters must still add up exactly.
        /// </summary>
        private static void SwitchFourThreads()
        {
            FakeClock clock = new FakeClock(1000);
            MemoryLog log = new MemoryLog();
            FakePort port = new FakePort();
            port.KeepDelivered = false;
            CheckingCarrier carrier = new CheckingCarrier();
            FrameSwitch sw = (FrameSwitch)L2Factory.CreateSwitch(clock, log);
            carrier.Owner = sw;
            long stageEvents = 0;
            int inHandler = 0;
            string handlerError = null;
            sw.StageChanged += delegate(GameStage s)
            {
                // Events are promised one at a time, in order.
                if (Interlocked.Increment(ref inHandler) != 1) handlerError = "two StageChanged handlers ran at once";
                Interlocked.Increment(ref stageEvents);
                sw.GetStats();
                Interlocked.Decrement(ref inHandler);
            };
            sw.Attach(port, carrier);
            SwitchOptions off = new SwitchOptions();
            sw.SetOptions(off);
            sw.SetSlotTable(new SlotTable(0, SlotTable.MaskOf(0, 1, 2)));
            sw.Hold();
            port.AttachGame();

            const int perThread = 60000;
            string[] failures = new string[4];
            long gameSent = 0;
            long peerSent = 0;
            ThreadStart game = delegate
            {
                try
                {
                    Random rng = new Random(1);
                    for (int i = 0; i < perThread; i++)
                    {
                        int pick = rng.Next(20);
                        byte[] f;
                        if (i % 97 == 0) f = Frames.Notify(0, rng.Next(3), rng.Next(8) != 0);
                        else if (i % 1009 == 0) f = Frames.DhcpRelease(0, (uint)i);
                        else if (pick == 0) f = Frames.DhcpDiscover(0, (uint)i);
                        else if (pick == 1) f = Frames.ArpRequest(0, Frames.GatewayIp);
                        else if (pick == 2) f = Frames.Ssdp(0, 1900, 100);
                        else if (pick == 3) f = new byte[5];
                        else f = Frames.GameData(0, 1 + (i & 1), 40, i);
                        port.GameSends(f);
                        Interlocked.Increment(ref gameSent);
                    }
                }
                catch (Exception e) { failures[0] = e.GetType().Name + ": " + e.Message; }
            };
            ParameterizedThreadStart peer = delegate(object state)
            {
                int me = (int)state;
                try
                {
                    Random rng = new Random(10 + me);
                    for (int i = 0; i < perThread; i++)
                    {
                        int pick = rng.Next(20);
                        byte[] f;
                        if (pick == 0) f = Frames.DhcpDiscover(me, (uint)i);
                        else if (pick == 1) f = Frames.ArpRequest(me, Frames.Ip(0));
                        else if (pick == 2) f = Frames.GameData(me, 3, 40, i);
                        else f = Frames.GameData(me, 0, 40, i);
                        carrier.PeerSends(me, f);
                        Interlocked.Increment(ref peerSent);
                    }
                }
                catch (Exception e) { failures[me] = e.GetType().Name + ": " + e.Message; }
            };
            bool stop = false;
            ThreadStart control = delegate
            {
                try
                {
                    Random rng = new Random(99);
                    while (!Volatile.Read(ref stop))
                    {
                        clock.Advance(rng.Next(1, 40));
                        sw.Tick();
                        int pick = rng.Next(200);
                        if (pick == 0) sw.Hold();
                        else if (pick < 4) sw.Release();
                        else if (pick == 4) sw.SetSlotTable(new SlotTable(0, SlotTable.MaskOf(0, 1, 2)));
                        else if (pick == 5)
                        {
                            SwitchOptions o = new SwitchOptions();
                            o.Barrier = (BarrierMode)rng.Next(3);
                            sw.SetOptions(o);
                        }
                        else if (pick == 6) sw.SetSlotTable(new SlotTable(0, SlotTable.MaskOf(0, 1)));
                        else if (pick == 7) { GameStage s = sw.Stage; long wait = sw.WaitingMs; if (wait < 0 || (int)s < 0) failures[3] = "bad reading"; }
                        if (pick > 150) Thread.Yield();
                    }
                }
                catch (Exception e) { failures[3] = e.GetType().Name + ": " + e.Message; }
            };

            Thread[] threads = { new Thread(game), new Thread(peer), new Thread(peer), new Thread(control) };
            for (int i = 0; i < threads.Length; i++) threads[i].IsBackground = true;
            threads[0].Start();
            threads[1].Start(1);
            threads[2].Start(2);
            threads[3].Start();
            bool finished = threads[0].Join(60000) && threads[1].Join(60000) && threads[2].Join(60000);
            Volatile.Write(ref stop, true);
            finished = threads[3].Join(10000) && finished;
            Check.True(finished, "all four threads finished (no deadlock)");
            for (int i = 0; i < failures.Length; i++) Check.IsNull(failures[i], "thread " + i);
            Check.IsNull(handlerError, "event order");
            Check.IsNull(carrier.Error, "what was sent");

            SwitchTests.CheckAccounting(sw, "after the threads");
            SwitchCounters c = sw.GetCounters();
            SwitchStats st = sw.GetStats();
            Check.Equal((long)perThread, c.FromGameTotal, "every frame from the game was counted exactly once");
            Check.Equal(2L * perThread, c.FromPeerTotal, "every frame from the peers was counted exactly once");
            Check.True(c.SaidAgain > 0, "announcements were repeated (" + c.SaidAgain + ")");
            Check.Equal(st.FromGameForwarded + c.SaidAgain, Interlocked.Read(ref carrier.Sends), "sends match the forwarded count");
            Check.Equal(st.FromPeerDelivered + st.DhcpAnswers + st.GatewayArpAnswers, port.DeliveredCount, "deliveries match");
            Check.Equal(0L, c.HandlerFaults, "no handler fault");
            Check.True(Interlocked.Read(ref stageEvents) > 0, "stages changed while it ran");
            sw.Dispose();
        }
    }
}
