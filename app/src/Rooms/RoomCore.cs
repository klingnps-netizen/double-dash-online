using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;
using System.Threading;

namespace Ddo.Rooms
{
    /// <summary>
    /// Room-level timings and caps that CONTRACTS.md leaves to the room logic. Everything the
    /// contract fixes (join 10 s, silence 8 s, arm 2 s ...) is read from Ddo.Proto instead.
    /// </summary>
    public static class RoomTimings
    {
        /// <summary>Joining by code: look for the room on the home network this long first (CONTRACTS 2.5).</summary>
        public const int CodeLanSearchMs = Proto.LanSearchMs / 4;
        /// <summary>Guest: joined, but the first room snapshot never came -> the host is gone.</summary>
        public const int FirstSnapshotTimeoutMs = 10000;
        /// <summary>Guest: the overlay never reported the end of a join attempt (backstop above JoinTimeoutMs).</summary>
        public const int JoinBackstopMs = Proto.JoinTimeoutMs + 2500;
        /// <summary>Host: a member whose room client has sent nothing for this long is dropped (lobby and linking).</summary>
        public const int MemberQuietLobbyMs = 12000;
        public const int MemberQuietLinkingMs = 12000;
        /// <summary>Longer while racing: a busy PC may report late, and a wrong drop costs that player the race.</summary>
        public const int MemberQuietRacingMs = 20000;
        /// <summary>Host: a snapshot goes out at least this often even if nothing changed (the room-level heartbeat).</summary>
        public const int SnapshotKeepaliveMs = 5000;
        /// <summary>
        /// Host, while people race: numbers alone (ping, loss, speed) are sent only this often. A snapshot of a
        /// full room is four datagrams for each of seven guests; once a second, all at the same moment, that
        /// held up the race's own datagrams by up to 50 ms on a 5 Mbit/s line. Half of HostQuietMs.
        /// </summary>
        public const int SnapshotRacingMs = 10000;
        /// <summary>While people race a snapshot goes to one guest at a time with this gap: numbers alone, and anything that matters.</summary>
        public const int SnapshotSpreadMs = 20;
        public const int SnapshotSpreadUrgentMs = 5;
        /// <summary>
        /// Host: no member's game is in the online session any more -> the match is over after this long.
        /// Longer while somebody's game is looking for the others again: they are going back in.
        /// </summary>
        public const int MatchOverMs = 3000;
        public const int MatchOverSearchingMs = 60000;
        /// <summary>
        /// Host: when the host and at least one more are ready and nothing has moved for this long (nobody got
        /// ready, joined or left), the host may start although somebody else is not ready.
        /// </summary>
        public const int StartWithoutAfterMs = 15000;
        /// <summary>Guest: no room message at all from the host for this long -> the host is gone.</summary>
        public const int HostQuietMs = 20000;
        /// <summary>Host: how often Tick() looks for changes nobody announced (link paths, numbers).</summary>
        public const int PublishCheckMs = 100;
        /// <summary>Guest: stats are not sent more often than this even when something changed.</summary>
        public const int StatsMinGapMs = 100;
        /// <summary>Simple per-address join limit: this many join attempts per HelloFailureWindowMs, then HelloBanMs of refusals.</summary>
        public const int JoinsPerAddress = 12;
        public const int LimiterMaxAddresses = 256;
        /// <summary>How long after our own CancelJoin a "cancelled" answer from the overlay is taken to be that cancel's echo.</summary>
        public const int CancelEchoMs = 2000;
        /// <summary>How many app runs the host remembers the newest join attempt of.</summary>
        public const int MaxRememberedRuns = 64;
        /// <summary>Home-network endpoints taken from a HELLO or a create request.</summary>
        public const int MaxLanEndPoints = 4;
        public const int MaxNoticeTextChars = 200;
        public const int MaxRefuseTextChars = 300;
        public const int MaxEpoch = 65000;
    }

    /// <summary>
    /// Runs side effects (events, overlay calls) in the order they were queued, one at a time, and
    /// never while the owner's state lock is held. Whoever adds an effect calls Run() after leaving
    /// the lock; if another thread is already running effects, that thread picks the new one up.
    /// </summary>
    internal sealed class EffectQueue
    {
        private readonly object queueGate = new object();
        private readonly Queue<Action> queue = new Queue<Action>();
        private readonly object stateGate;
        private readonly ILog log;
        private bool running;

        public EffectQueue(object stateGate, ILog log)
        {
            this.stateGate = stateGate;
            this.log = log;
        }

        public void Add(Action effect)
        {
            lock (queueGate) { queue.Enqueue(effect); }
        }

        public void Run()
        {
            // Called from inside the state lock (a re-entrant call): the outer frame runs them after unlocking.
            if (Monitor.IsEntered(stateGate)) return;
            while (true)
            {
                Action effect;
                lock (queueGate)
                {
                    if (running || queue.Count == 0) return;
                    running = true;
                    effect = queue.Dequeue();
                }
                try
                {
                    effect();
                }
                catch (Exception e)
                {
                    // Never the message: it may hold anything. The type is enough to find the bug.
                    log.App("rooms", "A room event handler failed (" + e.GetType().Name + ").");
                }
                finally
                {
                    lock (queueGate) { running = false; }
                }
            }
        }
    }

    /// <summary>Words shared by the host and the guest so both logs and both screens say the same thing.</summary>
    public static class RoomWords
    {
        public const string Source = "rooms";

        public const string KindJoined = "joined";
        public const string KindLeft = "left";
        public const string KindLost = "lost";
        public const string KindStart = "start";
        public const string KindLobby = "lobby";
        public const string KindWarning = "warning";

        /// <summary>Extra field "why" on left/lost notices (unknown fields are ignored by older builds).</summary>
        public const string WhyLeave = "leave";
        public const string WhyBye = "bye";
        public const string WhySilent = "silent";
        public const string WhyControl = "control";
        public const string WhyQuiet = "quiet";
        public const string WhyRejoin = "rejoin";

        public const string CloseHostLeft = "host_left";
        public const string CloseDropped = "dropped";

        public const string CodeNoAnswer = "noanswer";
        public const string CodeCancelled = "cancelled";
        /// <summary>
        /// Refuse code for a join attempt that reached the host after a newer attempt of the same app run
        /// (the datagrams of a cancelled try and of the retry swapped places). The guest's overlay has
        /// moved on to the newer attempt, so nobody normally reads this answer.
        /// </summary>
        public const string CodeStale = "stale";
        public const string StaleAttempt = "The host got an older join attempt after a newer one. Please try again.";

        public const string MatchStarting = "The match is starting. Everyone's game will now look for the others.";
        public const string HostEndedMatch = "The host ended the match. Everyone is back in the lobby.";
        public const string BackInLobby = "Everyone is back in the lobby.";
        public const string NobodyRacing = "Every game has left the online session, so everyone is back in the lobby.";
        public const string Cancelled = "Joining was cancelled.";
        public const string CouldNotJoin = "Couldn't join the room.";
        public const string YourDolphinDiffers = "Your Dolphin is a different version from the host's. You can still play, but the race may fall out of step.";

        public static string LeftDuringMatch(string name)
        {
            return Texts.LeftDuringMatch(name);
        }

        /// <summary>The "start" notice when the host starts although these players are not ready.</summary>
        public static string StartingWithout(IList<string> names)
        {
            string who = names[0];
            if (names.Count == 2) who = names[0] + " and " + names[1];
            else if (names.Count > 2) who = names[0] + " and " + (names.Count - 1).ToString(CultureInfo.InvariantCulture) + " others";
            return "The match is starting without " + who + ". They can still choose ONLINE RACE until the host presses START in the game.";
        }

        /// <summary>The part in brackets of "Player 4 lost connection (no data for 8 seconds)."</summary>
        public static string LostReason(string why)
        {
            switch (why)
            {
                case WhySilent: return "no data for " + (Proto.PeerSilenceMs / 1000).ToString(CultureInfo.InvariantCulture) + " seconds";
                case WhyControl: return "room messages were not answered";
                case WhyQuiet: return "its app stopped reporting";
                case WhyRejoin: return "it joined again";
                default: return null;
            }
        }

        public static string LogLeft(int slot)
        {
            return LogFormat.Player(slot) + " left.";
        }

        public static string LogLost(int slot, string why)
        {
            string reason = LostReason(why);
            return LogFormat.Player(slot) + " lost connection" + (reason == null ? "" : " (" + reason + ")") + ".";
        }

        public static string LogJoined(int slot)
        {
            return LogFormat.Player(slot) + " joined.";
        }

        public static string LogMatch(int match, string rest)
        {
            return "Match " + match.ToString(CultureInfo.InvariantCulture) + ": " + rest;
        }

        public static string LogStarted(int match) { return LogMatch(match, "started by the host."); }
        public static string LogReleased(int match) { return LogMatch(match, "start released."); }
        public static string LogLinked(int match) { return LogMatch(match, "everyone is linked."); }
        public static string LogRacing(int match) { return LogMatch(match, "the race has begun."); }
        public static string LogBackToLobby(int match) { return LogMatch(match, "back in the lobby."); }
        public static string LogLinkingSlow(int match) { return LogMatch(match, "linking is taking longer than usual."); }
    }

    /// <summary>Small helpers for reading and writing room messages. Text from the network is data.</summary>
    internal static class RoomWire
    {
        public static readonly IPEndPoint[] NoEndPoints = new IPEndPoint[0];
        public static readonly LinkReport[] NoLinks = new LinkReport[0];

        public static int Clamp(int value, int min, int max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        public static long Clamp(long value, long min, long max)
        {
            return value < min ? min : (value > max ? max : value);
        }

        /// <summary>One line of plain text: control and invisible characters removed, trimmed, capped.</summary>
        public static string CleanText(string text, int maxChars)
        {
            if (text == null) return "";
            StringBuilder sb = new StringBuilder(Math.Min(text.Length, maxChars + 8));
            for (int i = 0; i < text.Length && sb.Length < maxChars; i++)
            {
                char c = text[i];
                if (char.IsControl(c) || char.IsSurrogate(c)) continue;
                UnicodeCategory cat = char.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.Format || cat == UnicodeCategory.LineSeparator
                    || cat == UnicodeCategory.ParagraphSeparator || cat == UnicodeCategory.PrivateUse
                    || cat == UnicodeCategory.OtherNotAssigned) continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>Letters, digits, dot and dash only - for version words echoed into a refusal text.</summary>
        public static string CleanToken(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < text.Length && sb.Length < maxChars; i++)
            {
                char c = text[i];
                if ((c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '.' || c == '-') sb.Append(c);
            }
            return sb.ToString();
        }

        public static LinkReport ToReport(int slot, LinkStats stats)
        {
            LinkReport r = new LinkReport();
            r.ToSlot = slot;
            if (stats == null || !stats.Verified || stats.Path == LinkPath.None)
            {
                r.Path = LinkPath.None;
                r.RttMs = -1;
                return r;
            }
            r.Path = stats.Path;
            r.RttMs = Clamp(stats.RttMs, -1, 60000);
            r.JitterMs = Clamp(stats.JitterMs, 0, 60000);
            r.LossPercent = Clamp(stats.LossPercent, 0, 100);
            return r;
        }

        public static JsonArray LinksToJson(List<LinkReport> links)
        {
            JsonArray arr = new JsonArray();
            for (int i = 0; i < links.Count; i++)
            {
                LinkReport r = links[i];
                arr.Add(new JsonObject()
                    .Set("to", r.ToSlot)
                    .Set("path", LinkPathText.ToWire(r.Path))
                    .Set("rtt", r.RttMs)
                    .Set("jitter", r.JitterMs)
                    .Set("loss", r.LossPercent));
            }
            return arr;
        }

        /// <summary>Reads a guest's "links". At most one report per slot, never about the sender itself.</summary>
        public static List<LinkReport> LinksFromJson(JsonArray arr, int senderSlot)
        {
            List<LinkReport> list = new List<LinkReport>();
            if (arr == null) return list;
            int seen = 0;
            for (int i = 0; i < arr.Count && i < Proto.MaxPlayers * 2 && list.Count < Proto.MaxPlayers - 1; i++)
            {
                JsonObject o = arr.GetObject(i);
                if (o == null) continue;
                int to = o.GetInt("to", -1);
                if (!SlotAddress.IsValidSlot(to) || to == senderSlot || (seen & (1 << to)) != 0) continue;
                seen |= 1 << to;
                LinkReport r = new LinkReport();
                r.ToSlot = to;
                r.Path = LinkPathText.FromWire(o.GetString("path", "none"));
                r.RttMs = r.Path == LinkPath.None ? -1 : Clamp(o.GetInt("rtt", -1), -1, 60000);
                r.JitterMs = Clamp(o.GetInt("jitter", 0), 0, 60000);
                r.LossPercent = Clamp(o.GetInt("loss", 0), 0, 100);
                list.Add(r);
            }
            return list;
        }

        /// <summary>Home-network endpoints a guest says it has: IPv4, private addresses only, at most four.</summary>
        public static IPEndPoint[] LanFromJson(JsonArray arr)
        {
            if (arr == null) return NoEndPoints;
            List<IPEndPoint> list = new List<IPEndPoint>();
            for (int i = 0; i < arr.Count && i < 16 && list.Count < RoomTimings.MaxLanEndPoints; i++)
            {
                IPEndPoint ep = EndPointText.FromWire(arr.GetString(i, null));
                if (ep == null) continue;
                if (!JoinCodes.IsHomeNetworkAddress(ep.Address)) continue;
                if (Contains(list, ep)) continue;
                list.Add(ep);
            }
            return list.ToArray();
        }

        public static IPEndPoint[] CleanLan(IPEndPoint[] endPoints)
        {
            if (endPoints == null) return NoEndPoints;
            List<IPEndPoint> list = new List<IPEndPoint>();
            for (int i = 0; i < endPoints.Length && list.Count < RoomTimings.MaxLanEndPoints; i++)
            {
                IPEndPoint ep = endPoints[i];
                if (ep == null || ep.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                if (ep.Port < 1 || ep.Port > 65535) continue;
                if (Contains(list, ep)) continue;
                list.Add(ep);
            }
            return list.ToArray();
        }

        public static bool Contains(List<IPEndPoint> list, IPEndPoint ep)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Equals(ep)) return true;
            }
            return false;
        }

        public static GameStage AtMostBooted(GameStage stage)
        {
            return stage > GameStage.Booted ? GameStage.Booted : stage;
        }

        public static string NoticeJson(RoomNotice n, string why)
        {
            JsonObject o = new JsonObject()
                .Set("t", Msg.Notice)
                .Set("kind", n.Kind)
                .Set("slot", n.Slot)
                .Set("name", n.Name)
                .Set("text", n.Text)
                .Set("match", n.Match);
            if (why != null) o.Set("why", why);
            return Json.Write(o);
        }
    }
}
