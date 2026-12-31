using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Ddo.Rooms
{
    /// <summary>What the host decided about one HELLO's build fingerprint.</summary>
    public sealed class GateVerdict
    {
        /// <summary>Null = may join (as far as versions go); else RefuseCode.Version or RefuseCode.Build.</summary>
        public string Code;
        /// <summary>Refused: the sentence(s) for the guest's screen, naming what differs.</summary>
        public string Text;
        /// <summary>Refused: the same in a few words for app.log (no names, no addresses).</summary>
        public string LogWords;
        /// <summary>Allowed, but the guest's Dolphin build is not the host's (a warning; blocks the start only with same_dolphin).</summary>
        public bool DolphinDiffers;
        /// <summary>What the guest sent, as read (missing parts empty).</summary>
        public BuildFingerprint Guest;
    }

    /// <summary>
    /// The version gate (DESIGN 7.5, 7.7.7; CONTRACTS.md 7.1). Blocks on: protocol version, game id,
    /// game revision, patch version, SHA-1 of the patched main.dol. Warns on: SHA-1 of Dolphin.exe.
    /// The decision itself is BuildFingerprint.GateCode (shared contract); this class adds the words.
    /// </summary>
    public static class VersionGate
    {
        /// <summary>hello = the parsed HELLO object, or null when the JSON was not an object.</summary>
        public static GateVerdict Judge(BuildFingerprint host, JsonObject hello)
        {
            GateVerdict v = new GateVerdict();
            if (hello == null)
            {
                v.Code = RefuseCode.Version;
                v.Text = Texts.RefusedVersion;
                v.LogWords = "its hello could not be read";
                v.Guest = new BuildFingerprint();
                return v;
            }
            BuildFingerprint guest = BuildFingerprint.FromHello(hello);
            v.Guest = guest;
            v.Code = BuildFingerprint.GateCode(host, guest);
            if (v.Code == null)
            {
                v.DolphinDiffers = BuildFingerprint.DolphinDiffers(host, guest);
                return v;
            }
            if (v.Code == RefuseCode.Version)
            {
                v.Text = Texts.RefusedVersion + " " + ProtocolSentence(host == null ? 0 : host.Protocol, guest.Protocol);
                v.LogWords = "a different version of the online mod";
                return v;
            }
            List<string> parts = new List<string>();
            List<string> logParts = new List<string>();
            if (host != null)
            {
                if (!string.Equals(host.Game, guest.Game, StringComparison.Ordinal))
                {
                    parts.Add("the game (the host has " + Token(host.Game) + ", you have " + Token(guest.Game) + ")");
                    logParts.Add("game");
                }
                if (host.Rev != guest.Rev)
                {
                    parts.Add("the game revision (the host has " + Number(host.Rev) + ", you have " + Number(guest.Rev) + ")");
                    logParts.Add("game revision");
                }
                if (!string.Equals(host.PatchVersion, guest.PatchVersion, StringComparison.Ordinal))
                {
                    parts.Add("the online patch version (the host has " + Token(host.PatchVersion) + ", you have " + Token(guest.PatchVersion) + ")");
                    logParts.Add("patch version");
                }
                if (!string.Equals(host.DolSha1, guest.DolSha1, StringComparison.OrdinalIgnoreCase))
                {
                    string hs = Short(host.DolSha1);
                    string gs = Short(guest.DolSha1);
                    parts.Add("the patched game file main.dol ("
                        + (hs.Length == 0 ? "the host's is missing" : "the host's fingerprint starts " + hs) + ", "
                        + (gs.Length == 0 ? "yours is missing" : "yours starts " + gs) + ")");
                    logParts.Add("patched main.dol");
                }
            }
            if (parts.Count == 0)
            {
                v.Text = Texts.RefusedBuild;
                v.LogWords = "different game files";
                return v;
            }
            v.Text = RoomWire.CleanText(Texts.RefusedBuild + " What differs: " + string.Join("; ", parts.ToArray()) + ".",
                RoomTimings.MaxRefuseTextChars);
            v.LogWords = "different game files (" + string.Join(", ", logParts.ToArray()) + ")";
            return v;
        }

        /// <summary>
        /// The sentence a guest shows for a refusal. Own words first (Texts.ForRefusal); for "version"
        /// the two protocol numbers are added; for "build" the host's list of what differs is kept
        /// when the host's text is our own sentence plus that list. Host text is cleaned and capped.
        /// </summary>
        public static string GuestText(string code, string hostText, int hostProtocol, int myProtocol)
        {
            string own = Texts.ForRefusal(code);
            string theirs = RoomWire.CleanText(hostText, RoomTimings.MaxRefuseTextChars);
            if (own == null)
            {
                return theirs.Length > 0 ? theirs : RoomWords.CouldNotJoin;
            }
            if (code == RefuseCode.Version)
            {
                if (hostProtocol > 0 && hostProtocol != myProtocol) return own + " " + ProtocolSentence(hostProtocol, myProtocol);
                return own;
            }
            if (code == RefuseCode.Build && theirs.Length > own.Length && theirs.StartsWith(own, StringComparison.Ordinal))
            {
                return theirs;
            }
            return own;
        }

        private static string ProtocolSentence(int hostProtocol, int guestProtocol)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("The host's is version ").Append(Number(hostProtocol));
            sb.Append(" and yours is version ").Append(Number(guestProtocol)).Append(". ");
            if (hostProtocol > guestProtocol) sb.Append("You need the newer Double Dash Online.");
            else sb.Append("The host needs the newer Double Dash Online.");
            return sb.ToString();
        }

        private static string Number(int n)
        {
            return n.ToString(CultureInfo.InvariantCulture);
        }

        private static string Token(string text)
        {
            string t = RoomWire.CleanToken(text, 16);
            return t.Length == 0 ? "none" : t;
        }

        private static string Short(string sha1)
        {
            return RoomWire.CleanToken(sha1, 8).ToLowerInvariant();
        }
    }

    /// <summary>
    /// Display names: at most 20 characters, no markup, no invisible characters, never empty,
    /// unique inside a room. Everything here is a fixed point of Texts.CleanName, so the name the
    /// host stores is exactly the name every guest reads back out of a snapshot.
    /// </summary>
    public static class NameRules
    {
        private const string MarkupCharacters = "<>&[]{}\\`|\"";

        public static string Clean(string name)
        {
            if (name == null) return Proto.DefaultPlayerName;
            StringBuilder sb = new StringBuilder(Math.Min(name.Length, 64));
            bool lastWasSpace = true;
            for (int i = 0; i < name.Length && sb.Length < 64; i++)
            {
                char c = name[i];
                if (char.IsControl(c) || char.IsSurrogate(c)) continue;
                UnicodeCategory cat = char.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.Format || cat == UnicodeCategory.LineSeparator
                    || cat == UnicodeCategory.ParagraphSeparator || cat == UnicodeCategory.PrivateUse
                    || cat == UnicodeCategory.OtherNotAssigned) continue;
                if (MarkupCharacters.IndexOf(c) >= 0) continue;
                if (char.IsWhiteSpace(c))
                {
                    if (lastWasSpace) continue;
                    sb.Append(' ');
                    lastWasSpace = true;
                    continue;
                }
                sb.Append(c);
                lastWasSpace = false;
            }
            return Texts.CleanName(sb.ToString());
        }

        /// <summary>The cleaned name, or "Name (2)", "Name (3)" ... if someone in the room already has it (case ignored).</summary>
        public static string Unique(string cleanName, ICollection<string> taken)
        {
            string name = Clean(cleanName);
            if (!IsTaken(name, taken)) return name;
            for (int n = 2; n <= Proto.MaxPlayers * 2; n++)
            {
                string suffix = " (" + n.ToString(CultureInfo.InvariantCulture) + ")";
                string stem = name;
                if (stem.Length + suffix.Length > Proto.MaxNameLength)
                {
                    stem = stem.Substring(0, Proto.MaxNameLength - suffix.Length).Trim();
                }
                string candidate = stem + suffix;
                if (!IsTaken(candidate, taken)) return candidate;
            }
            return name;
        }

        private static bool IsTaken(string name, ICollection<string> taken)
        {
            if (taken == null) return false;
            foreach (string other in taken)
            {
                if (string.Equals(other, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
