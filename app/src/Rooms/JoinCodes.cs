using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Ddo.Rooms
{
    /// <summary>
    /// The room's rules about room codes and invites, on top of Ddo.RoomCode / Ddo.Invite / Ddo.JoinText
    /// (which do the bit work, CONTRACTS.md section 2):
    ///
    ///  - a room code is only ever MADE for an internet address (never a home-network or reserved one);
    ///  - a typed room code that decodes to a home-network or reserved address is refused as a wrong
    ///    code, so twelve typed characters can never make this PC send to its own home network;
    ///  - only the long invite (DDO1:...) may carry home-network addresses.
    ///
    /// Codes and invites contain the host's IP address. Nothing here logs or shows one.
    /// </summary>
    public static class JoinCodes
    {
        /// <summary>
        /// True for an IPv4 address a stranger's PC could be reached at over the internet. False for
        /// home-network ranges (10/8, 172.16/12, 192.168/16, 169.254/16), this PC (127/8), carrier
        /// NAT space (100.64/10), 0/8, 192.0.0/24, the benchmark range 198.18/15, multicast (224/4)
        /// and the reserved top (240/4, which includes 255.255.255.255).
        /// The three documentation ranges (192.0.2/24, 198.51.100/24, 203.0.113/24) count as internet
        /// on purpose: CONTRACTS.md's worked example and the tests use them, and nothing lives there.
        /// </summary>
        public static bool IsInternetAddress(IPAddress address)
        {
            // One rule for the whole app: the same test guards JoinText.TryParse in Contracts.
            return NetText.IsInternet(address);
        }

        /// <summary>An address on a home network or on this PC (what an invite or a HELLO may list besides the internet endpoint).</summary>
        public static bool IsHomeNetworkAddress(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork) return false;
            if (NetText.IsPrivate(address)) return true;
            // Carrier NAT space: also what private overlay networks between friends hand out.
            return NetText.IsCarrierGradeNat(address);
        }

        /// <summary>True if a room code may be offered for this endpoint: internet address and port 47820..47835.</summary>
        public static bool CanOfferCode(IPEndPoint publicEndPoint)
        {
            return publicEndPoint != null && RoomCode.CanEncode(publicEndPoint) && IsInternetAddress(publicEndPoint.Address);
        }

        /// <summary>The code as shown ("ABCD-EFGH-JKMN"), or null when none may be offered (then: invite only).</summary>
        public static string MakeCode(IPEndPoint publicEndPoint, int roomBits)
        {
            if (!CanOfferCode(publicEndPoint)) return null;
            return RoomCode.Format(RoomCode.Encode(publicEndPoint, roomBits));
        }

        /// <summary>The long invite. The internet endpoint goes in only if it is one; home-network endpoints are capped at four.</summary>
        public static string MakeInvite(IPEndPoint publicEndPoint, IPEndPoint[] lanEndPoints, int roomBits)
        {
            IPEndPoint pub = publicEndPoint != null && IsInternetAddress(publicEndPoint.Address) && publicEndPoint.Port > 0 ? publicEndPoint : null;
            return Invite.Encode(roomBits, pub, RoomWire.CleanLan(lanEndPoints));
        }

        /// <summary>
        /// Reads what the player typed or pasted. Like JoinText.TryParse, plus the rules above: a room
        /// code must point at an internet address (or at none: a home-network-only code); an invite
        /// may also list home-network addresses; reserved addresses are never kept.
        /// </summary>
        public static bool TryParse(string text, out JoinTarget target, out string problem)
        {
            JoinTarget parsed;
            if (!JoinText.TryParse(text, out parsed, out problem))
            {
                target = null;
                return false;
            }
            bool invite = Invite.LooksLikeInvite(text);
            List<IPEndPoint> keep = new List<IPEndPoint>();
            for (int i = 0; i < parsed.EndPoints.Length; i++)
            {
                IPEndPoint ep = parsed.EndPoints[i];
                bool internet = IsInternetAddress(ep.Address);
                if (!invite)
                {
                    if (!internet)
                    {
                        // Almost certainly a typo that slipped past the check bits; never a reason to send anything.
                        target = null;
                        problem = Texts.BadCode;
                        return false;
                    }
                    keep.Add(ep);
                }
                else if (internet || IsHomeNetworkAddress(ep.Address))
                {
                    if (!RoomWire.Contains(keep, ep)) keep.Add(ep);
                }
            }
            JoinTarget t = new JoinTarget();
            t.RoomBits = parsed.RoomBits;
            t.EndPoints = keep.ToArray();
            target = t;
            problem = null;
            return true;
        }

        /// <summary>True if the target already names a home-network endpoint (so it came from an invite or a home-network search).</summary>
        public static bool HasHomeNetworkEndPoint(JoinTarget target)
        {
            if (target == null || target.EndPoints == null) return false;
            for (int i = 0; i < target.EndPoints.Length; i++)
            {
                if (target.EndPoints[i] != null && IsHomeNetworkAddress(target.EndPoints[i].Address)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// The simple per-address join limit (DESIGN 7.7.9): at most RoomTimings.JoinsPerAddress join
    /// attempts from one address in Proto.HelloFailureWindowMs; beyond that the address is refused
    /// ("rate") for Proto.HelloBanMs. Generous enough for eight friends behind one router.
    /// </summary>
    public sealed class JoinLimiter
    {
        private sealed class Entry
        {
            public readonly Queue<long> Times = new Queue<long>();
            public long BannedUntilMs = -1;
            public long LastMs;
        }

        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly int perWindow;
        private readonly int windowMs;
        private readonly int banMs;

        public JoinLimiter() : this(RoomTimings.JoinsPerAddress, Proto.HelloFailureWindowMs, Proto.HelloBanMs) { }

        public JoinLimiter(int perWindow, int windowMs, int banMs)
        {
            this.perWindow = perWindow;
            this.windowMs = windowMs;
            this.banMs = banMs;
        }

        /// <summary>Counts one join attempt. False = refuse it with "rate".</summary>
        public bool Allow(IPAddress address, long nowMs)
        {
            string key = address == null ? "?" : address.ToString();
            Entry e;
            if (!entries.TryGetValue(key, out e))
            {
                if (entries.Count >= RoomTimings.LimiterMaxAddresses) Forget(nowMs, true);
                e = new Entry();
                entries[key] = e;
            }
            e.LastMs = nowMs;
            if (e.BannedUntilMs >= 0)
            {
                if (nowMs < e.BannedUntilMs) return false;
                e.BannedUntilMs = -1;
                e.Times.Clear();
            }
            while (e.Times.Count > 0 && nowMs - e.Times.Peek() >= windowMs) e.Times.Dequeue();
            if (e.Times.Count >= perWindow)
            {
                e.BannedUntilMs = nowMs + banMs;
                return false;
            }
            e.Times.Enqueue(nowMs);
            return true;
        }

        /// <summary>Drops addresses that have been quiet for a while. Call now and then.</summary>
        public void Forget(long nowMs)
        {
            Forget(nowMs, false);
        }

        public void Clear()
        {
            entries.Clear();
        }

        public int Count { get { return entries.Count; } }

        private void Forget(long nowMs, bool hard)
        {
            List<string> gone = new List<string>();
            foreach (KeyValuePair<string, Entry> pair in entries)
            {
                Entry e = pair.Value;
                bool banned = e.BannedUntilMs >= 0 && nowMs < e.BannedUntilMs;
                if (!banned && nowMs - e.LastMs >= windowMs + banMs) gone.Add(pair.Key);
            }
            for (int i = 0; i < gone.Count; i++) entries.Remove(gone[i]);
            if (hard && entries.Count >= RoomTimings.LimiterMaxAddresses)
            {
                // Still full of live entries: start over rather than grow without bound.
                entries.Clear();
            }
        }
    }
}
