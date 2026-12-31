using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text;

namespace Ddo.Rooms.SelfTest
{
    /// <summary>Room code, invite, join limiter, names and the version gate's words. No network at all.</summary>
    internal static class CodeTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("code_100000_round_trips", CodeRoundTrips);
            t.Add("code_single_typo_detection_rate", CodeTypoRate);
            t.Add("code_never_home_or_reserved_address", CodeNeverPrivate);
            t.Add("code_random_text_never_home_or_reserved", CodeRandomText);
            t.Add("invite_20000_round_trips", InviteRoundTrips);
            t.Add("invite_single_typo_detection", InviteTypos);
            t.Add("join_limiter", Limiter);
            t.Add("name_cleaning", NameCleaning);
            t.Add("name_unique", NameUnique);
            t.Add("version_gate_words", GateWords);
            t.Add("version_gate_matches_contract", GateMatchesContract);
        }

        private static IPAddress RandomAddress(Random rnd)
        {
            byte[] b = new byte[4];
            rnd.NextBytes(b);
            return new IPAddress(b);
        }

        private static IPEndPoint RandomInternet(Random rnd)
        {
            while (true)
            {
                IPAddress a = RandomAddress(rnd);
                if (JoinCodes.IsInternetAddress(a)) return new IPEndPoint(a, Proto.OverlayPortFirst + rnd.Next(Proto.RoomCodePortSpan));
            }
        }

        private static IPEndPoint RandomHomeOrReserved(Random rnd)
        {
            byte[] b = new byte[4];
            rnd.NextBytes(b);
            switch (rnd.Next(11))
            {
                case 0: b[0] = 10; break;
                case 1: b[0] = 172; b[1] = (byte)(16 + rnd.Next(16)); break;
                case 2: b[0] = 192; b[1] = 168; break;
                case 3: b[0] = 127; break;
                case 4: b[0] = 169; b[1] = 254; break;
                case 5: b[0] = 100; b[1] = (byte)(64 + rnd.Next(64)); break;
                case 6: b[0] = 0; if (b[1] == 0 && b[2] == 0 && b[3] == 0) b[3] = 1; break;
                case 7: b[0] = (byte)(224 + rnd.Next(16)); break;
                case 8: b[0] = (byte)(240 + rnd.Next(16)); break;
                case 9: b[0] = 198; b[1] = (byte)(18 + rnd.Next(2)); break;
                default: b[0] = 192; b[1] = 0; b[2] = 0; break;
            }
            return new IPEndPoint(new IPAddress(b), Proto.OverlayPortFirst + rnd.Next(Proto.RoomCodePortSpan));
        }

        /// <summary>What a person might type instead of the code as shown.</summary>
        private static string Messy(string shown, Random rnd)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < shown.Length; i++)
            {
                char c = shown[i];
                if (c == '-')
                {
                    int how = rnd.Next(4);
                    if (how == 0) sb.Append(' ');
                    else if (how == 1) sb.Append(" - ");
                    else if (how == 2) sb.Append('-');
                    continue;
                }
                if (c == '0' && rnd.Next(2) == 0) c = rnd.Next(2) == 0 ? 'O' : 'o';
                else if (c == '1' && rnd.Next(2) == 0) c = "IiLl"[rnd.Next(4)];
                else if (c == 'V' && rnd.Next(2) == 0) c = rnd.Next(2) == 0 ? 'U' : 'u';
                else if (rnd.Next(2) == 0) c = char.ToLowerInvariant(c);
                sb.Append(c);
                if (rnd.Next(12) == 0) sb.Append(' ');
            }
            return (rnd.Next(3) == 0 ? "  " : "") + sb + (rnd.Next(3) == 0 ? "\r\n" : "");
        }

        private static void CodeRoundTrips()
        {
            Random rnd = new Random(20261230);
            for (int i = 0; i < 100000; i++)
            {
                IPEndPoint ep = RandomInternet(rnd);
                int bits = rnd.Next(4096);
                string shown = JoinCodes.MakeCode(ep, bits);
                if (shown == null) Check.Fail("no code for an internet address");
                if (shown.Length != 14 || shown[4] != '-' || shown[9] != '-') Check.Fail("not shown as ABCD-EFGH-JKMN: length " + shown.Length);
                for (int k = 0; k < shown.Length; k++)
                {
                    if (k == 4 || k == 9) continue;
                    if (Base32.Alphabet.IndexOf(shown[k]) < 0) Check.Fail("character outside the alphabet at " + k);
                }
                JoinTarget t;
                string problem;
                string typed = (i % 3 == 0) ? shown : Messy(shown, rnd);
                if (!JoinCodes.TryParse(typed, out t, out problem)) Check.Fail("round trip " + i + " did not parse: " + problem);
                if (t.RoomBits != bits) Check.Fail("round trip " + i + ": room bits");
                if (t.EndPoints.Length != 1 || !t.EndPoints[0].Equals(ep)) Check.Fail("round trip " + i + ": endpoint");
                JoinTarget raw;
                if (!RoomCode.TryDecode(shown, out raw) || raw.RoomBits != bits || !raw.EndPoints[0].Equals(ep)) Check.Fail("contract decoder disagrees at " + i);
            }
            // The worked example of CONTRACTS.md 2.3 comes out of the room's own helper unchanged.
            Check.Equal("XFGV-9Z91-KBXX", JoinCodes.MakeCode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), 0xABC), "worked example");
            Check.IsNull(JoinCodes.MakeCode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 51000), 1), "port outside the code's range: no code");
            Check.IsNull(JoinCodes.MakeCode(null, 1), "unknown internet endpoint: no code");
        }

        private static void CodeTypoRate()
        {
            Random rnd = new Random(77);
            long tried = 0;
            long rawMissed = 0;
            long missed = 0;
            long swapsTried = 0;
            long swapsMissed = 0;
            for (int i = 0; i < 3000; i++)
            {
                string code = RoomCode.Encode(RandomInternet(rnd), rnd.Next(4096));
                for (int pos = 0; pos < code.Length; pos++)
                {
                    for (int v = 0; v < 32; v++)
                    {
                        char wrong = Base32.Alphabet[v];
                        if (wrong == code[pos]) continue;
                        string typo = code.Substring(0, pos) + wrong + code.Substring(pos + 1);
                        tried++;
                        JoinTarget t;
                        string problem;
                        if (RoomCode.TryDecode(typo, out t)) rawMissed++;
                        if (JoinCodes.TryParse(typo, out t, out problem)) missed++;
                    }
                    if (pos + 1 < code.Length && code[pos] != code[pos + 1])
                    {
                        string swapped = code.Substring(0, pos) + code[pos + 1] + code[pos] + code.Substring(pos + 2);
                        swapsTried++;
                        JoinTarget t;
                        string problem;
                        if (JoinCodes.TryParse(swapped, out t, out problem)) swapsMissed++;
                    }
                }
            }
            double rawRate = 100.0 * (tried - rawMissed) / tried;
            double rate = 100.0 * (tried - missed) / tried;
            double swapRate = 100.0 * (swapsTried - swapsMissed) / swapsTried;
            Console.WriteLine("INFO  single wrong character: " + tried + " tried; check bits alone caught "
                + rawRate.ToString("0.0000", CultureInfo.InvariantCulture) + "% (" + rawMissed + " slipped); with the internet-address rule "
                + rate.ToString("0.0000", CultureInfo.InvariantCulture) + "% (" + missed + " slipped).");
            Console.WriteLine("INFO  two neighbouring characters swapped: " + swapsTried + " tried; caught "
                + swapRate.ToString("0.0000", CultureInfo.InvariantCulture) + "% (" + swapsMissed + " slipped).");
            Check.True(rate >= 99.9, "at least 99.9% of single-character typos are caught, measured " + rate.ToString("0.0000", CultureInfo.InvariantCulture));
            Check.True(swapRate >= 99.9, "at least 99.9% of swaps are caught, measured " + swapRate.ToString("0.0000", CultureInfo.InvariantCulture));
            Check.True(missed <= rawMissed, "the address rule never makes it worse");
        }

        private static void CodeNeverPrivate()
        {
            Random rnd = new Random(4242);
            // (a) The room never makes a code for such an address, and never accepts one that was made anyway.
            for (int i = 0; i < 200000; i++)
            {
                IPEndPoint ep = RandomHomeOrReserved(rnd);
                int bits = rnd.Next(4096);
                if (JoinCodes.IsInternetAddress(ep.Address)) Check.Fail("test generator made an internet address");
                if (JoinCodes.CanOfferCode(ep) || JoinCodes.MakeCode(ep, bits) != null) Check.Fail("a code was offered for a home or reserved address");
                string forged = RoomCode.Format(RoomCode.Encode(ep, bits));
                JoinTarget t;
                string problem;
                if (JoinCodes.TryParse(forged, out t, out problem)) Check.Fail("a code decoded to a home or reserved address");
                if (t != null || problem != Texts.BadCode) Check.Fail("refusal of such a code must look like any wrong code");
            }
            // (b) Over the whole address space: accepted exactly when the address is an internet one.
            int refused = 0;
            for (int i = 0; i < 300000; i++)
            {
                IPAddress a = RandomAddress(rnd);
                if (a.Equals(IPAddress.Any)) continue;
                IPEndPoint ep = new IPEndPoint(a, Proto.OverlayPortFirst + rnd.Next(Proto.RoomCodePortSpan));
                JoinTarget t;
                string problem;
                bool ok = JoinCodes.TryParse(RoomCode.Encode(ep, rnd.Next(4096)), out t, out problem);
                if (ok != JoinCodes.IsInternetAddress(a)) Check.Fail("accepted and internet-address disagree");
                if (!ok) refused++;
            }
            Check.True(refused > 30000, "the sweep did meet home and reserved addresses (" + refused + ")");

            // (c) A code made without an internet address carries no address at all.
            JoinTarget home;
            string none;
            Check.True(JoinCodes.TryParse(RoomCode.Encode(new IPEndPoint(IPAddress.Any, 47820), 9), out home, out none), "home-network-only code parses");
            Check.Equal(0, home.EndPoints.Length, "and has no endpoint");

            // (d) The invite is the only way to carry a home-network address.
            IPEndPoint lan = new IPEndPoint(IPAddress.Parse("192.168.1.20"), 47820);
            IPEndPoint pub = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820);
            JoinTarget viaInvite;
            Check.True(JoinCodes.TryParse(JoinCodes.MakeInvite(pub, new IPEndPoint[] { lan }, 7), out viaInvite, out none), "invite parses");
            Check.Equal(2, viaInvite.EndPoints.Length, "invite endpoints");
            Check.True(viaInvite.EndPoints[0].Equals(pub) && viaInvite.EndPoints[1].Equals(lan), "internet first, then home network");
            Check.True(JoinCodes.HasHomeNetworkEndPoint(viaInvite), "seen as carrying a home-network endpoint");
            // A home-network address offered as the "internet" endpoint is left out of the invite's first place.
            JoinTarget onlyLan;
            Check.True(JoinCodes.TryParse(JoinCodes.MakeInvite(lan, new IPEndPoint[] { lan }, 7), out onlyLan, out none), "home-only invite parses");
            Check.Equal(1, onlyLan.EndPoints.Length, "home-only invite has one endpoint");
            // Reserved addresses are dropped even from an invite.
            string odd = Invite.Encode(7, pub, new IPEndPoint[] { new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), new IPEndPoint(IPAddress.Parse("255.255.255.255"), 47820), lan });
            JoinTarget cleaned;
            Check.True(JoinCodes.TryParse(odd, out cleaned, out none), "odd invite parses");
            Check.Equal(2, cleaned.EndPoints.Length, "multicast and broadcast endpoints dropped");
        }

        private static void CodeRandomText()
        {
            Random rnd = new Random(99);
            char[] buf = new char[12];
            int accepted = 0;
            for (int i = 0; i < 1000000; i++)
            {
                for (int k = 0; k < 12; k++) buf[k] = Base32.Alphabet[rnd.Next(32)];
                JoinTarget t;
                string problem;
                if (!JoinCodes.TryParse(new string(buf), out t, out problem)) continue;
                accepted++;
                for (int k = 0; k < t.EndPoints.Length; k++)
                {
                    if (!JoinCodes.IsInternetAddress(t.EndPoints[k].Address)) Check.Fail("random text gave a home or reserved address");
                }
            }
            Console.WriteLine("INFO  1000000 random 12-character texts: " + accepted + " accepted as a code (about 1 in 4096 expected, fewer with the address rule).");
            Check.True(accepted < 400, "random text is almost never a code (" + accepted + ")");
            JoinTarget n;
            string p;
            Check.False(JoinCodes.TryParse("", out n, out p), "empty");
            Check.Equal(Texts.EnterCode, p, "empty text asks for a code");
            Check.False(JoinCodes.TryParse("ABCD-EFGH", out n, out p), "too short");
            Check.Equal(Texts.BadCode, p, "short text is a wrong code");
            Check.False(JoinCodes.TryParse("DDO1:0000", out n, out p), "damaged invite");
            Check.Equal(Texts.BadInvite, p, "damaged invite says so");
        }

        private static void InviteRoundTrips()
        {
            Random rnd = new Random(31337);
            for (int i = 0; i < 20000; i++)
            {
                int bits = rnd.Next(4096);
                IPEndPoint pub = rnd.Next(5) == 0 ? null : new IPEndPoint(RandomInternet(rnd).Address, 1024 + rnd.Next(60000));
                List<IPEndPoint> lans = new List<IPEndPoint>();
                int n = rnd.Next(5);
                for (int k = 0; k < n; k++)
                {
                    IPEndPoint lan = new IPEndPoint(new IPAddress(new byte[] { 192, 168, (byte)rnd.Next(256), (byte)(1 + rnd.Next(254)) }), 47820 + rnd.Next(10));
                    if (!lans.Contains(lan)) lans.Add(lan);
                }
                string invite = JoinCodes.MakeInvite(pub, lans.ToArray(), bits);
                if (!invite.StartsWith("DDO1:", StringComparison.Ordinal)) Check.Fail("invite prefix");
                string typed = invite;
                if (i % 2 == 1)
                {
                    typed = " ddo1:" + invite.Substring(5).ToLowerInvariant().Replace("0", "o");
                    typed = typed.Insert(typed.Length / 2, "\r\n") + " ";
                }
                JoinTarget t;
                string problem;
                if (!JoinCodes.TryParse(typed, out t, out problem)) Check.Fail("invite " + i + " did not parse: " + problem);
                if (t.RoomBits != bits) Check.Fail("invite " + i + ": room bits");
                int want = lans.Count + (pub == null ? 0 : 1);
                if (t.EndPoints.Length != want) Check.Fail("invite " + i + ": endpoint count " + t.EndPoints.Length + " instead of " + want);
                int at = 0;
                if (pub != null && !t.EndPoints[at++].Equals(pub)) Check.Fail("invite " + i + ": internet endpoint");
                for (int k = 0; k < lans.Count; k++)
                {
                    if (!t.EndPoints[at++].Equals(lans[k])) Check.Fail("invite " + i + ": home-network endpoint " + k);
                }
            }
        }

        private static void InviteTypos()
        {
            Random rnd = new Random(5);
            long tried = 0;
            long missed = 0;
            for (int i = 0; i < 300; i++)
            {
                IPEndPoint pub = RandomInternet(rnd);
                IPEndPoint lan = new IPEndPoint(IPAddress.Parse("192.168.1." + (1 + rnd.Next(250))), 47820);
                int bits = rnd.Next(4096);
                string invite = JoinCodes.MakeInvite(pub, new IPEndPoint[] { lan }, bits);
                for (int pos = 5; pos < invite.Length; pos++)
                {
                    for (int v = 0; v < 32; v++)
                    {
                        char wrong = Base32.Alphabet[v];
                        if (wrong == invite[pos]) continue;
                        string typo = invite.Substring(0, pos) + wrong + invite.Substring(pos + 1);
                        tried++;
                        JoinTarget t;
                        string problem;
                        if (!JoinCodes.TryParse(typo, out t, out problem)) continue;
                        // Accepted: only acceptable if it still says exactly the same thing (unused padding bits of the last character).
                        bool same = t.RoomBits == bits && t.EndPoints.Length == 2 && t.EndPoints[0].Equals(pub) && t.EndPoints[1].Equals(lan);
                        if (!same) missed++;
                    }
                }
            }
            Console.WriteLine("INFO  invite, single wrong character: " + tried + " tried, " + missed + " accepted with different contents.");
            Check.Equal(0L, missed, "a single wrong character never changes what an invite says");
        }

        private static void Limiter()
        {
            JoinLimiter l = new JoinLimiter();
            IPAddress a = IPAddress.Parse("203.0.113.9");
            IPAddress b = IPAddress.Parse("203.0.113.10");
            for (int i = 0; i < RoomTimings.JoinsPerAddress; i++) Check.True(l.Allow(a, 1000 + i * 10), "attempt " + (i + 1) + " allowed");
            long bannedAt = 1000 + RoomTimings.JoinsPerAddress * 10;
            Check.False(l.Allow(a, bannedAt), "one more is refused");
            Check.True(l.Allow(b, bannedAt), "another address is not affected");
            Check.False(l.Allow(a, bannedAt + Proto.HelloBanMs - 1), "still refused just before the ban ends");
            Check.True(l.Allow(a, bannedAt + Proto.HelloBanMs), "allowed again after the ban");
            // Spread out, it never trips.
            JoinLimiter slow = new JoinLimiter();
            for (int i = 0; i < 200; i++) Check.True(slow.Allow(a, i * 1000L), "one a second is fine");
            // A null address is one bucket, not a crash.
            Check.True(new JoinLimiter().Allow(null, 0), "null address");
            // It does not grow without bound.
            JoinLimiter many = new JoinLimiter();
            for (int i = 0; i < 5000; i++) many.Allow(new IPAddress(new byte[] { 198, 51, (byte)(i >> 8), (byte)i }), i);
            Check.True(many.Count <= RoomTimings.LimiterMaxAddresses, "bounded (" + many.Count + ")");
            many.Forget(10000000);
            Check.Equal(0, many.Count, "quiet addresses are forgotten");
        }

        private static void NameCleaning()
        {
            Check.Equal("Ben", NameRules.Clean("  Ben  "), "trim");
            Check.Equal("Player", NameRules.Clean(null), "null");
            Check.Equal("Player", NameRules.Clean("   "), "blank");
            Check.Equal("Player", NameRules.Clean("<>&"), "only markup");
            Check.Equal("bBen/b", NameRules.Clean("<b>Ben</b>"), "tags lose their brackets");
            Check.Equal("urlx/url", NameRules.Clean("[url]x[/url]"), "square brackets");
            Check.Equal("quoted", NameRules.Clean("\"quoted\""), "quotes");
            Check.Equal("ABC", NameRules.Clean("A\u0000B\u0007C"), "control characters");
            Check.Equal("Ann Lee", NameRules.Clean("Ann \t \r\n  Lee"), "white space runs become one space");
            Check.Equal("evil", NameRules.Clean("\u202Eevil\u200B\uFEFF"), "invisible direction marks");
            Check.Equal("Zo\u00EB", NameRules.Clean("Zo\u00EB"), "letters with accents stay");
            Check.Equal("D'Angelo_99", NameRules.Clean("D'Angelo_99"), "apostrophe and underscore stay");
            Check.Equal("Hi", NameRules.Clean("Hi\uD83D\uDE00"), "emoji pairs are dropped");
            Check.Equal(20, NameRules.Clean("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789").Length, "20 characters at most");
            Check.Equal(20, NameRules.Clean(new string('x', 5000)).Length, "a huge name is cut");

            Random rnd = new Random(8);
            string pool = "aB3 <>&[]{}\\`|\"'_-\t\n\u0000\u200B\u202E\uFEFF\u00E9\u3042\uD83D\uDE00\u2028 ";
            for (int i = 0; i < 5000; i++)
            {
                StringBuilder sb = new StringBuilder();
                int n = rnd.Next(40);
                for (int k = 0; k < n; k++) sb.Append(pool[rnd.Next(pool.Length)]);
                string once = NameRules.Clean(sb.ToString());
                if (once.Length == 0 || once.Length > Proto.MaxNameLength) Check.Fail("length rule broken");
                if (once != once.Trim()) Check.Fail("not trimmed");
                if (once.IndexOfAny("<>&[]{}\\`|\"".ToCharArray()) >= 0) Check.Fail("markup survived");
                if (NameRules.Clean(once) != once) Check.Fail("cleaning twice changes the name");
                if (Texts.CleanName(once) != once) Check.Fail("the shared cleaner would change it again, so host and guests would disagree");
            }
        }

        private static void NameUnique()
        {
            List<string> taken = new List<string>();
            taken.Add("Ben");
            Check.Equal("Ann", NameRules.Unique("Ann", taken), "free name");
            Check.Equal("ben (2)", NameRules.Unique("ben", taken), "same name, other case");
            taken.Add("Ben (2)");
            Check.Equal("Ben (3)", NameRules.Unique("Ben", taken), "third");
            string twenty = "ABCDEFGHIJKLMNOPQRST";
            taken.Add(twenty);
            string second = NameRules.Unique(twenty, taken);
            Check.Equal("ABCDEFGHIJKLMNOP (2)", second, "long name keeps room for the number");
            Check.True(second.Length <= Proto.MaxNameLength, "still at most 20");
            Check.Equal(second, Texts.CleanName(second), "and stable under the shared cleaner");
            // Eight identical names all come out different.
            List<string> room = new List<string>();
            for (int i = 0; i < 8; i++) room.Add(NameRules.Unique("Player", room));
            for (int i = 0; i < 8; i++)
            {
                for (int j = i + 1; j < 8; j++) Check.NotEqual(room[i].ToLowerInvariant(), room[j].ToLowerInvariant(), "names differ");
            }
        }

        private static JsonObject Hello(BuildFingerprint b)
        {
            return new JsonObject().Set("proto", b.Protocol).Set("app", b.AppVersion).Set("name", "Guest")
                .Set("build", b.BuildToJson()).Set("dolphin", b.DolphinToJson()).Set("lan", new JsonArray());
        }

        private static void GateWords()
        {
            BuildFingerprint host = World.Build();

            GateVerdict ok = VersionGate.Judge(host, Hello(World.Build()));
            Check.IsNull(ok.Code, "same build may join");
            Check.False(ok.DolphinDiffers, "same Dolphin");

            BuildFingerprint d = World.Build();
            d.DolphinSha1 = "ffffffffffffffffffffffffffffffffffffffff";
            GateVerdict warn = VersionGate.Judge(host, Hello(d));
            Check.IsNull(warn.Code, "another Dolphin build is not a refusal");
            Check.True(warn.DolphinDiffers, "but it is flagged");

            BuildFingerprint p = World.Build();
            p.Protocol = 4;
            GateVerdict v = VersionGate.Judge(host, Hello(p));
            Check.Equal(RefuseCode.Version, v.Code, "protocol");
            Check.Contains(v.Text, Texts.RefusedVersion, "version text starts with the shared sentence");
            Check.Contains(v.Text, "host's is version 2", "names the host's version");
            Check.Contains(v.Text, "yours is version 4", "names the guest's version");
            Check.Contains(v.Text, "The host needs the newer", "says who must update");

            BuildFingerprint g = World.Build();
            g.Game = "GM4P01";
            v = VersionGate.Judge(host, Hello(g));
            Check.Equal(RefuseCode.Build, v.Code, "game");
            Check.Contains(v.Text, Texts.RefusedBuild, "build text starts with the shared sentence");
            Check.Contains(v.Text, "the game (the host has GM4E01, you have GM4P01)", "names the game");

            BuildFingerprint r = World.Build();
            r.Rev = 1;
            v = VersionGate.Judge(host, Hello(r));
            Check.Equal(RefuseCode.Build, v.Code, "revision");
            Check.Contains(v.Text, "the game revision (the host has 0, you have 1)", "names the revision");

            BuildFingerprint pv = World.Build();
            pv.PatchVersion = "1.1.0";
            v = VersionGate.Judge(host, Hello(pv));
            Check.Equal(RefuseCode.Build, v.Code, "patch version");
            Check.Contains(v.Text, "the online patch version (the host has 1.0.0, you have 1.1.0)", "names the patch version");

            BuildFingerprint dol = World.Build();
            dol.DolSha1 = "9999999999999999999999999999999999999999";
            v = VersionGate.Judge(host, Hello(dol));
            Check.Equal(RefuseCode.Build, v.Code, "main.dol");
            Check.Contains(v.Text, "main.dol", "names the file");
            Check.Contains(v.Text, "01234567", "host's short fingerprint");
            Check.Contains(v.Text, "99999999", "guest's short fingerprint");
            Check.False(v.Text.Contains(host.DolSha1), "never the whole hash");
            Check.Contains(v.LogWords, "patched main.dol", "log words");

            BuildFingerprint two = World.Build();
            two.PatchVersion = "0.9.0";
            two.DolSha1 = "";
            v = VersionGate.Judge(host, Hello(two));
            Check.Contains(v.Text, "online patch version", "both differences listed (1)");
            Check.Contains(v.Text, "yours is missing", "both differences listed (2)");
            Check.True(v.Text.Length <= RoomTimings.MaxRefuseTextChars, "capped");

            Check.Equal(RefuseCode.Version, VersionGate.Judge(host, null).Code, "unreadable hello");
            Check.Equal(RefuseCode.Version, VersionGate.Judge(host, new JsonObject()).Code, "empty hello has no protocol number");
            Check.Equal(RefuseCode.Build, VersionGate.Judge(host, new JsonObject().Set("proto", Proto.ProtocolVersion)).Code, "hello without a build part");

            // A guest's nasty version words come back cleaned.
            BuildFingerprint nasty = World.Build();
            nasty.PatchVersion = "<script>alert(1)</script>\r\n" + new string('z', 500);
            v = VersionGate.Judge(host, Hello(nasty));
            Check.False(v.Text.Contains("<"), "no markup echoed");
            Check.True(v.Text.Length <= RoomTimings.MaxRefuseTextChars, "long words capped");

            // What the guest shows.
            Check.Equal(Texts.RefusedFull, VersionGate.GuestText(RefuseCode.Full, "anything the host says", 1, 1), "own words for a known code");
            Check.Equal(Texts.RefusedClosed, VersionGate.GuestText(RefuseCode.Closed, null, 1, 1), "closed");
            Check.Equal(Texts.BadCode, VersionGate.GuestText(RefuseCode.BadCode, "", 1, 1), "badcode");
            Check.Equal(Texts.RefusedRate, VersionGate.GuestText(RefuseCode.Rate, "", 1, 1), "rate");
            string gv = VersionGate.GuestText(RefuseCode.Version, "", 3, 1);
            Check.Contains(gv, "host's is version 3 and yours is version 1", "guest names both versions itself");
            Check.Contains(gv, "You need the newer", "and who must update");
            Check.Equal(Texts.RefusedVersion, VersionGate.GuestText(RefuseCode.Version, "", 0, 1), "version unknown: just the sentence");
            string hostBuildText = VersionGate.Judge(host, Hello(pv)).Text;
            Check.Equal(hostBuildText, VersionGate.GuestText(RefuseCode.Build, hostBuildText, 1, 1), "the host's list of differences is kept");
            Check.Equal(Texts.RefusedBuild, VersionGate.GuestText(RefuseCode.Build, "Totally different words", 1, 1), "foreign words are not trusted over our own");
            Check.Equal("New reason from a newer host.", VersionGate.GuestText("future", "New reason\u0000 from a newer host.\r\n", 1, 1), "unknown code falls back to the host's words, cleaned");
            Check.Equal(RoomWords.CouldNotJoin, VersionGate.GuestText("future", "", 1, 1), "unknown code and no words");
            Check.True(VersionGate.GuestText("future", new string('a', 5000), 1, 1).Length <= RoomTimings.MaxRefuseTextChars, "host words capped");
        }

        private static void GateMatchesContract()
        {
            Random rnd = new Random(12);
            BuildFingerprint host = World.Build();
            for (int i = 0; i < 2000; i++)
            {
                BuildFingerprint g = World.Build();
                if (rnd.Next(4) == 0) g.Protocol = 1 + rnd.Next(3);
                if (rnd.Next(4) == 0) g.Game = rnd.Next(2) == 0 ? "GM4P01" : "";
                if (rnd.Next(4) == 0) g.Rev = rnd.Next(3);
                if (rnd.Next(4) == 0) g.PatchVersion = rnd.Next(2) == 0 ? "1.0.1" : "1.0.0";
                if (rnd.Next(4) == 0) g.DolSha1 = rnd.Next(2) == 0 ? host.DolSha1.ToUpperInvariant() : "00";
                if (rnd.Next(4) == 0) g.DolphinSha1 = "1234";
                GateVerdict v = VersionGate.Judge(host, Hello(g));
                string want = BuildFingerprint.GateCode(host, g);
                if (v.Code != want) Check.Fail("verdict " + (v.Code ?? "ok") + " but the contract says " + (want ?? "ok"));
                if (want == null && v.Text != null) Check.Fail("allowed, yet there is a refusal text");
                if (want != null && string.IsNullOrEmpty(v.Text)) Check.Fail("refused without words");
                if (want == RefuseCode.Build && !v.Text.Contains("What differs:")) Check.Fail("a build refusal must name what differs");
            }
        }
    }
}
