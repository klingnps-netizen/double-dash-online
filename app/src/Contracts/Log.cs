using System;
using System.Collections.Generic;
using System.Net;

namespace Ddo
{
    /// <summary>
    /// App = logs\app.log (setup, Dolphin, window, errors).
    /// Online = logs\online.log (rooms, links, game stages) - written so a non-technical player can read it.
    /// </summary>
    public enum LogChannel
    {
        App = 0,
        Online = 1
    }

    /// <summary>
    /// Tiny logging interface. One call = one plain-English line, no line breaks.
    /// Rules (see CONTRACTS.md section 12): never write an IP address, a room code or an invite to
    /// either channel; the online channel says "Player 3" (slot + 1), never a name.
    /// Implementations must be thread-safe and must never throw.
    /// </summary>
    public interface ILog
    {
        /// <param name="channel">Which file.</param>
        /// <param name="source">Short package tag: "l2", "overlay", "rooms", "engine", "ui", "app", "test".</param>
        /// <param name="line">The sentence. No trailing newline.</param>
        void Write(LogChannel channel, string source, string line);
    }

    public static class LogExtensions
    {
        public static void App(this ILog log, string source, string line)
        {
            if (log != null) log.Write(LogChannel.App, source, line);
        }

        public static void Online(this ILog log, string source, string line)
        {
            if (log != null) log.Write(LogChannel.Online, source, line);
        }
    }

    /// <summary>Swallows everything.</summary>
    public sealed class NullLog : ILog
    {
        public static readonly NullLog Instance = new NullLog();
        public void Write(LogChannel channel, string source, string line) { }
    }

    /// <summary>Keeps lines in memory so tests can assert on them. Thread-safe.</summary>
    public sealed class MemoryLog : ILog
    {
        private readonly object gate = new object();
        private readonly List<string> lines = new List<string>();
        private readonly bool echoToConsole;

        public MemoryLog() : this(false) { }
        public MemoryLog(bool echoToConsole) { this.echoToConsole = echoToConsole; }

        public void Write(LogChannel channel, string source, string line)
        {
            string text = LogFormat.Line(channel, source, line);
            lock (gate) { lines.Add(text); }
            if (echoToConsole) Console.WriteLine(text);
        }

        /// <summary>Each entry is "app|source|line" or "online|source|line".</summary>
        public string[] Snapshot()
        {
            lock (gate) { return lines.ToArray(); }
        }

        public bool Contains(string fragment)
        {
            lock (gate)
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            return false;
        }

        public void Clear()
        {
            lock (gate) { lines.Clear(); }
        }
    }

    public sealed class ConsoleLog : ILog
    {
        private readonly object gate = new object();

        public void Write(LogChannel channel, string source, string line)
        {
            lock (gate) { Console.WriteLine(LogFormat.Line(channel, source, line)); }
        }
    }

    public static class LogFormat
    {
        /// <summary>"online|rooms|Player 3 joined." - the in-memory and console form.</summary>
        public static string Line(LogChannel channel, string source, string line)
        {
            return (channel == LogChannel.Online ? "online|" : "app|") + (source ?? "") + "|" + Clean(line);
        }

        /// <summary>"14:03:22.512 [rooms] Player 3 joined." - the form written to the log files.</summary>
        public static string FileLine(DateTime utcNow, string source, string line)
        {
            return utcNow.ToLocalTime().ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)
                + " [" + (source ?? "") + "] " + Clean(line);
        }

        public static string Clean(string line)
        {
            if (line == null) return "";
            return line.Replace("\r", " ").Replace("\n", " ");
        }

        /// <summary>"Player 3" for slot 2. The only way a player is named in online.log.</summary>
        public static string Player(int slot)
        {
            return "Player " + (slot + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Words for network places, so no log line or screen ever needs an address.</summary>
    public static class NetText
    {
        /// <summary>"this PC", "home network" or "internet".</summary>
        public static string Describe(IPAddress address)
        {
            if (address == null) return "unknown";
            if (IPAddress.IsLoopback(address)) return "this PC";
            if (IsPrivate(address)) return "home network";
            return "internet";
        }

        public static string Describe(IPEndPoint endPoint)
        {
            return endPoint == null ? "unknown" : Describe(endPoint.Address);
        }

        /// <summary>True for 10/8, 172.16/12, 192.168/16, 169.254/16 and loopback. IPv4 only.</summary>
        public static bool IsPrivate(IPAddress address)
        {
            if (address == null) return false;
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            return false;
        }

        /// <summary>
        /// True for an IPv4 address a stranger's PC could be reached at over the internet. False for
        /// home-network ranges, this PC (127/8), carrier NAT space (100.64/10), 0/8, 192.0.0/24, the
        /// benchmark range 198.18/15, multicast (224/4) and the reserved top (240/4). The three
        /// documentation ranges (192.0.2/24, 198.51.100/24, 203.0.113/24) count as internet on
        /// purpose: the worked examples and the tests use them, and nothing lives there.
        /// </summary>
        public static bool IsInternet(IPAddress address)
        {
            if (address == null || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;
            if (b[0] == 169 && b[1] == 254) return false;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
            if (b[0] == 192 && b[1] == 168) return false;
            if (b[0] == 192 && b[1] == 0 && b[2] == 0) return false;
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false;
            if (b[0] >= 224) return false;
            return true;
        }

        /// <summary>True for 100.64.0.0/10, the range internet providers use for carrier-grade NAT.</summary>
        public static bool IsCarrierGradeNat(IPAddress address)
        {
            if (address == null || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            byte[] b = address.GetAddressBytes();
            return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        }

        public static string PathWord(LinkPath path)
        {
            switch (path)
            {
                case LinkPath.Lan: return "home network";
                case LinkPath.Direct: return "direct";
                case LinkPath.ViaHost: return "via host";
                default: return "not connected";
            }
        }
    }
}
