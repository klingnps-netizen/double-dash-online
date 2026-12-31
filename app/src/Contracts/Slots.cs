using System;

namespace Ddo
{
    /// <summary>
    /// Addresses on the virtual LAN (10.77.0.0/16). They are decided by room slot alone (DESIGN 7.7.2):
    ///   slot N (0-7): adapter 00:09:bf:77:01:(N+1), IP 10.77.1.(N+1)
    ///   gateway / DHCP server, present only inside each player's own app: 00:09:bf:77:00:01, 10.77.0.1
    /// Methods return fresh arrays; callers may modify them.
    /// </summary>
    public static class SlotAddress
    {
        public const string GatewayIpText = "10.77.0.1";
        public const string GatewayMacText = "00:09:bf:77:00:01";
        public const string SubnetMaskText = "255.255.0.0";
        public const string BroadcastIpText = "10.77.255.255";
        public const string SsdpIpText = "239.255.255.250";

        public static bool IsValidSlot(int slot)
        {
            return slot >= 0 && slot < Proto.MaxPlayers;
        }

        public static byte[] Mac(int slot)
        {
            RequireSlot(slot);
            return new byte[] { 0x00, 0x09, 0xbf, 0x77, 0x01, (byte)(slot + 1) };
        }

        public static byte[] Ip(int slot)
        {
            RequireSlot(slot);
            return new byte[] { 10, 77, 1, (byte)(slot + 1) };
        }

        /// <summary>"00:09:bf:77:01:03" - lower case with colons, the exact form passed to Dolphin as BBA_MAC.</summary>
        public static string MacText(int slot)
        {
            RequireSlot(slot);
            return "00:09:bf:77:01:0" + (slot + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static string IpText(int slot)
        {
            RequireSlot(slot);
            return "10.77.1." + (slot + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static byte[] GatewayMac() { return new byte[] { 0x00, 0x09, 0xbf, 0x77, 0x00, 0x01 }; }
        public static byte[] GatewayIp() { return new byte[] { 10, 77, 0, 1 }; }
        public static byte[] SubnetMask() { return new byte[] { 255, 255, 0, 0 }; }
        public static byte[] BroadcastIp() { return new byte[] { 10, 77, 255, 255 }; }
        public static byte[] BroadcastMac() { return new byte[] { 0xff, 0xff, 0xff, 0xff, 0xff, 0xff }; }
        /// <summary>239.255.255.250, the SSDP group the game uses for discovery.</summary>
        public static byte[] SsdpIp() { return new byte[] { 239, 255, 255, 250 }; }
        /// <summary>01:00:5e:7f:ff:fa, the Ethernet address of the SSDP group.</summary>
        public static byte[] SsdpMac() { return new byte[] { 0x01, 0x00, 0x5e, 0x7f, 0xff, 0xfa }; }

        /// <summary>Slot that owns the 6-byte address at buffer[offset], or -1.</summary>
        public static int SlotOfMac(byte[] buffer, int offset)
        {
            if (buffer == null || offset < 0 || offset + 6 > buffer.Length) return -1;
            if (buffer[offset] != 0x00 || buffer[offset + 1] != 0x09 || buffer[offset + 2] != 0xbf) return -1;
            if (buffer[offset + 3] != 0x77 || buffer[offset + 4] != 0x01) return -1;
            int n = buffer[offset + 5];
            if (n < 1 || n > Proto.MaxPlayers) return -1;
            return n - 1;
        }

        /// <summary>Slot that owns the 4-byte IP at buffer[offset], or -1.</summary>
        public static int SlotOfIp(byte[] buffer, int offset)
        {
            if (buffer == null || offset < 0 || offset + 4 > buffer.Length) return -1;
            if (buffer[offset] != 10 || buffer[offset + 1] != 77 || buffer[offset + 2] != 1) return -1;
            int n = buffer[offset + 3];
            if (n < 1 || n > Proto.MaxPlayers) return -1;
            return n - 1;
        }

        public static bool IsGatewayMac(byte[] buffer, int offset)
        {
            return Bytes.Same(buffer, offset, GatewayMac(), 0, 6);
        }

        public static bool IsGatewayIp(byte[] buffer, int offset)
        {
            return Bytes.Same(buffer, offset, GatewayIp(), 0, 4);
        }

        public static bool IsBroadcastMac(byte[] buffer, int offset)
        {
            return Bytes.Same(buffer, offset, BroadcastMac(), 0, 6);
        }

        public static bool IsSsdpMac(byte[] buffer, int offset)
        {
            return Bytes.Same(buffer, offset, SsdpMac(), 0, 6);
        }

        private static void RequireSlot(int slot)
        {
            if (!IsValidSlot(slot)) throw new ArgumentOutOfRangeException("slot", "slot must be 0-7");
        }
    }

    /// <summary>
    /// Who is in the room, as far as the frame switch and the overlay need to know: my slot and a
    /// bit mask of every occupied slot (bit N = slot N, my own bit included). Immutable.
    /// </summary>
    public sealed class SlotTable
    {
        public readonly int MySlot;
        public readonly int MemberMask;

        public SlotTable(int mySlot, int memberMask)
        {
            if (!SlotAddress.IsValidSlot(mySlot)) throw new ArgumentOutOfRangeException("mySlot");
            MySlot = mySlot;
            MemberMask = (memberMask | (1 << mySlot)) & 0xFF;
        }

        public bool Has(int slot)
        {
            return SlotAddress.IsValidSlot(slot) && (MemberMask & (1 << slot)) != 0;
        }

        /// <summary>Every member except me.</summary>
        public int OthersMask { get { return MemberMask & ~(1 << MySlot); } }

        public int Count
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Proto.MaxPlayers; i++)
                {
                    if ((MemberMask & (1 << i)) != 0) n++;
                }
                return n;
            }
        }

        public static int MaskOf(params int[] slots)
        {
            int mask = 0;
            if (slots != null)
            {
                for (int i = 0; i < slots.Length; i++)
                {
                    if (SlotAddress.IsValidSlot(slots[i])) mask |= 1 << slots[i];
                }
            }
            return mask;
        }
    }

    /// <summary>
    /// What a player's game is doing, as far as its network frames reveal it. Values are ordered:
    /// a larger value means further along. "Has asked for its address" means Stage >= AskedForAddress.
    /// Racing is a best-effort guess from traffic rate - nothing may depend on it being reported.
    /// </summary>
    public enum GameStage
    {
        /// <summary>wire "idle": the game is not running.</summary>
        NotRunning = 0,
        /// <summary>wire "booted": Dolphin is running (or has attached to the Dolphin port).</summary>
        Booted = 1,
        /// <summary>wire "waiting": the game chose Online Race and sent a DHCP request; the answer is being held.</summary>
        AskedForAddress = 2,
        /// <summary>wire "searching": the game has its address and is looking for the other consoles.</summary>
        Searching = 3,
        /// <summary>wire "linked": game data (UDP 26512) is flowing to at least one other console.</summary>
        Linked = 4,
        /// <summary>wire "racing": game data is flowing at race rate.</summary>
        Racing = 5
    }

    public static class GameStageText
    {
        public static string ToWire(GameStage stage)
        {
            switch (stage)
            {
                case GameStage.Booted: return "booted";
                case GameStage.AskedForAddress: return "waiting";
                case GameStage.Searching: return "searching";
                case GameStage.Linked: return "linked";
                case GameStage.Racing: return "racing";
                default: return "idle";
            }
        }

        /// <summary>Unknown text gives NotRunning.</summary>
        public static GameStage FromWire(string text)
        {
            switch (text)
            {
                case "booted": return GameStage.Booted;
                case "waiting": return GameStage.AskedForAddress;
                case "searching": return GameStage.Searching;
                case "linked": return GameStage.Linked;
                case "racing": return GameStage.Racing;
                default: return GameStage.NotRunning;
            }
        }

        /// <summary>Words for the lobby list.</summary>
        public static string ToPlayerWords(GameStage stage)
        {
            switch (stage)
            {
                case GameStage.Booted: return "Game open - choose Online Race";
                case GameStage.AskedForAddress: return "Ready";
                case GameStage.Searching: return "Looking for the others";
                case GameStage.Linked: return "Linked";
                case GameStage.Racing: return "Racing";
                default: return "Starting the game";
            }
        }
    }
}
