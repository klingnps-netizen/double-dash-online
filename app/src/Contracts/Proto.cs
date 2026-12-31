// Double Dash Online - shared contracts. Namespace Ddo. Frozen: do not edit outside the lead/integrator role.
// Every number here is also written in app/CONTRACTS.md. If the two ever differ, this file wins.

namespace Ddo
{
    /// <summary>Constants every package shares: versions, ports, limits, timeouts.</summary>
    public static class Proto
    {
        // ---- identity -------------------------------------------------------------------------
        /// <summary>Overlay + room protocol version. A different number means "different version of the online mod".</summary>
        public const int ProtocolVersion = 2;
        public const string AppName = "Double Dash Online";
        public const string AppVersion = "0.2.0";
        public const string ExeName = "DoubleDashOnline.exe";
        public const string DataFolderName = "DoubleDashOnline";
        public const string PortableMarkerFile = "portable.txt";
        public const string GameId = "GM4E01";
        public const int GameRevision = 0;

        // ---- room -----------------------------------------------------------------------------
        public const int MaxPlayers = 8;
        /// <summary>The host always has slot 0. Guests get the lowest free slot 1-7.</summary>
        public const int HostSlot = 0;
        public const int MaxNameLength = 20;
        public const string DefaultPlayerName = "Player";

        // ---- Dolphin port (fixed by Dolphin's XLink Kai adapter) --------------------------------
        public const int DolphinPort = 34523;
        public const string DolphinLoopbackAddress = "127.0.0.1";
        /// <summary>Dolphin drops a frame of 2048 bytes or more.</summary>
        public const int DolphinMaxFrameBytes = 2047;
        public const int DolphinKeepaliveMs = 5000;
        /// <summary>No datagram at all from Dolphin for this long = client lost.</summary>
        public const int DolphinLostMs = 15000;
        /// <summary>Dolphin shows a "message;" text for 15 s; do not send text more often than this.</summary>
        public const int DolphinOsdMinIntervalMs = 1000;

        // ---- overlay socket ----------------------------------------------------------------------
        public const int OverlayPortFirst = 47820;
        /// <summary>47820..47829 are tried in order.</summary>
        public const int OverlayPortCount = 10;
        /// <summary>A room code can carry ports 47820..47835 (4 bits).</summary>
        public const int RoomCodePortSpan = 16;
        /// <summary>Largest game frame carried. A bigger frame is logged, counted and dropped.</summary>
        public const int MaxGameFrameBytes = 1300;
        /// <summary>Smallest Ethernet frame accepted (header only).</summary>
        public const int MinGameFrameBytes = 14;
        /// <summary>TCP SYN segments have their MSS option clamped to this, so no TCP frame exceeds MaxGameFrameBytes.</summary>
        public const int TcpMssClamp = 1200;
        public const int SessionHeaderBytes = 16;
        public const int TagBytes = 16;
        /// <summary>Largest datagram the overlay ever sends or accepts.</summary>
        public const int MaxDatagramBytes = 1400;
        public const int ReplayWindow = 128;

        // ---- control channel ------------------------------------------------------------------------
        public const int ControlMaxMessageBytes = 16384;
        public const int ControlFragmentBytes = 1100;
        public const int ControlWindow = 32;
        public const int ControlRetransmitFirstMs = 200;
        public const int ControlRetransmitMaxMs = 1600;
        public const int ControlGiveUpMs = 10000;

        // ---- timeouts (milliseconds) --------------------------------------------------------------
        public const int HelloRetransmitMs = 500;
        public const int JoinTimeoutMs = 10000;
        /// <summary>The host forgets an accepted hello if no authenticated datagram follows within this time.</summary>
        public const int JoinConfirmMs = 5000;
        public const int PingIntervalMs = 1000;
        /// <summary>Nothing authenticated heard from a peer for this long = lost.</summary>
        public const int PeerSilenceMs = 8000;
        public const int PunchIntervalMs = 200;
        public const int PunchDurationMs = 5000;
        public const int RelayVerifyMs = 3000;
        /// <summary>While a pair is "via host", direct punching is retried this often in the lobby.</summary>
        public const int PunchRetryMs = 30000;
        public const int StatsIntervalMs = 1000;
        /// <summary>Longest the DHCP answer is held back. After this the game gets its address anyway.</summary>
        public const int BarrierMaxHoldMs = 20000;
        /// <summary>The host sends "go" this long after "start" even if a member has not said "armed".</summary>
        public const int ArmTimeoutMs = 2000;
        public const int LinkingWarnMs = 60000;
        /// <summary>With the auto_start setting on, the host starts once WhyNotStart() has been null for this long.</summary>
        public const int AutoStartDelayMs = 1500;
        /// <summary>The host sends a fresh snapshot at most this often for changes that are only numbers (ping, waiting time, speed).</summary>
        public const int SnapshotMinIntervalMs = 1000;
        /// <summary>Game-data datagrams per second from the local game at or above which the stage is Racing (after 3 s).</summary>
        public const int RacingRatePerSecond = 20;
        /// <summary>DHCP lease handed to the game, in seconds (7 days: never renewed during a session).</summary>
        public const int DhcpLeaseSeconds = 604800;
        /// <summary>The game's own data port (UDP) and discovery port (UDP multicast + TCP).</summary>
        public const int GameDataPort = 26512;
        public const int GameDiscoveryPort = 1900;
        public const int LanSearchMs = 1500;
        public const int StunRetransmitMs = 500;
        public const int StunTimeoutMs = 2000;
        public const int UpnpTimeoutMs = 5000;
        public const int GameStartTimeoutMs = 60000;
        public const int ByeRepeat = 3;

        // ---- join limits --------------------------------------------------------------------------
        public const int HelloFailuresPerWindow = 5;
        public const int HelloFailureWindowMs = 10000;
        public const int HelloBanMs = 30000;
        public const int MaxHelloJsonBytes = 1024;

        // ---- outside world --------------------------------------------------------------------------
        public const string StunServer1 = "stun.l.google.com:19302";
        public const string StunServer2 = "stun.cloudflare.com:3478";
        public const string UpnpDescription = "Double Dash Online";

        // ---- exit-test numbers (DESIGN 7.7.1) -------------------------------------------------------
        public const int GoodGameSpeedPercent = 95;
        public const int MaxStallMs = 250;

        // ---- input delay (frames between a button and its effect, the same on every console) ----------
        public const int MinInputDelay = 2;
        public const int DefaultInputDelay = 3;
        public const int MaxInputDelay = 4;

        public static bool IsInputDelay(int frames)
        {
            return frames >= MinInputDelay && frames <= MaxInputDelay;
        }

        /// <summary>
        /// Lobby colours: a round trip at or below this is green. Two real consoles ran at full speed at
        /// 40, 70 and 100 ms with a delay of 2, 3 and 4 frames; eight simulated ones too (bypass/README.md).
        /// </summary>
        public static int RttGreenMs(int inputDelay)
        {
            return inputDelay <= 2 ? 40 : (inputDelay == 3 ? 70 : 100);
        }

        /// <summary>Above green and at or below this is amber (now and then a little slow); above is red.</summary>
        public static int RttAmberMs(int inputDelay)
        {
            return RttGreenMs(inputDelay) + 10;
        }
    }

    /// <summary>The "t" values of room control messages (JSON over the reliable control channel).</summary>
    public static class Msg
    {
        public const string Room = "room";
        public const string Stage = "stage";
        public const string Stats = "stats";
        public const string Armed = "armed";
        public const string Go = "go";
        public const string Notice = "notice";
        public const string Leave = "leave";
        public const string Closed = "closed";
    }

    /// <summary>Refusal codes carried in the fixed REFUSE datagram. The set may grow; never rename one.</summary>
    public static class RefuseCode
    {
        public const string Version = "version";
        public const string Build = "build";
        public const string Full = "full";
        public const string Closed = "closed";
        public const string BadCode = "badcode";
        public const string Rate = "rate";
    }
}
