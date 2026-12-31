using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.NetOverlay
{
    // Rooms on the home network (CONTRACTS.md 6.5) and the connection test (6.6).
    public sealed partial class OverlayNode
    {
        private const int LanAnswersPerSecond = 5;
        private const int MaxAnnouncementBytes = 1200;
        /// <summary>How often an open room reminds a router that has not opened the port. The most forgetful ones drop a silent port after 30 s.</summary>
        private const int KeepOpenMs = 20000;

        // ---- home-network search ----
        private byte[] lanAnnouncementBytes;
        private bool lanSearching;
        private byte[] lanSearchNonce;
        private long lanSearchUntilMs;
        private readonly HashSet<ulong> lanSeen = new HashSet<ulong>();
        private long lanBucketStartMs = long.MinValue / 2;
        private int lanAnswersInBucket;

        // ---- connection test ----
        private sealed class ConnectionTest
        {
            public readonly object Sync = new object();
            public int LocalPort;
            public IStun Stun;
            public bool StunBegun;
            public bool ResolveDone;
            public IPEndPoint[] Servers;
            public bool MapDone;
            public PortMapResult Map;
            public bool Abandoned;
        }

        private ConnectionTest test;
        private IStun activeStun;
        private ConnectionReport lastReport;
        private int mappedPort;
        /// <summary>The server to ask again while a room is open, so that the router keeps the port; null: no need, or no use.</summary>
        private IPEndPoint keepOpenServer;
        private long nextKeepOpenMs;

        // =====================================================================================
        //  rooms on the home network
        // =====================================================================================

        public void SetLanAnnouncement(string jsonOrNull)
        {
            lock (gate)
            {
                if (jsonOrNull == null)
                {
                    lanAnnouncementBytes = null;
                    return;
                }
                byte[] bytes = Encoding.UTF8.GetBytes(jsonOrNull);
                if (bytes.Length > MaxAnnouncementBytes)
                {
                    log.App("overlay", "The home-network announcement is too long and was not set.");
                    return;
                }
                lanAnnouncementBytes = bytes;
            }
        }

        public void BeginLanSearch()
        {
            lock (gate)
            {
                if (transport == null) return;
                long now = clock.NowMs;
                lanSearchNonce = RandomBytes(8);
                lanSearching = true;
                lanSearchUntilMs = now + Proto.LanSearchMs;
                lanSeen.Clear();
                byte[] query = new byte[14];
                Encoding.ASCII.GetBytes(Wire.MagicLanQuery, 0, 4, query, 0);
                Bytes.WriteU16(query, 4, Proto.ProtocolVersion);
                Buffer.BlockCopy(lanSearchNonce, 0, query, 6, 8);
                IPAddress[] targets;
                try { targets = env.GetBroadcastAddresses() ?? new IPAddress[0]; }
                catch (Exception) { targets = new IPAddress[0]; }
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] == null) continue;
                    for (int port = Proto.OverlayPortFirst; port < Proto.OverlayPortFirst + Proto.OverlayPortCount; port++)
                    {
                        SendRaw(query, new IPEndPoint(targets[i], port));
                    }
                }
            }
        }

        // gate held
        private void TickLan(long now)
        {
            if (lanSearching && now >= lanSearchUntilMs) lanSearching = false;
        }

        // gate held
        private void OnLanQuery(byte[] d, IPEndPoint from)
        {
            if (d.Length != 14 || Bytes.ReadU16(d, 4) != Proto.ProtocolVersion)
            {
                strayHandshakes++;
                return;
            }
            if (lanSearching && Bytes.Same(d, 6, lanSearchNonce, 0, 8)) return;      // my own question coming back
            if (!isHost || lanAnnouncementBytes == null) return;
            if (from == null || !NetText.IsPrivate(from.Address))
            {
                // CONTRACTS.md 6.5: the answer holds the room bits and the host's name, so it is only
                // ever given to a home-network (or this-PC) address. A stranger gets silence.
                counters.HellosIgnored++;
                return;
            }
            long now = clock.NowMs;
            if (now - lanBucketStartMs >= 1000)
            {
                lanBucketStartMs = now;
                lanAnswersInBucket = 0;
            }
            if (lanAnswersInBucket >= LanAnswersPerSecond) return;
            lanAnswersInBucket++;
            byte[] json = lanAnnouncementBytes;
            byte[] answer = new byte[16 + json.Length];
            Encoding.ASCII.GetBytes(Wire.MagicLanAnswer, 0, 4, answer, 0);
            Bytes.WriteU16(answer, 4, Proto.ProtocolVersion);
            Buffer.BlockCopy(d, 6, answer, 6, 8);
            Bytes.WriteU16(answer, 14, json.Length);
            Buffer.BlockCopy(json, 0, answer, 16, json.Length);
            SendRaw(answer, from);
        }

        // gate held
        private void OnLanAnswer(byte[] d, IPEndPoint from)
        {
            if (!lanSearching || d.Length < 16 || Bytes.ReadU16(d, 4) != Proto.ProtocolVersion
                || !Bytes.Same(d, 6, lanSearchNonce, 0, 8) || clock.NowMs >= lanSearchUntilMs)
            {
                strayHandshakes++;
                return;
            }
            int length = Bytes.ReadU16(d, 14);
            if (16 + length != d.Length || length > MaxAnnouncementBytes)
            {
                strayHandshakes++;
                return;
            }
            if (!lanSeen.Add(EpKey(from))) return;
            LanRoom room = new LanRoom();
            room.From = from;
            room.Json = Encoding.UTF8.GetString(d, 16, length);
            Post(delegate
            {
                Action<LanRoom> handler = LanRoomFound;
                if (handler != null) handler(room);
            });
        }

        // =====================================================================================
        //  connection test
        // =====================================================================================

        public ConnectionReport LastConnectionReport { get { lock (gate) { return lastReport; } } }

        public void BeginConnectionTest()
        {
            ConnectionTest t;
            lock (gate)
            {
                if (transport == null || test != null) return;      // one at a time
                t = new ConnectionTest();
                t.LocalPort = localEndPoint.Port;
                try { t.Stun = env.CreateStun(); }
                catch (Exception) { t.Stun = null; }
                test = t;
                activeStun = t.Stun;
                log.App("overlay", "Connection test started.");
            }
            Thread worker = new Thread(delegate() { ConnectionTestWorker(t); });
            worker.IsBackground = true;
            worker.Name = "ddo-connection-test";
            worker.Start();
        }

        // Worker thread: only the two jobs that may block (name lookup, router).
        private void ConnectionTestWorker(ConnectionTest t)
        {
            IPEndPoint[] servers;
            try { servers = env.ResolveStunServers() ?? new IPEndPoint[0]; }
            catch (Exception) { servers = new IPEndPoint[0]; }
            lock (t.Sync)
            {
                t.Servers = servers;
                t.ResolveDone = true;
            }

            PortMapResult map = null;
            IPortMapper mapper = null;
            try { mapper = env.PortMapper; }
            catch (Exception) { }
            bool abandoned;
            lock (t.Sync) { abandoned = t.Abandoned; }
            if (mapper != null && !abandoned)
            {
                try { map = mapper.TryMapUdp(t.LocalPort, t.LocalPort, Proto.UpnpDescription, Proto.UpnpTimeoutMs); }
                catch (Exception) { map = null; }
            }
            bool undo;
            lock (t.Sync)
            {
                t.Map = map;
                t.MapDone = true;
                undo = t.Abandoned && map != null && map.Mapped;
            }
            if (undo)
            {
                // The overlay was closed while the router was being asked: take the mapping back.
                try { mapper.Unmap(map.ExternalPort); }
                catch (Exception) { }
            }
        }

        // gate held
        private void AbandonConnectionTest()
        {
            ConnectionTest t = test;
            if (t == null) return;
            lock (t.Sync) { t.Abandoned = true; }
            test = null;
        }

        // gate held
        private void TickConnectionTest(long now)
        {
            ConnectionTest t = test;
            if (t == null) return;
            if (transport == null)
            {
                AbandonConnectionTest();
                return;
            }
            bool resolveDone;
            bool mapDone;
            IPEndPoint[] servers;
            PortMapResult map;
            lock (t.Sync)
            {
                resolveDone = t.ResolveDone;
                mapDone = t.MapDone;
                servers = t.Servers;
                map = t.Map;
            }
            if (resolveDone && !t.StunBegun)
            {
                t.StunBegun = true;
                if (t.Stun != null)
                {
                    try { t.Stun.Begin(transport, servers ?? new IPEndPoint[0]); }
                    catch (Exception) { t.Stun = null; }
                }
            }
            if (!t.StunBegun) return;
            StunResult result = null;
            if (t.Stun != null)
            {
                try
                {
                    t.Stun.Tick();
                    result = t.Stun.Result;
                }
                catch (Exception)
                {
                    t.Stun = null;
                }
            }
            bool stunDone = t.Stun == null || (result != null && result.State == StunState.Done);
            if (!stunDone || !mapDone) return;

            test = null;
            if (map != null && map.Mapped) mappedPort = map.ExternalPort;
            IPAddress[] lan;
            try { lan = env.GetLanAddresses() ?? new IPAddress[0]; }
            catch (Exception) { lan = new IPAddress[0]; }
            ConnectionReport report = ConnectionAdvice.Build(result, map, lan, t.LocalPort);
            lastReport = report;
            keepOpenServer = report.CanHost == HostAbility.Unlikely && report.Nat != NatKind.Difficult ? FirstThatAnswered(servers, result) : null;
            nextKeepOpenMs = now + KeepOpenMs;
            log.App("overlay", "Connection test finished: " + report.Headline);
            Post(delegate
            {
                Action<ConnectionReport> handler = ConnectionTestCompleted;
                if (handler != null) handler(report);
            });
        }

        private static IPEndPoint FirstThatAnswered(IPEndPoint[] servers, StunResult result)
        {
            if (servers == null || result == null || result.Mapped == null) return null;
            for (int i = 0; i < servers.Length && i < result.Mapped.Length; i++)
            {
                if (result.Mapped[i] != null) return servers[i];
            }
            return null;
        }

        /// <summary>
        /// gate held; once a second. A room code names the port that the router gave this PC during the connection
        /// test. An empty room sends nothing, so the router would soon forget that port, and with it the way in that
        /// some routers leave open. One small question to a test server every 20 s prevents that. Nobody waits for the
        /// answer; HandleDatagram takes it in.
        /// </summary>
        private void TickKeepOpen(long now)
        {
            if (!isHost || keepOpenServer == null || activeStun == null || test != null || now < nextKeepOpenMs) return;
            nextKeepOpenMs = now + KeepOpenMs;
            try { activeStun.Begin(transport, new IPEndPoint[] { keepOpenServer }); }
            catch (Exception) { keepOpenServer = null; }
        }

        public void ReleasePortMapping()
        {
            lock (gate)
            {
                StartUnmapLocked();
            }
        }

        // gate held. Returns the worker thread, or null if nothing was mapped.
        private Thread StartUnmapLocked()
        {
            if (mappedPort <= 0) return null;
            int port = mappedPort;
            mappedPort = 0;
            IPortMapper mapper = null;
            try { mapper = env.PortMapper; }
            catch (Exception) { }
            if (mapper == null) return null;
            Thread worker = new Thread(delegate()
            {
                try { mapper.Unmap(port); }
                catch (Exception) { }
            });
            worker.IsBackground = true;
            worker.Name = "ddo-upnp-release";
            worker.Start();
            log.App("overlay", "Asked the router to close the port again.");
            return worker;
        }
    }

    /// <summary>Turns the raw findings of the connection test into the report the window shows (CONTRACTS.md 6.6). No addresses in any text.</summary>
    public static class ConnectionAdvice
    {
        // The two headlines with a port in them name the one that is really in use (another one only if 47820 was taken).
        public const string HeadlineYes = "Good. Friends should be able to connect to you.";
        public const string HeadlineClosed = "Your router did not open the port. Forward UDP port 47820 to this PC, or let a friend host.";
        public const string HeadlineUnlikely = "Your router makes hosting difficult. Let a friend host, or forward UDP port 47820 to this PC.";
        public const string HeadlineHomeOnly = "You can't host over the internet from this connection. You can still join a friend's room, or host on your home network.";

        public static ConnectionReport Build(StunResult stun, PortMapResult map, IPAddress[] lanAddresses, int localPort)
        {
            ConnectionReport r = new ConnectionReport();
            List<string> details = new List<string>();
            r.LocalPort = localPort;
            if (lanAddresses == null) lanAddresses = new IPAddress[0];
            List<IPEndPoint> lanEndPoints = new List<IPEndPoint>();
            for (int i = 0; i < lanAddresses.Length && lanEndPoints.Count < 4; i++)
            {
                if (lanAddresses[i] != null) lanEndPoints.Add(new IPEndPoint(lanAddresses[i], localPort));
            }
            r.LanEndPoints = lanEndPoints.ToArray();

            // ---- what the two servers saw ----
            IPEndPoint first = null;
            IPEndPoint second = null;
            int asked = 0;
            if (stun != null && stun.Mapped != null)
            {
                asked = stun.Mapped.Length;
                for (int i = 0; i < stun.Mapped.Length; i++)
                {
                    if (stun.Mapped[i] == null) continue;
                    if (first == null) first = stun.Mapped[i];
                    else if (second == null) second = stun.Mapped[i];
                }
            }
            NatKind measured;
            if (first == null)
            {
                measured = NatKind.NoAnswer;
                details.Add(asked == 0
                    ? "The test servers could not be looked up. Check your internet connection."
                    : "No test server answered. Check your internet connection and firewall.");
            }
            else if (second == null)
            {
                measured = NatKind.Unknown;
                details.Add("Only one test server answered, so the router type could not be checked.");
            }
            else if (first.Port == second.Port && first.Address.Equals(second.Address))
            {
                measured = NatKind.Easy;
                details.Add("Both test servers saw this PC the same way. That is the easy kind of router for joining rooms; for hosting, its port must be open.");
            }
            else
            {
                measured = NatKind.Difficult;
                details.Add("Each test server saw this PC on a different port. That kind of router makes direct connections hard.");
            }

            bool open = false;
            if (first != null)
            {
                for (int i = 0; i < lanAddresses.Length; i++)
                {
                    if (lanAddresses[i] != null && lanAddresses[i].Equals(first.Address)) open = true;
                }
            }

            // ---- the router's port mapping ----
            bool mapped = map != null && map.Mapped;
            IPAddress routerOutside = map == null ? null : map.ExternalAddress;
            bool carrierNat = NetText.IsCarrierGradeNat(routerOutside);
            for (int i = 0; i < lanAddresses.Length; i++)
            {
                if (NetText.IsCarrierGradeNat(lanAddresses[i])) carrierNat = true;
            }
            bool secondRouter = false;
            if (mapped && routerOutside != null)
            {
                if (NetText.IsPrivate(routerOutside) || NetText.IsCarrierGradeNat(routerOutside)) secondRouter = true;
                else if (first != null && !first.Address.Equals(routerOutside)) secondRouter = true;
            }
            bool usefulMapping = mapped && !secondRouter;
            r.UpnpMapped = usefulMapping;
            if (open)
            {
                details.Add("This PC is on the internet directly.");
            }
            else if (usefulMapping)
            {
                details.Add("Your router opened the port automatically.");
            }
            else if (mapped)
            {
                details.Add("Your router opened the port, but it sits behind another router or a shared internet address, so the port cannot be reached from outside.");
            }
            else
            {
                details.Add("Your router did not open the port automatically." + (map != null && map.Problem != null ? " " + map.Problem : ""));
            }

            // ---- verdict ----
            // Yes only for a port that is known to be open. A home router lets nobody in whom this PC has not asked
            // first, and nothing that is asked from inside can tell such a router from one that lets everybody in, or
            // from one where the port was forwarded by hand. So without a mapping nothing is promised.
            if (open)
            {
                r.Nat = NatKind.Open;
                r.CanHost = HostAbility.Yes;
                r.PublicEndPoint = first;
            }
            else if (usefulMapping)
            {
                r.Nat = measured;
                IPAddress outside = first != null ? first.Address : routerOutside;
                if (outside != null)
                {
                    r.CanHost = HostAbility.Yes;
                    r.PublicEndPoint = new IPEndPoint(outside, map.ExternalPort);
                }
                else
                {
                    r.CanHost = HostAbility.HomeNetworkOnly;
                    details.Add("The port is open, but your internet address could not be found, so only an invite made on your home network will work.");
                }
            }
            else if (carrierNat)
            {
                r.Nat = measured;
                r.CanHost = HostAbility.HomeNetworkOnly;
                r.PublicEndPoint = null;
                details.Add("Your internet provider shares one address between several homes, so friends outside your home cannot connect to you.");
            }
            else if (measured == NatKind.NoAnswer)
            {
                r.Nat = NatKind.NoAnswer;
                r.CanHost = HostAbility.HomeNetworkOnly;
            }
            else
            {
                r.Nat = measured;
                r.CanHost = HostAbility.Unlikely;
                // The ports that a difficult router showed belong to the two servers. A friend can only come in by the forwarded one.
                r.PublicEndPoint = measured == NatKind.Difficult ? new IPEndPoint(first.Address, localPort) : first;
                details.Add(WithPort(mapped
                    ? "If the other router is yours too, forward UDP port 47820 on it to the first one. This test cannot see whether that works."
                    : "If you have forwarded UDP port 47820 yourself, friends can connect. This test cannot see that.", localPort));
            }

            switch (r.CanHost)
            {
                case HostAbility.Yes: r.Headline = HeadlineYes; break;
                case HostAbility.Unlikely: r.Headline = WithPort(measured == NatKind.Difficult || mapped ? HeadlineUnlikely : HeadlineClosed, localPort); break;
                default: r.Headline = HeadlineHomeOnly; break;
            }
            if (r.PublicEndPoint != null && !RoomCode.CanEncode(r.PublicEndPoint))
            {
                details.Add("Your router changes the port number, so there will be no short room code. Use Copy invite instead.");
            }
            r.Details = details.ToArray();
            return r;
        }

        private static string WithPort(string text, int localPort)
        {
            return text.Replace("47820", localPort.ToString(CultureInfo.InvariantCulture));
        }
    }
}
