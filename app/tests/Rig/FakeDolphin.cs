using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace Ddo.Tests
{
    public enum FakeGameState
    {
        /// <summary>Not started.</summary>
        Off = 0,
        /// <summary>Emulator running, "connect;" sent, title screen.</summary>
        Booted = 1,
        /// <summary>The player chose Online Race; the game is asking for its address (DHCP).</summary>
        AskingAddress = 2,
        /// <summary>The game has an address and is looking for the other consoles.</summary>
        Searching = 3,
        /// <summary>Race data at full rate.</summary>
        Racing = 4
    }

    /// <summary>A made-up console as the stand-in for the engine needs it: what happens to Dolphin itself.</summary>
    public interface IStandInGame : IDisposable
    {
        /// <summary>The emulator has started and shows the title screen.</summary>
        void Boot();
        /// <summary>The app (or the player) closes it properly.</summary>
        void PowerOff();
        /// <summary>It is gone from one moment to the next, without a goodbye.</summary>
        void Kill();
        /// <summary>Called every few milliseconds by the app that started it.</summary>
        void Tick();
    }

    public sealed class FakeGameOptions
    {
        /// <summary>The seat this console was started for (decides the adapter address passed "on the command line").</summary>
        public int Slot;
        /// <summary>Null = the slot's address. Set it to test a console started with the wrong address.</summary>
        public byte[] Mac;
        /// <summary>DHCP DISCOVER repeat. The real game's value is not measured.</summary>
        public int DhcpRetryMs = 2000;
        /// <summary>After this long without an answer the fake self-assigns 169.254.x.x, as the real game is reported to (30-40 s, unmeasured).</summary>
        public int DhcpGiveUpMs = 35000;
        public bool DhcpBroadcastFlag;
        public int SsdpIntervalMs = 500;
        public int LinkRateHz = 10;
        public int RaceRateHz = 60;
        /// <summary>Fetch each peer's description over TCP 1900 before linking (exercises the TCP path and the MSS clamp).</summary>
        public bool FetchDescription = true;
        public int DescriptionBytes = 2600;
        /// <summary>UDP payload of one game-data datagram.</summary>
        public int DataBytes = 40;
    }

    /// <summary>What a fake console knows and measured about one other console.</summary>
    public sealed class FakePeer
    {
        public int Console;
        public byte[] Ip;
        public byte[] Mac;
        public bool Heard;
        public bool DescriptionDone;
        public long LinkedAtUs = -1;
        public long LastArpAskUs = -1;

        /// <summary>Discovery multicasts from this peer (serial numbers), with delay.</summary>
        public StreamMeter Discovery = new StreamMeter();
        /// <summary>Link-rate game data from this peer.</summary>
        public StreamMeter LinkData = new StreamMeter();
        /// <summary>Race-rate game data from this peer, for the stream id in RaceStreamSeen.</summary>
        public StreamMeter RaceData = new StreamMeter();
        public int RaceStreamSeen = -1;
        public long SessionSeen = -1;

        public long LinkSent;
        public long RaceSent;
        internal long NextLinkSeq = 1;
        internal long NextRaceSeq = 1;

        // description fetch (client side)
        internal int TcpPort;
        internal uint TcpIss;
        internal uint TcpServerIss;
        internal bool TcpSynAcked;
        internal long TcpStartedUs = -1;
        internal bool[] DescHave;
        internal byte[] DescBytes;
        internal int DescTotal = -1;

        public bool Linked { get { return LinkedAtUs >= 0; } }
    }

    /// <summary>
    /// A stand-in for one Dolphin running the game, as far as the network can tell.
    /// It speaks Dolphin's side of the XLink Kai adapter protocol (DESIGN 4.3) over an ITransport
    /// (a real loopback UDP socket, or one end of a MemoryCable), and behaves like a console on a
    /// LAN: DHCP, ARP probes and replies, an IGMP report, SSDP-like discovery multicasts with unicast
    /// answers, a description fetch over TCP 1900, then game data on UDP 26512 to every console it
    /// has linked with - 10 a second while linking, 60 a second while "racing" - each datagram with
    /// a sequence number and a send timestamp so the receiver can measure delivery, duplicates,
    /// reordering and one-way delay.
    /// It is NOT the game: the real game's packet contents, rates and timeouts are not measured yet.
    /// Thread-safe.
    /// </summary>
    public sealed class FakeDolphin : IStandInGame
    {
        public const string AttackMarker = "DDOATTK!";
        private const int SearchPortBase = 49152;
        private static readonly byte[] DataMagic = new byte[] { (byte)'F', (byte)'D', (byte)'G', (byte)'D' };

        private sealed class TcpServerConn
        {
            public int Mss;
            public uint ServerIss;
        }

        private readonly object gate = new object();
        private readonly ITransport cable;
        private readonly IPEndPoint appPort;
        private readonly Func<long> nowUs;
        private readonly FakeGameOptions options;
        private readonly byte[] mac;
        private readonly Dictionary<int, FakePeer> peers = new Dictionary<int, FakePeer>();
        private readonly Dictionary<long, TcpServerConn> tcpServer = new Dictionary<long, TcpServerConn>();
        private readonly List<string> osd = new List<string>();
        private readonly List<string> dhcpIssues = new List<string>();
        private readonly Queue<byte[]> frozenInbox = new Queue<byte[]>();
        private readonly byte[] description;

        private FakeGameState state = FakeGameState.Off;
        private bool linkUp;
        private bool deaf;
        private bool frozen;
        private bool killed;
        private bool quiet;
        private byte[] ip;
        private bool selfAssigned;
        private long session;
        private uint dhcpXid;
        private long dhcpStartUs;
        private long dhcpLastUs;
        private bool dhcpRequested;
        private byte[] offeredIp;
        private long boundAtUs = -1;
        private int startupStep;
        private long nextSsdpUs;
        private long multicastSerial;
        private long linkStartUs;
        private long linkTicks;
        private long raceStartUs;
        private long raceTicks;
        private int raceStream;
        private int tcpPortCounter = 50000;
        private byte[] gatewayMac;

        // ---- counters (read through properties) --------------------------------------------------
        private long framesSent;
        private long framesReceived;
        private long framesDroppedNotConnected;
        private long sentDhcp;
        private long sentGatewayArp;
        private long gatewayArpReplies;
        private long sentIgmp;
        private long sentArp;
        private long sentMulticast;
        private long sentSsdpAnswers;
        private long sentTcp;
        private long sentData;
        private long sentInjected;
        private long addressConflicts;
        private long checksumErrors;
        private long unexpectedFrames;
        private long markerFrames;
        private long keepalivesEchoed;
        private long connectedCount;
        private long unknownFromApp;
        private long dhcpOffers;
        private long dhcpAcks;
        private long dhcpNaks;
        private long descriptionCorrupt;
        private long spoofedData;
        private long earlyFrames;
        private int largestMssSeen = -1;
        private int largestTcpDataSeen;
        private int largestFrameReceived;
        private bool sawDisconnected;

        public FakeDolphin(ITransport cable, IPEndPoint appPort, FakeGameOptions options, Func<long> nowUs)
        {
            if (cable == null) throw new ArgumentNullException("cable");
            this.cable = cable;
            this.appPort = appPort;
            this.options = options ?? new FakeGameOptions();
            this.nowUs = nowUs;
            mac = this.options.Mac ?? SlotAddress.Mac(this.options.Slot);
            description = BuildDescription(this.options.Slot, this.options.DescriptionBytes);
            cable.Received += OnCable;
            cable.Start();
        }

        // ---- what scenarios read -------------------------------------------------------------------

        public int Slot { get { return options.Slot; } }
        public FakeGameOptions Options { get { return options; } }
        public FakeGameState State { get { lock (gate) { return state; } } }
        public bool LinkUp { get { lock (gate) { return linkUp; } } }
        public bool HasAddress { get { lock (gate) { return ip != null; } } }
        public bool SelfAssigned { get { lock (gate) { return selfAssigned; } } }
        public byte[] Ip { get { lock (gate) { return ip == null ? null : (byte[])ip.Clone(); } } }
        /// <summary>When the DHCP ACK arrived (microseconds), or -1.</summary>
        public long GotAddressAtUs { get { lock (gate) { return boundAtUs; } } }
        public long EnteredOnlineRaceAtUs { get { lock (gate) { return dhcpStartUs; } } }
        public int RaceStream { get { lock (gate) { return raceStream; } } }
        public long FramesSent { get { lock (gate) { return framesSent; } } }
        public long FramesReceived { get { lock (gate) { return framesReceived; } } }
        public long FramesDroppedNotConnected { get { lock (gate) { return framesDroppedNotConnected; } } }
        public long SentDhcp { get { lock (gate) { return sentDhcp; } } }
        public long SentGatewayArp { get { lock (gate) { return sentGatewayArp; } } }
        public long GatewayArpReplies { get { lock (gate) { return gatewayArpReplies; } } }
        public long SentIgmp { get { lock (gate) { return sentIgmp; } } }
        public long SentArp { get { lock (gate) { return sentArp; } } }
        public long SentMulticast { get { lock (gate) { return sentMulticast; } } }
        public long SentSsdpAnswers { get { lock (gate) { return sentSsdpAnswers; } } }
        public long SentTcp { get { lock (gate) { return sentTcp; } } }
        public long SentData { get { lock (gate) { return sentData; } } }
        public long SentInjected { get { lock (gate) { return sentInjected; } } }
        /// <summary>Somebody else claimed this console's IP address (an ARP with our IP from another adapter).</summary>
        public long AddressConflicts { get { lock (gate) { return addressConflicts; } } }
        /// <summary>Frames that arrived with a wrong IP, UDP or TCP checksum.</summary>
        public long ChecksumErrors { get { lock (gate) { return checksumErrors; } } }
        /// <summary>Frames a well-behaved room must never hand to this console (not for it, or from a non-console address).</summary>
        public long UnexpectedFrames { get { lock (gate) { return unexpectedFrames; } } }
        /// <summary>Frames carrying the attack marker that reached this console.</summary>
        public long MarkerFrames { get { lock (gate) { return markerFrames; } } }
        public long KeepalivesEchoed { get { lock (gate) { return keepalivesEchoed; } } }
        public long ConnectedCount { get { lock (gate) { return connectedCount; } } }
        public long UnknownFromApp { get { lock (gate) { return unknownFromApp; } } }
        public long DhcpOffers { get { lock (gate) { return dhcpOffers; } } }
        public long DhcpAcks { get { lock (gate) { return dhcpAcks; } } }
        public long DhcpNaks { get { lock (gate) { return dhcpNaks; } } }
        public long DescriptionCorrupt { get { lock (gate) { return descriptionCorrupt; } } }
        public long SpoofedData { get { lock (gate) { return spoofedData; } } }
        /// <summary>Frames from other consoles that arrived before this console had its address (ignored, as a real console would).</summary>
        public long EarlyFrames { get { lock (gate) { return earlyFrames; } } }
        /// <summary>Largest MSS option seen in a TCP SYN from a peer, or -1. Must be at most 1200 after the clamp.</summary>
        public int LargestMssSeen { get { lock (gate) { return largestMssSeen; } } }
        public int LargestTcpDataSeen { get { lock (gate) { return largestTcpDataSeen; } } }
        public int LargestFrameReceived { get { lock (gate) { return largestFrameReceived; } } }
        /// <summary>The app sent "disconnected": with a real Dolphin that kills the adapter for the session.</summary>
        public bool SawDisconnected { get { lock (gate) { return sawDisconnected; } } }
        public bool IsFrozen { get { lock (gate) { return frozen; } } }
        /// <summary>While true the console starts nothing by itself (no discovery, no game data) but still answers what arrives. Used to let the network drain before exact counting.</summary>
        public bool Quiet
        {
            get { lock (gate) { return quiet; } }
            set { lock (gate) { quiet = value; } }
        }
        public bool IsKilled { get { lock (gate) { return killed; } } }

        public string[] OsdMessages { get { lock (gate) { return osd.ToArray(); } } }
        public string[] DhcpIssues { get { lock (gate) { return dhcpIssues.ToArray(); } } }

        public FakePeer[] Peers
        {
            get
            {
                lock (gate)
                {
                    List<FakePeer> list = new List<FakePeer>(peers.Values);
                    list.Sort(delegate(FakePeer a, FakePeer b) { return a.Console.CompareTo(b.Console); });
                    return list.ToArray();
                }
            }
        }

        public FakePeer Peer(int console)
        {
            lock (gate)
            {
                FakePeer p;
                return peers.TryGetValue(console, out p) ? p : null;
            }
        }

        public int LinkedPeerCount
        {
            get
            {
                lock (gate)
                {
                    int n = 0;
                    foreach (FakePeer p in peers.Values) if (p.Linked) n++;
                    return n;
                }
            }
        }

        /// <summary>Consoles this one has linked with and has also received game data from.</summary>
        public int TwoWayPeerCount
        {
            get
            {
                lock (gate)
                {
                    int n = 0;
                    foreach (FakePeer p in peers.Values) if (p.Linked && (p.LinkData.Unique > 0 || p.RaceData.Unique > 0)) n++;
                    return n;
                }
            }
        }

        // ---- what scenarios do ------------------------------------------------------------------

        /// <summary>Starts the emulator: one "connect;", never repeated (as Dolphin does).</summary>
        public void Boot()
        {
            lock (gate)
            {
                if (killed || state != FakeGameState.Off) return;
                state = FakeGameState.Booted;
                string text = "connect;dolphin" + FrameKit.MacText(mac) + ";dolphin;" + new string('0', 42);
                SendToApp(Encoding.ASCII.GetBytes(text));
            }
        }

        /// <summary>The player chooses Online Race and confirms: the game asks for its address.</summary>
        public void EnterOnlineRace()
        {
            lock (gate)
            {
                if (killed || state == FakeGameState.Off) return;
                ResetSessionLocked();
                state = FakeGameState.AskingAddress;
                long now = nowUs();
                session = (now ^ ((long)options.Slot << 40) ^ (long)(framesSent * 2654435761L)) & 0x7FFFFFFF;
                dhcpXid = (uint)(0x44440000 + (session & 0xFFFF));
                dhcpStartUs = now;
                dhcpLastUs = now;
                dhcpRequested = false;
                SendDiscoverLocked();
            }
        }

        /// <summary>The player backs out to the title screen: all LAN traffic stops, the address is forgotten.</summary>
        public void LeaveOnlineRace()
        {
            lock (gate)
            {
                if (state == FakeGameState.Off) return;
                ResetSessionLocked();
                state = FakeGameState.Booted;
            }
        }

        /// <summary>Everyone pressed START: game data goes to race rate and a new measured stream begins.</summary>
        public void BeginRace()
        {
            lock (gate)
            {
                if (state != FakeGameState.Searching && state != FakeGameState.Racing) return;
                state = FakeGameState.Racing;
                raceStream++;
                raceStartUs = nowUs();
                raceTicks = 0;
                foreach (FakePeer p in peers.Values)
                {
                    p.RaceSent = 0;
                    p.NextRaceSeq = 1;
                }
            }
        }

        public void EndRace()
        {
            lock (gate)
            {
                if (state != FakeGameState.Racing) return;
                state = FakeGameState.Searching;
                linkStartUs = nowUs();
                linkTicks = 0;
            }
        }

        /// <summary>Emulation stopped by the player: Dolphin says "disconnect;" and goes away.</summary>
        public void PowerOff()
        {
            lock (gate)
            {
                if (state == FakeGameState.Off) return;
                string text = "disconnect;dolphin" + FrameKit.MacText(mac) + ";" + new string('0', 43);
                SendToApp(Encoding.ASCII.GetBytes(text));
                ResetSessionLocked();
                state = FakeGameState.Off;
                linkUp = false;
            }
        }

        /// <summary>The emulator process died: nothing more is sent or heard, no goodbye.</summary>
        public void Kill()
        {
            lock (gate)
            {
                killed = true;
                state = FakeGameState.Off;
            }
        }

        public void Freeze()
        {
            lock (gate) { frozen = true; }
        }

        public void Thaw()
        {
            List<byte[]> pending;
            lock (gate)
            {
                frozen = false;
                pending = new List<byte[]>(frozenInbox);
                frozenInbox.Clear();
                long now = nowUs();
                // a console that was stopped does not send the frames it missed
                raceTicks = (now - raceStartUs) * options.RaceRateHz / 1000000;
                linkTicks = (now - linkStartUs) * options.LinkRateHz / 1000000;
                nextSsdpUs = now;
            }
            for (int i = 0; i < pending.Count; i++) OnCable(pending[i], appPort);
        }

        /// <summary>Puts any frame on the wire as if the game had sent it (attack tests). False if the adapter link is down.</summary>
        public bool Inject(byte[] frame)
        {
            lock (gate)
            {
                if (killed) return false;
                sentInjected++;
                return SendFrameLocked(frame);
            }
        }

        // ---- sending ------------------------------------------------------------------------------

        private void SendToApp(byte[] datagram)
        {
            if (killed || deaf) return;
            cable.Send(datagram, 0, datagram.Length, appPort);
        }

        private bool SendFrameLocked(byte[] frame)
        {
            if (!linkUp)
            {
                framesDroppedNotConnected++;
                return false;
            }
            byte[] d = new byte[4 + frame.Length];
            d[0] = (byte)'e'; d[1] = (byte)';'; d[2] = (byte)'e'; d[3] = (byte)';';
            Buffer.BlockCopy(frame, 0, d, 4, frame.Length);
            framesSent++;
            SendToApp(d);
            return true;
        }

        private void ResetSessionLocked()
        {
            peers.Clear();
            tcpServer.Clear();
            ip = null;
            selfAssigned = false;
            boundAtUs = -1;
            startupStep = 0;
            offeredIp = null;
            gatewayMac = null;
            multicastSerial = 0;
        }

        private void SendDiscoverLocked()
        {
            sentDhcp++;
            SendFrameLocked(FrameKit.DhcpRequest(mac, dhcpXid, 1, null, null, options.DhcpBroadcastFlag));
        }

        private FakePeer GetPeerLocked(byte[] frame, int ipOffset)
        {
            int console = SlotAddress.SlotOfIp(frame, ipOffset);
            if (console < 0 || ip == null || Bytes.Same(frame, ipOffset, ip, 0, 4)) return null;
            FakePeer p;
            if (!peers.TryGetValue(console, out p))
            {
                p = new FakePeer();
                p.Console = console;
                p.Ip = Bytes.Slice(frame, ipOffset, 4);
                peers[console] = p;
            }
            return p;
        }

        private void AskArpLocked(FakePeer p, long now)
        {
            if (p.LastArpAskUs >= 0 && now - p.LastArpAskUs < 300000) return;
            p.LastArpAskUs = now;
            sentArp++;
            SendFrameLocked(FrameKit.Arp(SlotAddress.BroadcastMac(), mac, 1, mac, ip, new byte[6], p.Ip));
        }

        private string SsdpText(string firstLine, long serial, long now)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append(firstLine).Append("\r\n");
            sb.Append("HOST: 239.255.255.250:1900\r\n");
            sb.Append("ST: urn:ddo-rig:device:fake-console:1\r\n");
            sb.Append("USN: uuid:fake-").Append(FrameKit.MacText(mac)).Append("\r\n");
            sb.Append("SERVER: FakeDolphin/1.0 UPnP/1.0 DDO-RIG/1.0\r\n");
            sb.Append("LOCATION: http://").Append(ip[0]).Append('.').Append(ip[1]).Append('.').Append(ip[2]).Append('.').Append(ip[3]).Append(":1900/rootDesc.xml\r\n");
            sb.Append("X-SERIAL: ").Append(serial).Append("\r\n");
            sb.Append("X-TIME: ").Append(now).Append("\r\n");
            sb.Append("X-SESSION: ").Append(session).Append("\r\n\r\n");
            return sb.ToString();
        }

        private void SendMulticastLocked(string firstLine, int srcPort, long now)
        {
            multicastSerial++;
            sentMulticast++;
            byte[] data = FrameKit.Ascii(SsdpText(firstLine, multicastSerial, now));
            SendFrameLocked(FrameKit.UdpFrame(SlotAddress.SsdpMac(), mac, ip, SlotAddress.SsdpIp(), srcPort, Proto.GameDiscoveryPort, data));
        }

        private void SendDataLocked(FakePeer p, bool race, long now)
        {
            int size = Math.Max(24, options.DataBytes);
            byte[] d = new byte[size];
            Buffer.BlockCopy(DataMagic, 0, d, 0, 4);
            Bytes.WriteU32(d, 4, (uint)session);
            d[8] = (byte)options.Slot;
            d[9] = (byte)(race ? 1 : 0);
            Bytes.WriteU16(d, 10, race ? (raceStream & 0xFFFF) : 0);
            long seq = race ? p.NextRaceSeq++ : p.NextLinkSeq++;
            Bytes.WriteU32(d, 12, (uint)seq);
            Bytes.WriteU64(d, 16, (ulong)now);
            for (int i = 24; i < size; i++) d[i] = (byte)(i * 7 + seq);
            if (race) p.RaceSent++;
            else p.LinkSent++;
            sentData++;
            SendFrameLocked(FrameKit.UdpFrame(p.Mac, mac, ip, p.Ip, Proto.GameDataPort, Proto.GameDataPort, d));
        }

        // ---- time -----------------------------------------------------------------------------------

        /// <summary>Call often (every millisecond). Everything the fake does by itself happens here.</summary>
        public void Tick()
        {
            lock (gate)
            {
                if (killed || frozen || quiet || state == FakeGameState.Off || state == FakeGameState.Booted) return;
                long now = nowUs();
                if (state == FakeGameState.AskingAddress)
                {
                    if (now - dhcpStartUs >= (long)options.DhcpGiveUpMs * 1000)
                    {
                        // nobody answered: self-assign a link-local address, as the real game is reported to
                        ip = new byte[] { 169, 254, (byte)(options.Slot + 1), 7 };
                        selfAssigned = true;
                        BecomeBoundLocked(now);
                    }
                    else if (now - dhcpLastUs >= (long)options.DhcpRetryMs * 1000)
                    {
                        dhcpLastUs = now;
                        if (dhcpRequested && offeredIp != null)
                        {
                            sentDhcp++;
                            SendFrameLocked(FrameKit.DhcpRequest(mac, dhcpXid, 3, offeredIp, SlotAddress.GatewayIp(), options.DhcpBroadcastFlag));
                        }
                        else
                        {
                            SendDiscoverLocked();
                        }
                    }
                    return;
                }

                // Searching or Racing: the console has an address
                if (startupStep < 5)
                {
                    long since = now - boundAtUs;
                    if (startupStep == 0 || (startupStep == 1 && since >= 200000))
                    {
                        startupStep++;
                        sentArp++;
                        SendFrameLocked(FrameKit.Arp(SlotAddress.BroadcastMac(), mac, 1, mac, new byte[4], new byte[6], ip));
                    }
                    else if (startupStep == 2 && since >= 400000)
                    {
                        startupStep++;
                        sentArp++;
                        SendFrameLocked(FrameKit.Arp(SlotAddress.BroadcastMac(), mac, 1, mac, ip, new byte[6], ip));
                    }
                    else if (startupStep == 3 && since >= 420000)
                    {
                        startupStep++;
                        sentGatewayArp++;
                        SendFrameLocked(FrameKit.Arp(SlotAddress.BroadcastMac(), mac, 1, mac, ip, new byte[6], SlotAddress.GatewayIp()));
                    }
                    else if (startupStep == 4 && since >= 440000)
                    {
                        startupStep++;
                        sentIgmp++;
                        SendFrameLocked(FrameKit.IgmpReport(mac, ip));
                        nextSsdpUs = now + 60000;
                        linkStartUs = now;
                        linkTicks = 0;
                    }
                    return;
                }

                if (state == FakeGameState.Searching && now >= nextSsdpUs)
                {
                    nextSsdpUs = now + (long)options.SsdpIntervalMs * 1000;
                    SendMulticastLocked("NOTIFY * HTTP/1.1", Proto.GameDiscoveryPort, now);
                    SendMulticastLocked("M-SEARCH * HTTP/1.1", SearchPortBase + options.Slot, now);
                }

                foreach (FakePeer p in new List<FakePeer>(peers.Values))
                {
                    if (!p.Heard || p.Linked) continue;
                    if (p.Mac == null)
                    {
                        AskArpLocked(p, now);
                        continue;
                    }
                    if (!options.FetchDescription || p.DescriptionDone)
                    {
                        p.LinkedAtUs = now;
                        continue;
                    }
                    if (p.TcpStartedUs < 0 || now - p.TcpStartedUs >= 1000000) StartFetchLocked(p, now);
                }

                if (state == FakeGameState.Racing)
                {
                    long due = (now - raceStartUs) * options.RaceRateHz / 1000000;
                    if (due - raceTicks > options.RaceRateHz / 4) raceTicks = due - 1; // woke up late: do not send a burst
                    while (raceTicks < due)
                    {
                        raceTicks++;
                        foreach (FakePeer p in peers.Values) if (p.Linked) SendDataLocked(p, true, now);
                    }
                }
                else
                {
                    long due = (now - linkStartUs) * options.LinkRateHz / 1000000;
                    if (due - linkTicks > 2) linkTicks = due - 1;
                    while (linkTicks < due)
                    {
                        linkTicks++;
                        foreach (FakePeer p in peers.Values) if (p.Linked) SendDataLocked(p, false, now);
                    }
                }
            }
        }

        private void BecomeBoundLocked(long now)
        {
            boundAtUs = now;
            startupStep = 0;
            state = FakeGameState.Searching;
        }

        // ---- receiving -------------------------------------------------------------------------------

        private static bool StartsWith(byte[] d, string text)
        {
            if (d.Length < text.Length) return false;
            for (int i = 0; i < text.Length; i++) if (d[i] != (byte)text[i]) return false;
            return true;
        }

        private void OnCable(byte[] d, IPEndPoint from)
        {
            if (d == null) return;
            lock (gate)
            {
                if (killed || deaf) return;
                if (frozen)
                {
                    if (frozenInbox.Count < 512) frozenInbox.Enqueue(d);
                    return;
                }
                // Dolphin only looks at bytes 2 and 3 to recognise a frame
                if (d.Length >= 4 && d[2] == (byte)'e' && d[3] == (byte)';')
                {
                    if (d.Length - 4 < 0x800) OnFrameLocked(Bytes.Slice(d, 4, d.Length - 4));
                }
                else if (StartsWith(d, "connected"))
                {
                    linkUp = true;
                    connectedCount++;
                    SendToApp(Encoding.ASCII.GetBytes("setting;chat;true;"));
                }
                else if (StartsWith(d, "disconnected"))
                {
                    // a real Dolphin unbinds its socket here and the adapter is dead for the session
                    sawDisconnected = true;
                    linkUp = false;
                    deaf = true;
                }
                else if (StartsWith(d, "keepalive"))
                {
                    keepalivesEchoed++;
                    SendToApp(Bytes.Slice(d, 0, Math.Min(10, d.Length)));
                }
                else if (StartsWith(d, "message"))
                {
                    if (osd.Count < 200) osd.Add(Encoding.ASCII.GetString(d, Math.Min(8, d.Length), Math.Max(0, d.Length - 8)));
                }
                else if (StartsWith(d, "chat"))
                {
                    if (osd.Count < 200) osd.Add(Encoding.ASCII.GetString(d, Math.Min(5, d.Length), Math.Max(0, d.Length - 5)));
                }
                else
                {
                    unknownFromApp++;
                }
            }
        }

        private static bool ContainsMarker(byte[] f)
        {
            int n = AttackMarker.Length;
            for (int i = 14; i + n <= f.Length; i++)
            {
                int k = 0;
                while (k < n && f[i + k] == (byte)AttackMarker[k]) k++;
                if (k == n) return true;
            }
            return false;
        }

        private void OnFrameLocked(byte[] f)
        {
            framesReceived++;
            if (f.Length > largestFrameReceived) largestFrameReceived = f.Length;
            if (ContainsMarker(f)) markerFrames++;
            if (f.Length < 14)
            {
                unexpectedFrames++;
                return;
            }
            bool forMe = Bytes.Same(f, 0, mac, 0, 6) || SlotAddress.IsBroadcastMac(f, 0) || SlotAddress.IsSsdpMac(f, 0);
            bool fromGateway = SlotAddress.IsGatewayMac(f, 6);
            int fromSlot = SlotAddress.SlotOfMac(f, 6);
            if (!forMe || (!fromGateway && (fromSlot < 0 || Bytes.Same(f, 6, mac, 0, 6))))
            {
                unexpectedFrames++;
                return;
            }
            FrameView v = FrameView.Parse(f);
            long now = nowUs();
            if (v.IsArp)
            {
                OnArpLocked(f, v, fromGateway, now);
                return;
            }
            if (!v.IsIpv4)
            {
                unexpectedFrames++;
                return;
            }
            if (!v.IpHeaderChecksumOk || ((v.IsUdp || v.IsTcp) && !v.L4ChecksumOk))
            {
                checksumErrors++;
                return;
            }
            if (v.IsUdp && v.SrcPort == 67 && v.DstPort == 68)
            {
                if (fromGateway) OnDhcpLocked(f, v, now);
                else unexpectedFrames++;
                return;
            }
            if (fromGateway)
            {
                unexpectedFrames++;
                return;
            }
            if (ip == null)
            {
                // other consoles are already talking and this one has no address yet: a real console ignores it
                earlyFrames++;
                return;
            }
            if (v.IsUdp && v.DstPort == Proto.GameDiscoveryPort && v.DstIpIs(SlotAddress.SsdpIp()))
            {
                OnDiscoveryLocked(f, v, now);
            }
            else if (v.IsUdp && v.DstPort == SearchPortBase + options.Slot && v.SrcPort == Proto.GameDiscoveryPort && v.DstIpIs(ip))
            {
                FakePeer p = GetPeerLocked(f, v.SrcIpOffset);
                if (p != null) p.Heard = true;
            }
            else if (v.IsUdp && v.DstPort == Proto.GameDataPort && v.DstIpIs(ip))
            {
                OnDataLocked(f, v, now);
            }
            else if (v.IsTcp && v.DstIpIs(ip))
            {
                OnTcpLocked(f, v, now);
            }
            else
            {
                unexpectedFrames++;
            }
        }

        private void OnArpLocked(byte[] f, FrameView v, bool fromGateway, long now)
        {
            bool senderZero = f[28] == 0 && f[29] == 0 && f[30] == 0 && f[31] == 0;
            if (ip != null && !senderZero && Bytes.Same(f, 28, ip, 0, 4) && !Bytes.Same(f, 22, mac, 0, 6))
            {
                addressConflicts++;
                return;
            }
            if (fromGateway)
            {
                if (v.ArpOperation == 2 && SlotAddress.IsGatewayIp(f, 28))
                {
                    gatewayArpReplies++;
                    gatewayMac = Bytes.Slice(f, 22, 6);
                }
                else
                {
                    unexpectedFrames++;
                }
                return;
            }
            if (ip == null) return;
            if (!senderZero)
            {
                FakePeer p = GetPeerLocked(f, 28);
                if (p != null && SlotAddress.SlotOfMac(f, 22) == p.Console) p.Mac = Bytes.Slice(f, 22, 6);
            }
            if (v.ArpOperation == 1 && Bytes.Same(f, 38, ip, 0, 4))
            {
                if (senderZero)
                {
                    // somebody is probing for OUR address: defend it
                    sentArp++;
                    SendFrameLocked(FrameKit.Arp(SlotAddress.BroadcastMac(), mac, 2, mac, ip, Bytes.Slice(f, 22, 6), new byte[4]));
                }
                else
                {
                    sentArp++;
                    SendFrameLocked(FrameKit.Arp(Bytes.Slice(f, 22, 6), mac, 2, mac, ip, Bytes.Slice(f, 22, 6), Bytes.Slice(f, 28, 4)));
                }
            }
        }

        private void NoteDhcpIssue(string what)
        {
            if (dhcpIssues.Count < 16 && !dhcpIssues.Contains(what)) dhcpIssues.Add(what);
        }

        private void OnDhcpLocked(byte[] f, FrameView v, long now)
        {
            int b = v.UdpDataOffset;
            if (v.UdpDataLength < 244 || f[b] != 2)
            {
                NoteDhcpIssue("reply is not a BOOTP reply of at least 244 bytes");
                return;
            }
            if (v.UdpDataLength < 300) NoteDhcpIssue("BOOTP part is shorter than 300 bytes");
            if (Bytes.ReadU32(f, b + 4) != dhcpXid) return;
            if (!Bytes.Same(f, b + 28, mac, 0, 6)) NoteDhcpIssue("chaddr is not this console's address");
            if (!v.SrcIpIs(SlotAddress.GatewayIp())) NoteDhcpIssue("source IP is not 10.77.0.1");
            int type = -1;
            bool maskOk = false, routerOk = false, serverOk = false, leaseOk = false;
            int o = b + 240;
            int end = b + v.UdpDataLength;
            while (o < end)
            {
                int c = f[o];
                if (c == 255) break;
                if (c == 0) { o++; continue; }
                if (o + 1 >= end) break;
                int len = f[o + 1];
                if (o + 2 + len > end) break;
                if (c == 53 && len == 1) type = f[o + 2];
                else if (c == 1 && len == 4) maskOk = Bytes.Same(f, o + 2, SlotAddress.SubnetMask(), 0, 4);
                else if (c == 3 && len == 4) routerOk = SlotAddress.IsGatewayIp(f, o + 2);
                else if (c == 54 && len == 4) serverOk = SlotAddress.IsGatewayIp(f, o + 2);
                else if (c == 51 && len == 4) leaseOk = Bytes.ReadU32(f, o + 2) >= 3600;
                o += 2 + len;
            }
            if (state != FakeGameState.AskingAddress) return;
            if (type == 6)
            {
                dhcpNaks++;
                dhcpRequested = false;
                offeredIp = null;
                return;
            }
            if (type != 2 && type != 5) return;
            if (!maskOk) NoteDhcpIssue("subnet mask option missing or not 255.255.0.0");
            if (!routerOk) NoteDhcpIssue("router option missing or not 10.77.0.1");
            if (!serverOk) NoteDhcpIssue("server identifier missing or not 10.77.0.1");
            if (!leaseOk) NoteDhcpIssue("lease time missing or under an hour");
            byte[] yours = Bytes.Slice(f, b + 16, 4);
            if (mac[3] == 0x77 && mac[4] == 0x01 && SlotAddress.SlotOfMac(mac, 0) >= 0 && SlotAddress.SlotOfIp(yours, 0) != SlotAddress.SlotOfMac(mac, 0))
            {
                NoteDhcpIssue("offered address is not this seat's address");
            }
            if (type == 2)
            {
                dhcpOffers++;
                if (dhcpRequested) return;
                dhcpRequested = true;
                offeredIp = yours;
                dhcpLastUs = now;
                sentDhcp++;
                SendFrameLocked(FrameKit.DhcpRequest(mac, dhcpXid, 3, yours, SlotAddress.GatewayIp(), options.DhcpBroadcastFlag));
            }
            else
            {
                dhcpAcks++;
                ip = yours;
                BecomeBoundLocked(now);
            }
        }

        private static long HeaderNumber(byte[] f, int offset, int length, string name)
        {
            // finds "name: digits" inside the ASCII text
            int n = name.Length;
            for (int i = offset; i + n < offset + length; i++)
            {
                int k = 0;
                while (k < n && f[i + k] == (byte)name[k]) k++;
                if (k != n) continue;
                long value = 0;
                int j = i + n;
                bool any = false;
                while (j < offset + length && f[j] >= (byte)'0' && f[j] <= (byte)'9')
                {
                    value = value * 10 + (f[j] - (byte)'0');
                    j++;
                    any = true;
                }
                return any ? value : -1;
            }
            return -1;
        }

        private void OnDiscoveryLocked(byte[] f, FrameView v, long now)
        {
            FakePeer p = GetPeerLocked(f, v.SrcIpOffset);
            if (p == null)
            {
                unexpectedFrames++;
                return;
            }
            long remoteSession = HeaderNumber(f, v.UdpDataOffset, v.UdpDataLength, "X-SESSION: ");
            long serial = HeaderNumber(f, v.UdpDataOffset, v.UdpDataLength, "X-SERIAL: ");
            long sentUs = HeaderNumber(f, v.UdpDataOffset, v.UdpDataLength, "X-TIME: ");
            NoteSessionLocked(p, remoteSession);
            p.Heard = true;
            if (serial > 0) p.Discovery.OnArrival(serial, sentUs, now);
            bool search = v.UdpDataLength > 8 && f[v.UdpDataOffset] == (byte)'M';
            if (!search) return;
            if (p.Mac == null)
            {
                AskArpLocked(p, now);
                return;
            }
            sentSsdpAnswers++;
            byte[] data = FrameKit.Ascii(SsdpText("HTTP/1.1 200 OK", 0, now));
            SendFrameLocked(FrameKit.UdpFrame(p.Mac, mac, ip, p.Ip, Proto.GameDiscoveryPort, v.SrcPort, data));
        }

        private static void NoteSessionLocked(FakePeer p, long remoteSession)
        {
            if (remoteSession < 0 || p.SessionSeen == remoteSession) return;
            // the other console re-entered Online Race: everything measured about it starts again
            p.SessionSeen = remoteSession;
            p.Discovery = new StreamMeter();
            p.LinkData = new StreamMeter();
            p.RaceData = new StreamMeter();
            p.RaceStreamSeen = -1;
        }

        private void OnDataLocked(byte[] f, FrameView v, long now)
        {
            int o = v.UdpDataOffset;
            if (v.UdpDataLength < 24 || !Bytes.Same(f, o, DataMagic, 0, 4))
            {
                unexpectedFrames++;
                return;
            }
            FakePeer p = GetPeerLocked(f, v.SrcIpOffset);
            if (p == null || f[o + 8] != p.Console)
            {
                spoofedData++;
                return;
            }
            NoteSessionLocked(p, Bytes.ReadU32(f, o + 4));
            long seq = Bytes.ReadU32(f, o + 12);
            long sentUs = (long)Bytes.ReadU64(f, o + 16);
            if (f[o + 9] == 1)
            {
                int stream = Bytes.ReadU16(f, o + 10);
                if (stream != p.RaceStreamSeen)
                {
                    p.RaceStreamSeen = stream;
                    p.RaceData = new StreamMeter();
                }
                p.RaceData.OnArrival(seq, sentUs, now);
            }
            else
            {
                p.LinkData.OnArrival(seq, sentUs, now);
            }
        }

        // ---- the description fetch: a deliberately tiny TCP ------------------------------------------

        private static byte[] BuildDescription(int console, int length)
        {
            byte[] d = new byte[Math.Max(64, length)];
            byte[] head = FrameKit.Ascii("HTTP/1.1 200 OK\r\nCONTENT-TYPE: text/xml\r\n\r\n<root console=\"" + console + "\">");
            Buffer.BlockCopy(head, 0, d, 0, Math.Min(head.Length, d.Length));
            for (int i = head.Length; i < d.Length; i++) d[i] = (byte)('a' + ((i * 31 + console * 7) % 26));
            return d;
        }

        private void StartFetchLocked(FakePeer p, long now)
        {
            p.TcpStartedUs = now;
            p.TcpPort = ++tcpPortCounter;
            if (tcpPortCounter > 60000) tcpPortCounter = 50000;
            p.TcpIss = (uint)(1000 + tcpPortCounter * 7919);
            p.TcpSynAcked = false;
            p.DescHave = null;
            p.DescBytes = null;
            p.DescTotal = -1;
            sentTcp++;
            SendFrameLocked(FrameKit.TcpFrame(p.Mac, mac, ip, p.Ip, p.TcpPort, Proto.GameDiscoveryPort, p.TcpIss, 0, FrameKit.TcpSyn, FrameKit.MssOption(1460), null));
        }

        private void OnTcpLocked(byte[] f, FrameView v, long now)
        {
            FakePeer p = GetPeerLocked(f, v.SrcIpOffset);
            if (p == null)
            {
                unexpectedFrames++;
                return;
            }
            if (p.Mac == null) p.Mac = Bytes.Slice(f, 6, 6);
            if ((v.TcpFlags & FrameKit.TcpSyn) != 0 && v.TcpMss > largestMssSeen) largestMssSeen = v.TcpMss;
            if (v.TcpDataLength > largestTcpDataSeen) largestTcpDataSeen = v.TcpDataLength;

            if (v.DstPort == Proto.GameDiscoveryPort)
            {
                // we are the server
                long key = (long)p.Console * 65536L + (long)v.SrcPort;
                if ((v.TcpFlags & FrameKit.TcpSyn) != 0 && (v.TcpFlags & FrameKit.TcpAck) == 0)
                {
                    TcpServerConn c = new TcpServerConn();
                    c.Mss = Math.Min(1460, v.TcpMss > 0 ? v.TcpMss : 536);
                    c.ServerIss = (uint)(500000 + v.SrcPort * 13 + options.Slot);
                    tcpServer[key] = c;
                    if (tcpServer.Count > 256) tcpServer.Clear();
                    sentTcp++;
                    SendFrameLocked(FrameKit.TcpFrame(p.Mac, mac, ip, p.Ip, Proto.GameDiscoveryPort, v.SrcPort, c.ServerIss, v.TcpSeq + 1,
                        FrameKit.TcpSyn | FrameKit.TcpAck, FrameKit.MssOption(1460), null));
                    return;
                }
                TcpServerConn conn;
                if (v.TcpDataLength >= 4 && f[v.TcpDataOffset] == (byte)'G' && tcpServer.TryGetValue(key, out conn))
                {
                    uint ack = v.TcpSeq + (uint)v.TcpDataLength;
                    int offset = 0;
                    while (offset < description.Length)
                    {
                        int take = Math.Min(conn.Mss, description.Length - offset);
                        bool last = offset + take >= description.Length;
                        sentTcp++;
                        SendFrameLocked(FrameKit.TcpFrame(p.Mac, mac, ip, p.Ip, Proto.GameDiscoveryPort, v.SrcPort,
                            conn.ServerIss + 1 + (uint)offset, ack, FrameKit.TcpAck | FrameKit.TcpPsh | (last ? FrameKit.TcpFin : 0),
                            null, Bytes.Slice(description, offset, take)));
                        offset += take;
                    }
                }
                return;
            }

            // we are the client
            if (v.DstPort != p.TcpPort || v.SrcPort != Proto.GameDiscoveryPort || p.DescriptionDone) return;
            if ((v.TcpFlags & FrameKit.TcpSyn) != 0 && (v.TcpFlags & FrameKit.TcpAck) != 0)
            {
                if (v.TcpAck != p.TcpIss + 1 || p.TcpSynAcked) return;
                p.TcpSynAcked = true;
                p.TcpServerIss = v.TcpSeq;
                sentTcp++;
                SendFrameLocked(FrameKit.TcpFrame(p.Mac, mac, ip, p.Ip, p.TcpPort, Proto.GameDiscoveryPort, p.TcpIss + 1, v.TcpSeq + 1,
                    FrameKit.TcpAck | FrameKit.TcpPsh, null, FrameKit.Ascii("GET /rootDesc.xml HTTP/1.1\r\nHOST: fake\r\n\r\n")));
                return;
            }
            if (!p.TcpSynAcked || v.TcpDataLength == 0) return;
            long at = (long)(v.TcpSeq - (p.TcpServerIss + 1));
            if (at < 0 || at + v.TcpDataLength > 65536) return;
            if (p.DescHave == null)
            {
                p.DescHave = new bool[65536];
                p.DescBytes = new byte[65536];
            }
            Buffer.BlockCopy(f, v.TcpDataOffset, p.DescBytes, (int)at, v.TcpDataLength);
            for (int i = 0; i < v.TcpDataLength; i++) p.DescHave[at + i] = true;
            if ((v.TcpFlags & FrameKit.TcpFin) != 0) p.DescTotal = (int)at + v.TcpDataLength;
            if (p.DescTotal < 0) return;
            for (int i = 0; i < p.DescTotal; i++) if (!p.DescHave[i]) return;
            byte[] expected = BuildDescription(p.Console, options.DescriptionBytes);
            if (p.DescTotal != expected.Length || !Bytes.Same(p.DescBytes, 0, expected, 0, expected.Length)) descriptionCorrupt++;
            p.DescriptionDone = true;
            p.DescHave = null;
            p.DescBytes = null;
            sentTcp++;
            SendFrameLocked(FrameKit.TcpFrame(p.Mac, mac, ip, p.Ip, p.TcpPort, Proto.GameDiscoveryPort, p.TcpIss + 1 + 44, p.TcpServerIss + 1 + (uint)p.DescTotal + 1,
                FrameKit.TcpAck | FrameKit.TcpFin, null, null));
        }

        public void Dispose()
        {
            lock (gate) { killed = true; }
            cable.Received -= OnCable;
            cable.Dispose();
        }
    }
}
