using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Ddo.Engine
{
    /// <summary>Builds the Dolphin command line (DESIGN 1.5, CONTRACTS.md 11.3).</summary>
    internal static class LaunchCommand
    {
        /// <summary>
        /// The arguments, one per element, in the order they are passed:
        ///   -u &lt;user folder&gt; -b -e &lt;game\sys\main.dol&gt;
        ///   -C Dolphin.Core.SerialPort1=10
        ///   -C Dolphin.Core.BBA_XLINK_IP=&lt;loopback address of this app's Dolphin port&gt;
        ///   -C Dolphin.Core.BBA_MAC=&lt;slot address, e.g. 00:09:bf:77:01:03&gt;
        ///   -C Dolphin.Core.BBA_XLINK_CHAT_OSD=True
        ///   -C Dolphin.Core.EnableCheats=False
        ///   -C Dolphin.Display.Fullscreen=True|False
        /// Throws ArgumentException for a slot outside 0-7 or an address that is not loopback.
        /// </summary>
        public static string[] BuildArguments(string userDir, string mainDolPath, GameLaunch launch)
        {
            if (launch == null) throw new ArgumentNullException("launch");
            if (string.IsNullOrEmpty(userDir)) throw new ArgumentException("no user folder");
            if (string.IsNullOrEmpty(mainDolPath)) throw new ArgumentException("no game path");
            if (!SlotAddress.IsValidSlot(launch.Slot)) throw new ArgumentException("slot must be 0-7");
            if (!SettingsFile.IsLoopbackV4(launch.DolphinPortAddress))
            {
                // Dolphin sends every frame of the game's network traffic to this address.
                throw new ArgumentException("the Dolphin port address must be a loopback address");
            }
            List<string> a = new List<string>();
            a.Add("-u");
            a.Add(userDir);
            a.Add("-b");
            a.Add("-e");
            a.Add(mainDolPath);
            AddConfig(a, "Dolphin.Core.SerialPort1", ProfileWriter.SerialPortXlink.ToString(System.Globalization.CultureInfo.InvariantCulture));
            AddConfig(a, "Dolphin.Core.BBA_XLINK_IP", launch.DolphinPortAddress);
            AddConfig(a, "Dolphin.Core.BBA_MAC", SlotAddress.MacText(launch.Slot));
            AddConfig(a, "Dolphin.Core.BBA_XLINK_CHAT_OSD", "True");
            AddConfig(a, "Dolphin.Core.EnableCheats", "False");
            AddConfig(a, "Dolphin.Display.Fullscreen", launch.Fullscreen ? "True" : "False");
            return a.ToArray();
        }

        private static void AddConfig(List<string> args, string key, string value)
        {
            args.Add("-C");
            args.Add(key + "=" + value);
        }

        /// <summary>The arguments as one command-line tail, quoted the way Windows programs un-quote them.</summary>
        public static string JoinArguments(string[] args)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                AppendQuoted(sb, args[i] ?? "");
            }
            return sb.ToString();
        }

        /// <summary>"exe" followed by the arguments: the whole command line for CreateProcess.</summary>
        public static string FullCommandLine(string exePath, string[] args)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append('"').Append(exePath).Append('"');
            if (args != null && args.Length > 0) sb.Append(' ').Append(JoinArguments(args));
            return sb.ToString();
        }

        /// <summary>
        /// Quotes one argument for the rules of CommandLineToArgvW / the C runtime: wrapped in quotes
        /// when it is empty or has a space, tab or quote; backslashes are doubled only where they
        /// come before a quote (so "C:\folder\" keeps working).
        /// </summary>
        internal static void AppendQuoted(StringBuilder sb, string arg)
        {
            bool needsQuotes = arg.Length == 0;
            for (int i = 0; i < arg.Length && !needsQuotes; i++)
            {
                char c = arg[i];
                if (c == ' ' || c == '\t' || c == '"' || c == '\n' || c == '\v') needsQuotes = true;
            }
            if (!needsQuotes)
            {
                sb.Append(arg);
                return;
            }
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(c);
                }
                backslashes = 0;
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }
    }

    /// <summary>Who, if anyone, is listening on a UDP port of this PC.</summary>
    internal sealed class PortHolder
    {
        /// <summary>Nobody has the port.</summary>
        public bool Free;
        /// <summary>This very process has it (our own Dolphin port - the normal case).</summary>
        public bool Ours;
        /// <summary>Another program has it.</summary>
        public bool Other;
        public int OtherProcessId;
        /// <summary>Its program name without ".exe", or "" if it could not be read.</summary>
        public string OtherProcessName = "";
    }

    /// <summary>
    /// Looks up which process holds a UDP port, from Windows' own table (no socket is opened, so no
    /// firewall prompt and no interference with a listener that is already there).
    /// </summary>
    internal static class PortProbe
    {
        /// <summary>
        /// Listeners on exactly this address, or on "any address" (0.0.0.0), count. Never throws:
        /// if Windows will not answer, the port is reported free.
        /// </summary>
        public static PortHolder Find(string ipv4Address, int port)
        {
            PortHolder holder = new PortHolder();
            holder.Free = true;
            try
            {
                System.Net.IPAddress ip;
                if (!System.Net.IPAddress.TryParse(ipv4Address, out ip)) return holder;
                byte[] want = ip.GetAddressBytes();
                if (want.Length != 4) return holder;
                int me = System.Diagnostics.Process.GetCurrentProcess().Id;

                int size = 0;
                uint rc = NativeMethods.GetExtendedUdpTable(IntPtr.Zero, ref size, false, NativeMethods.AF_INET, NativeMethods.UDP_TABLE_OWNER_PID, 0);
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (size <= 0) return holder;
                    IntPtr buffer = Marshal.AllocHGlobal(size + 256);
                    try
                    {
                        int given = size + 256;
                        rc = NativeMethods.GetExtendedUdpTable(buffer, ref given, false, NativeMethods.AF_INET, NativeMethods.UDP_TABLE_OWNER_PID, 0);
                        if (rc == NativeMethods.ERROR_INSUFFICIENT_BUFFER)
                        {
                            size = given;
                            continue;
                        }
                        if (rc != 0) return holder;
                        if (given < 4) return holder;
                        byte[] table = new byte[given];
                        Marshal.Copy(buffer, table, 0, given);
                        holder = Scan(table, want, port, me);
                        if (holder.Other) holder.OtherProcessName = NameOf(holder.OtherProcessId);
                        return holder;
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
            catch (Exception)
            {
                // Fall through: unknown counts as free; Dolphin's own port will still fail loudly.
            }
            return holder;
        }

        /// <summary>
        /// Reads Windows' table of UDP listeners (a row count, then 12-byte rows: address, port in
        /// network byte order, owning process id) and says who, if anyone, holds the port on this
        /// address or on "any address".
        /// </summary>
        internal static PortHolder Scan(byte[] table, byte[] want, int port, int me)
        {
            PortHolder holder = new PortHolder();
            holder.Free = true;
            if (table == null || table.Length < 4 || want == null || want.Length != 4) return holder;
            int count = BitConverter.ToInt32(table, 0);
            if (count < 0 || 4 + (long)count * 12 > table.Length) return holder;
            for (int i = 0; i < count; i++)
            {
                int row = 4 + i * 12;
                int rowPort = (table[row + 4] << 8) | table[row + 5];
                if (rowPort != port) continue;
                bool any = table[row] == 0 && table[row + 1] == 0 && table[row + 2] == 0 && table[row + 3] == 0;
                bool exact = table[row] == want[0] && table[row + 1] == want[1] && table[row + 2] == want[2] && table[row + 3] == want[3];
                if (!any && !exact) continue;
                int pid = BitConverter.ToInt32(table, row + 8);
                holder.Free = false;
                if (pid == me)
                {
                    holder.Ours = true;
                }
                else
                {
                    holder.Other = true;
                    holder.OtherProcessId = pid;
                }
            }
            return holder;
        }

        private static string NameOf(int pid)
        {
            try
            {
                using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById(pid))
                {
                    string name = p.ProcessName ?? "";
                    StringBuilder sb = new StringBuilder();
                    for (int i = 0; i < name.Length && sb.Length < 40; i++)
                    {
                        char c = name[i];
                        if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_') sb.Append(c);
                    }
                    return sb.ToString();
                }
            }
            catch (Exception)
            {
                return "";
            }
        }
    }
}
