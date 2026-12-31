using System;
using System.Net;
using System.Text;

namespace Ddo.Contracts.SelfTest
{
    /// <summary>
    /// Self-test of the shared contracts. Also the pattern every package follows: a SelfTest folder
    /// with class Ddo.[Package].SelfTest.Program and  static int Main(string[] args)  that returns
    /// TestRunner.Run(args).   Extra argument "-examples" prints the worked examples used in CONTRACTS.md.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args != null && Array.IndexOf(args, "-examples") >= 0)
            {
                PrintExamples();
                return 0;
            }

            TestRunner t = new TestRunner("contracts");
            t.Add("json_round_trip", JsonRoundTrip);
            t.Add("json_rejects_garbage", JsonRejectsGarbage);
            t.Add("json_getters_never_throw", JsonGetters);
            t.Add("base32_and_crc", Base32AndCrc);
            t.Add("room_code_round_trip", RoomCodeRoundTrip);
            t.Add("room_code_worked_example", RoomCodeWorkedExample);
            t.Add("room_code_forgiving_input", RoomCodeForgiving);
            t.Add("room_code_catches_typos", RoomCodeCatchesTypos);
            t.Add("room_code_home_network_only", RoomCodeHomeOnly);
            t.Add("invite_round_trip", InviteRoundTrip);
            t.Add("invite_rejects_damage", InviteRejectsDamage);
            t.Add("join_text", JoinTextParses);
            t.Add("slot_addresses", SlotAddresses);
            t.Add("slot_table", SlotTableWorks);
            t.Add("stage_and_path_wire_names", WireNames);
            t.Add("hkdf_rfc5869_case_1", HkdfVector);
            t.Add("pair_keys_differ_by_direction_and_epoch", PairKeysDiffer);
            t.Add("seal_open_round_trip", SealOpen);
            t.Add("seal_worked_example", SealWorkedExample);
            t.Add("snapshot_json_round_trip", SnapshotRoundTrip);
            t.Add("snapshot_pair_rules", SnapshotPairRules);
            t.Add("fingerprint_gate", FingerprintGate);
            t.Add("clean_name", CleanName);
            t.Add("fake_clock", FakeClockWorks);
            t.Add("memory_log", MemoryLogWorks);
            t.Add("net_text_never_shows_addresses", NetTextWorks);
            t.Add("check_helpers", CheckHelpers);
            return t.Run(args);
        }

        private static void JsonRoundTrip()
        {
            JsonObject o = new JsonObject()
                .Set("t", "room")
                .Set("n", 42)
                .Set("big", 1234567890123L)
                .Set("neg", -7)
                .Set("pi", 3.5)
                .Set("yes", true)
                .Set("nothing", null)
                .Set("text", "line1\nline2 \"quoted\" back\\slash \u00e9 \u0001")
                .Set("list", new JsonArray().Append(1).Append("two").Append(new JsonObject().Set("k", false)));
            string text = Json.Write(o);
            JsonObject back = Json.ParseObject(text);
            Check.Equal(text, Json.Write(back), "write/parse/write is stable");
            Check.Equal("room", back.GetString("t", null), "string");
            Check.Equal(42, back.GetInt("n", 0), "int");
            Check.Equal(1234567890123L, back.GetLong("big", 0), "long");
            Check.Equal(-7, back.GetInt("neg", 0), "negative");
            Check.Equal(3.5, back.GetDouble("pi", 0), "double");
            Check.True(back.GetBool("yes", false), "bool");
            Check.True(back.Has("nothing"), "null key present");
            Check.IsNull(back.Get("nothing"), "null value");
            Check.Equal("line1\nline2 \"quoted\" back\\slash \u00e9 \u0001", back.GetString("text", null), "escapes");
            Check.Equal(3, back.GetArray("list").Count, "array length");
            Check.False(back.GetArray("list").GetObject(2).GetBool("k", true), "nested object");
            Check.Equal("{\"a\":1,\"b\":[true,null]}", Json.Write(Json.Parse(" { \"a\" : 1 , \"b\" : [ true , null ] } ")), "compact, ordered");
            Check.Equal("t", back.Keys[0], "key order kept");
        }

        private static void JsonRejectsGarbage()
        {
            JsonObject o;
            Check.False(Json.TryParseObject("", out o), "empty");
            Check.False(Json.TryParseObject("{", out o), "unterminated");
            Check.False(Json.TryParseObject("[1,2]", out o), "array is not an object");
            Check.False(Json.TryParseObject("{\"a\":1} trailing", out o), "trailing text");
            Check.False(Json.TryParseObject("{\"a\":tru}", out o), "bad literal");
            Check.False(Json.TryParseObject(null, out o), "null");
            Check.Throws<JsonException>(delegate { Json.Parse("{\"a\":\"unterminated}"); }, "unterminated string");
            StringBuilder deep = new StringBuilder();
            for (int i = 0; i < 100; i++) deep.Append('[');
            Check.Throws<JsonException>(delegate { Json.Parse(deep.ToString()); }, "too deep");
        }

        private static void JsonGetters()
        {
            JsonObject o = Json.ParseObject("{\"s\":\"x\",\"n\":5,\"f\":2.0,\"huge\":99999999999}");
            Check.Equal(9, o.GetInt("missing", 9), "missing int");
            Check.Equal(9, o.GetInt("s", 9), "wrong type int");
            Check.Equal("d", o.GetString("n", "d"), "wrong type string");
            Check.Equal(2, o.GetInt("f", 0), "whole double as int");
            Check.Equal(-1, o.GetInt("huge", -1), "out of int range gives fallback");
            Check.IsNull(o.GetObject("s"), "not an object");
            Check.IsNull(o.GetArray("missing"), "missing array");
        }

        private static void Base32AndCrc()
        {
            Check.Equal(0x29B1, Bytes.Crc16(Encoding.ASCII.GetBytes("123456789"), 0, 9), "CRC-16/CCITT-FALSE check value");
            for (int n = 1; n <= 40; n++)
            {
                byte[] data = new byte[n];
                for (int i = 0; i < n; i++) data[i] = (byte)(i * 37 + n);
                Check.BytesEqual(data, Base32.Decode(Base32.Encode(data)), "base32 round trip, " + n + " bytes");
            }
            Check.Equal(0, Base32.ValueOf('o'), "o reads as 0");
            Check.Equal(1, Base32.ValueOf('L'), "L reads as 1");
            Check.Equal(1, Base32.ValueOf('i'), "i reads as 1");
            Check.Equal(Base32.ValueOf('V'), Base32.ValueOf('u'), "u reads as V");
            Check.Equal(-1, Base32.ValueOf('-'), "dash is not a code character");
            Check.BytesEqual(new byte[] { 0xde, 0xad, 0xbe, 0xef }, Bytes.FromHex("DE:AD be-ef"), "hex");
            Check.Equal("deadbeef", Bytes.ToHex(new byte[] { 0xde, 0xad, 0xbe, 0xef }), "hex text");
        }

        private static void RoomCodeRoundTrip()
        {
            Random rnd = new Random(12345);
            for (int i = 0; i < 2000; i++)
            {
                byte[] ip = new byte[4];
                rnd.NextBytes(ip);
                if (ip[0] == 0 && ip[1] == 0 && ip[2] == 0 && ip[3] == 0) ip[3] = 1;
                int port = Proto.OverlayPortFirst + rnd.Next(Proto.RoomCodePortSpan);
                int bits = rnd.Next(4096);
                IPEndPoint ep = new IPEndPoint(new IPAddress(ip), port);
                string code = RoomCode.Encode(ep, bits);
                Check.Equal(12, code.Length, "length");
                JoinTarget t;
                Check.True(RoomCode.TryDecode(RoomCode.Format(code), out t), "decodes");
                Check.Equal(bits, t.RoomBits, "room bits");
                Check.Equal(1, t.EndPoints.Length, "one endpoint");
                Check.Equal(ep, t.EndPoints[0], "endpoint");
            }
            Check.False(RoomCode.CanEncode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 51000)), "port outside the code's range");
            Check.False(RoomCode.CanEncode(null), "null");
            Check.Throws<ArgumentException>(delegate { RoomCode.Encode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 40000), 1); }, "encode refuses");
        }

        // The example printed in CONTRACTS.md section 2.3. If this test fails the document is wrong.
        private const string ExampleCode = "XFGV-9Z91-KBXX";
        private const string ExampleInvite = "DDO1:045BR0PB01RGBEPCR2M0255TSG71A";

        private static void RoomCodeWorkedExample()
        {
            string code = RoomCode.Encode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), 0xABC);
            JoinTarget t;
            Check.True(RoomCode.TryDecode(code, out t), "example decodes");
            Check.Equal(0xABC, t.RoomBits, "example room bits");
            Check.Equal("203.0.113.5", t.EndPoints[0].Address.ToString(), "example address");
            Check.Equal(47820, t.EndPoints[0].Port, "example port");
            Check.Equal(ExampleCode, RoomCode.Format(code), "matches CONTRACTS.md");
            Check.Equal(ExampleInvite, Invite.Encode(0xABC, new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820),
                new IPEndPoint[] { new IPEndPoint(IPAddress.Parse("192.168.1.20"), 47820) }), "invite matches CONTRACTS.md");
        }

        private static void RoomCodeForgiving()
        {
            string code = RoomCode.Encode(new IPEndPoint(IPAddress.Parse("198.51.100.77"), 47823), 77);
            string shown = RoomCode.Format(code);
            Check.Equal(14, shown.Length, "ABCD-EFGH-JKMN shape");
            Check.Equal('-', shown[4], "dash 1");
            Check.Equal('-', shown[9], "dash 2");
            string messy = "  " + shown.ToLowerInvariant().Replace("-", " - ").Replace('0', 'o').Replace('1', 'l').Replace('v', 'u') + " \r\n";
            JoinTarget t;
            Check.True(RoomCode.TryDecode(messy, out t), "messy input decodes");
            Check.Equal(77, t.RoomBits, "bits");
            Check.Equal(47823, t.EndPoints[0].Port, "port");
            Check.Equal("ABCD-EF", RoomCode.Format("abcdef"), "partial input is grouped while typing");
            Check.Equal("0011V", RoomCode.Normalize("o0iLu"), "substitutions");
        }

        private static void RoomCodeCatchesTypos()
        {
            string code = RoomCode.Encode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), 0xABC);
            int tried = 0;
            int slipped = 0;
            for (int pos = 0; pos < code.Length; pos++)
            {
                for (int v = 0; v < 32; v++)
                {
                    char c = Base32.Alphabet[v];
                    if (c == code[pos]) continue;
                    string wrong = code.Substring(0, pos) + c + code.Substring(pos + 1);
                    JoinTarget t;
                    tried++;
                    if (RoomCode.TryDecode(wrong, out t)) slipped++;
                }
            }
            Check.Equal(372, tried, "every single-character mistake tried");
            Check.True(slipped <= 2, "single-character mistakes that slipped through: " + slipped + " of " + tried);
            JoinTarget none;
            Check.False(RoomCode.TryDecode("0000-0000-0000", out none), "all zeros is not a code");
            Check.False(RoomCode.TryDecode(code.Substring(1), out none), "too short");
            Check.False(RoomCode.TryDecode(code + "A", out none), "too long");
            Check.False(RoomCode.TryDecode(null, out none), "null");
        }

        private static void RoomCodeHomeOnly()
        {
            string code = RoomCode.Encode(new IPEndPoint(IPAddress.Any, 47820), 5);
            JoinTarget t;
            Check.True(RoomCode.TryDecode(code, out t), "decodes");
            Check.Equal(0, t.EndPoints.Length, "no internet endpoint");
            Check.Equal(5, t.RoomBits, "bits");
        }

        private static void InviteRoundTrip()
        {
            IPEndPoint pub = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 51234);
            IPEndPoint lan1 = new IPEndPoint(IPAddress.Parse("192.168.1.20"), 47821);
            IPEndPoint lan2 = new IPEndPoint(IPAddress.Parse("10.0.0.7"), 47821);
            string invite = Invite.Encode(0x123, pub, new IPEndPoint[] { lan1, lan2 });
            Check.True(invite.StartsWith("DDO1:", StringComparison.Ordinal), "prefix");
            JoinTarget t;
            Check.True(Invite.TryDecode(invite, out t), "decodes");
            Check.Equal(0x123, t.RoomBits, "bits");
            Check.Equal(3, t.EndPoints.Length, "three endpoints");
            Check.Equal(pub, t.EndPoints[0], "internet endpoint first");
            Check.Equal(lan1, t.EndPoints[1], "lan 1");
            Check.Equal(lan2, t.EndPoints[2], "lan 2");

            string messy = " ddo1:" + invite.Substring(5).ToLowerInvariant().Insert(10, "\r\n").Insert(4, " ") + "\n";
            Check.True(Invite.TryDecode(messy, out t), "lower case with line breaks decodes");
            Check.Equal(3, t.EndPoints.Length, "still three");

            string homeOnly = Invite.Encode(9, null, new IPEndPoint[] { lan1 });
            Check.True(Invite.TryDecode(homeOnly, out t), "home-only invite decodes");
            Check.Equal(1, t.EndPoints.Length, "unknown internet endpoint is left out");
            Check.Equal(lan1, t.EndPoints[0], "lan endpoint");
        }

        private static void InviteRejectsDamage()
        {
            string invite = Invite.Encode(0x123, new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), null);
            JoinTarget t;
            char last = invite[invite.Length - 3];
            char other = last == 'A' ? 'B' : 'A';
            string damaged = invite.Substring(0, invite.Length - 3) + other + invite.Substring(invite.Length - 2);
            Check.False(Invite.TryDecode(damaged, out t), "one wrong character");
            Check.False(Invite.TryDecode(invite.Substring(0, invite.Length - 4), out t), "cut short");
            Check.False(Invite.TryDecode("DDO2:" + invite.Substring(5), out t), "other prefix");
            Check.False(Invite.TryDecode("", out t), "empty");
            Check.False(Invite.LooksLikeInvite("ABCD-EFGH-JKMN"), "a room code is not an invite");
        }

        private static void JoinTextParses()
        {
            JoinTarget t;
            string problem;
            string code = RoomCode.Format(RoomCode.Encode(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), 1));
            Check.True(JoinText.TryParse(code, out t, out problem), "code");
            Check.IsNull(problem, "no problem");
            string invite = Invite.Encode(1, new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), null);
            Check.True(JoinText.TryParse(invite, out t, out problem), "invite");
            Check.False(JoinText.TryParse("hello there", out t, out problem), "nonsense");
            Check.Equal(Texts.BadCode, problem, "bad code text");
            Check.False(JoinText.TryParse("   ", out t, out problem), "blank");
            Check.Equal(Texts.EnterCode, problem, "blank text");
            Check.False(JoinText.TryParse("DDO1:ZZZZ", out t, out problem), "bad invite");
            Check.Equal(Texts.BadInvite, problem, "bad invite text");

            // Twelve typed characters never make this PC send to a home-network or reserved address
            // (CONTRACTS.md 2.5). The code itself is well formed - the check bits are right.
            string[] notInternet = { "192.168.1.20", "10.0.0.7", "172.16.5.5", "127.0.0.1", "169.254.3.3", "100.64.0.9", "224.0.0.251", "255.255.255.255", "198.18.0.1" };
            for (int i = 0; i < notInternet.Length; i++)
            {
                IPEndPoint ep = new IPEndPoint(IPAddress.Parse(notInternet[i]), 47820);
                string typed = RoomCode.Format(RoomCode.Encode(ep, 77));
                JoinTarget raw;
                Check.True(RoomCode.TryDecode(typed, out raw), "well formed code for " + notInternet[i]);
                Check.False(JoinText.TryParse(typed, out t, out problem), "typed code for " + notInternet[i] + " is refused");
                Check.Equal(Texts.BadCode, problem, "refused as a bad code");
                Check.IsNull(t, "no target handed out");
                Check.False(NetText.IsInternet(ep.Address), notInternet[i] + " is not an internet address");
                // The long invite may carry it: invites are how home-network rooms are shared.
                Check.True(JoinText.TryParse(Invite.Encode(77, null, new IPEndPoint[] { ep }), out t, out problem) || i >= 5, "invite for " + notInternet[i]);
            }
            string[] internet = { "203.0.113.5", "8.8.8.8", "1.1.1.1", "172.32.0.1", "192.169.0.1", "100.128.0.1", "223.255.255.1" };
            for (int i = 0; i < internet.Length; i++)
            {
                Check.True(NetText.IsInternet(IPAddress.Parse(internet[i])), internet[i] + " is an internet address");
                Check.True(JoinText.TryParse(RoomCode.Format(RoomCode.Encode(new IPEndPoint(IPAddress.Parse(internet[i]), 47835), 5)), out t, out problem), "typed code for " + internet[i]);
            }
            // The all-zero address is how a code says "no internet address: look on the home network".
            Check.True(JoinText.TryParse(RoomCode.Format(RoomCode.Encode(new IPEndPoint(IPAddress.Any, 47820), 9)), out t, out problem), "home-network-only code");
            Check.Equal(0, t.EndPoints.Length, "it names no address at all");
            Check.False(NetText.IsInternet(IPAddress.Any), "0.0.0.0 is not an internet address");
            Check.False(NetText.IsInternet(null), "null is not an internet address");
            Check.False(NetText.IsInternet(IPAddress.IPv6Loopback), "IPv6 is not handled");
        }

        private static void SlotAddresses()
        {
            Check.Equal("00:09:bf:77:01:01", SlotAddress.MacText(0), "slot 0 mac");
            Check.Equal("00:09:bf:77:01:08", SlotAddress.MacText(7), "slot 7 mac");
            Check.Equal("10.77.1.3", SlotAddress.IpText(2), "slot 2 ip");
            Check.BytesEqual(new byte[] { 0, 9, 0xbf, 0x77, 1, 5 }, SlotAddress.Mac(4), "mac bytes");
            Check.BytesEqual(new byte[] { 10, 77, 1, 5 }, SlotAddress.Ip(4), "ip bytes");
            for (int s = 0; s < 8; s++)
            {
                Check.Equal(s, SlotAddress.SlotOfMac(SlotAddress.Mac(s), 0), "slot of mac");
                Check.Equal(s, SlotAddress.SlotOfIp(SlotAddress.Ip(s), 0), "slot of ip");
            }
            Check.Equal(-1, SlotAddress.SlotOfMac(SlotAddress.GatewayMac(), 0), "gateway is not a slot");
            Check.Equal(-1, SlotAddress.SlotOfIp(SlotAddress.GatewayIp(), 0), "gateway ip is not a slot");
            Check.Equal(-1, SlotAddress.SlotOfMac(new byte[] { 0, 9, 0xbf, 0x77, 1, 9 }, 0), "ninth address is not a slot");
            Check.Equal(-1, SlotAddress.SlotOfMac(new byte[] { 0, 9, 0xbf }, 0), "short buffer");
            Check.True(SlotAddress.IsGatewayMac(Bytes.FromHex(SlotAddress.GatewayMacText), 0), "gateway mac text");
            Check.True(SlotAddress.IsSsdpMac(SlotAddress.SsdpMac(), 0), "ssdp mac");
            Check.Throws<ArgumentOutOfRangeException>(delegate { SlotAddress.Mac(8); }, "slot 8");
        }

        private static void SlotTableWorks()
        {
            SlotTable t = new SlotTable(2, SlotTable.MaskOf(0, 5));
            Check.True(t.Has(2), "own slot always present");
            Check.True(t.Has(0) && t.Has(5), "members");
            Check.False(t.Has(1), "absent");
            Check.Equal(3, t.Count, "count");
            Check.Equal(SlotTable.MaskOf(0, 5), t.OthersMask, "others");
        }

        private static void WireNames()
        {
            foreach (GameStage s in Enum.GetValues(typeof(GameStage)))
            {
                Check.Equal(s, GameStageText.FromWire(GameStageText.ToWire(s)), "stage " + s);
            }
            foreach (LinkPath p in Enum.GetValues(typeof(LinkPath)))
            {
                Check.Equal(p, LinkPathText.FromWire(LinkPathText.ToWire(p)), "path " + p);
            }
            foreach (RoomPhase p in Enum.GetValues(typeof(RoomPhase)))
            {
                Check.Equal(p, RoomPhaseText.FromWire(RoomPhaseText.ToWire(p)), "phase " + p);
            }
            foreach (BarrierMode m in Enum.GetValues(typeof(BarrierMode)))
            {
                Check.Equal(m, BarrierModeText.FromWire(BarrierModeText.ToWire(m)), "barrier " + m);
            }
            Check.Equal("waiting", GameStageText.ToWire(GameStage.AskedForAddress), "waiting");
            Check.Equal(GameStage.NotRunning, GameStageText.FromWire("something new"), "unknown stage");
            Check.True(GameStage.Searching > GameStage.AskedForAddress, "stages are ordered");
        }

        private static void HkdfVector()
        {
            byte[] ikm = Bytes.FromHex("0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b");
            byte[] salt = Bytes.FromHex("000102030405060708090a0b0c");
            byte[] info = Bytes.FromHex("f0f1f2f3f4f5f6f7f8f9");
            byte[] okm = OverlayCrypto.Hkdf(ikm, salt, info, 42);
            Check.Equal("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865",
                Bytes.ToHex(okm), "RFC 5869 test case 1");
        }

        private static byte[] ExampleSecret()
        {
            byte[] secret = new byte[32];
            for (int i = 0; i < 32; i++) secret[i] = (byte)i;
            return secret;
        }

        private static void PairKeysDiffer()
        {
            byte[] secret = ExampleSecret();
            string a = Bytes.ToHex(OverlayCrypto.DerivePairKeys(secret, 1, 2, 3, 4).EncKey);
            Check.NotEqual(a, Bytes.ToHex(OverlayCrypto.DerivePairKeys(secret, 2, 1, 4, 3).EncKey), "direction");
            Check.NotEqual(a, Bytes.ToHex(OverlayCrypto.DerivePairKeys(secret, 1, 2, 5, 4).EncKey), "sender epoch");
            Check.NotEqual(a, Bytes.ToHex(OverlayCrypto.DerivePairKeys(secret, 1, 2, 3, 5).EncKey), "receiver epoch");
            Check.NotEqual(a, Bytes.ToHex(OverlayCrypto.DerivePairKeys(secret, 1, 3, 3, 4).EncKey), "receiver slot");
            Check.Equal(a, Bytes.ToHex(OverlayCrypto.DerivePairKeys(secret, 1, 2, 3, 4).EncKey), "same inputs, same key");
            KeyPair k = OverlayCrypto.DerivePairKeys(secret, 1, 2, 3, 4);
            Check.NotEqual(Bytes.ToHex(k.EncKey), Bytes.ToHex(k.MacKey), "two different keys");
            Check.NotEqual(Bytes.ToHex(OverlayCrypto.DeriveJoinKeys(1).MacKey), Bytes.ToHex(OverlayCrypto.DeriveJoinKeys(2).MacKey), "join keys differ by room bits");
        }

        private static void SealOpen()
        {
            KeyPair k = OverlayCrypto.DerivePairKeys(ExampleSecret(), 1, 2, 3, 4);
            byte[] header = new byte[Wire.HeaderBytes];
            for (int size = 0; size <= 1300; size += 97)
            {
                byte[] payload = new byte[size];
                for (int i = 0; i < size; i++) payload[i] = (byte)(i * 7 + size);
                Wire.WriteHeader(header, Wire.TypeFrame, 1, 2, 3, 9, (ulong)(1000 + size));
                byte[] datagram = OverlayCrypto.SealSession(k, header, payload, 0, size);
                Check.Equal(Wire.HeaderBytes + size + Wire.TagBytes, datagram.Length, "datagram size");
                Check.BytesEqual(payload, OverlayCrypto.OpenSession(k, datagram), "round trip, " + size + " bytes");
                if (size > 16)
                {
                    Check.False(Bytes.Same(payload, 0, datagram, Wire.HeaderBytes, size), "payload is not sent in the clear");
                }
                datagram[datagram.Length / 2] ^= 0x01;
                Check.IsNull(OverlayCrypto.OpenSession(k, datagram), "a changed byte is rejected");
            }
            Wire.WriteHeader(header, Wire.TypePing, 1, 2, 3, 0, 5);
            byte[] ping = OverlayCrypto.SealSession(k, header, new byte[12], 0, 12);
            Check.IsNull(OverlayCrypto.OpenSession(OverlayCrypto.DerivePairKeys(ExampleSecret(), 2, 1, 4, 3), ping), "the other direction's key does not open it");
            Check.IsNull(OverlayCrypto.OpenSession(k, new byte[10]), "too short");
        }

        // The example printed in CONTRACTS.md section 4.5. If this test fails the document is wrong.
        private const string ExampleDatagram = "dd110102000300070000000000000001a515937aebf7eb4dc5709c113e154720ff0ca5c0a953531698ad0ff3";

        private static byte[] BuildExampleDatagram()
        {
            KeyPair k = OverlayCrypto.DerivePairKeys(ExampleSecret(), 1, 2, 3, 4);
            byte[] header = new byte[Wire.HeaderBytes];
            Wire.WriteHeader(header, Wire.TypePing, 1, 2, 3, 7, 1);
            byte[] payload = Bytes.FromHex("0000000100000000000003e8");
            return OverlayCrypto.SealSession(k, header, payload, 0, payload.Length);
        }

        private static void SealWorkedExample()
        {
            byte[] datagram = BuildExampleDatagram();
            Check.Equal(44, datagram.Length, "example size");
            Check.Equal(ExampleDatagram, Bytes.ToHex(datagram), "matches CONTRACTS.md");
            KeyPair k = OverlayCrypto.DerivePairKeys(ExampleSecret(), 1, 2, 3, 4);
            Check.Equal("e492c56217410bc8a9ce97a8972eb0001c0cd000fd66d12543fc80b833df8672", Bytes.ToHex(k.EncKey), "pair enc key matches CONTRACTS.md");
            Check.Equal("2116f1f78342595e29d1e29b0d672462a340c229e8c14879c303830a2de4a9a4", Bytes.ToHex(k.MacKey), "pair mac key matches CONTRACTS.md");
            Check.Equal("851a4f8d520462a206cc461493a0bdafb05ce3e2ffae8b72947bf3040ed6f451", Bytes.ToHex(OverlayCrypto.DeriveJoinKeys(0xABC).MacKey), "join mac key matches CONTRACTS.md");
        }

        private static RoomSnapshot ExampleSnapshot()
        {
            RoomSnapshot s = new RoomSnapshot();
            s.Revision = 17;
            s.Code = "ABCD-EFGH-JKMN";
            s.Phase = RoomPhase.Linking;
            s.Match = 3;
            s.Settings.DuplicateSend = false;
            s.Settings.Barrier = BarrierMode.HoldFrames;
            s.WhyNotStart = "Waiting for Ben to choose Online Race in the game.";
            RoomMember host = new RoomMember();
            host.Slot = 0;
            host.Epoch = 1;
            host.Name = "Ann";
            host.Stage = GameStage.AskedForAddress;
            host.WaitingMs = 3200;
            host.GameSpeedPercent = 100;
            host.EndPoints = new IPEndPoint[] { new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), new IPEndPoint(IPAddress.Parse("192.168.1.20"), 47820) };
            LinkReport hl = new LinkReport();
            hl.ToSlot = 1;
            hl.Path = LinkPath.Direct;
            hl.RttMs = 18;
            hl.JitterMs = 2;
            host.Links = new LinkReport[] { hl };
            RoomMember guest = new RoomMember();
            guest.Slot = 1;
            guest.Epoch = 2;
            guest.Name = "Ben";
            guest.Stage = GameStage.Booted;
            guest.DolphinDiffers = true;
            LinkReport gl = new LinkReport();
            gl.ToSlot = 0;
            gl.Path = LinkPath.Direct;
            gl.RttMs = 22;
            gl.LossPercent = 1;
            guest.Links = new LinkReport[] { gl };
            s.Members = new RoomMember[] { host, guest };
            return s;
        }

        private static void SnapshotRoundTrip()
        {
            RoomSnapshot s = ExampleSnapshot();
            string text = Json.Write(s.ToJson());
            RoomSnapshot back = RoomSnapshot.FromJson(Json.ParseObject(text), 1);
            Check.NotNull(back, "parses");
            Check.Equal(text, Json.Write(back.ToJson()), "stable");
            Check.Equal(1, back.MySlot, "my slot filled in locally");
            Check.Equal("Ben", back.Me.Name, "me");
            Check.False(back.IAmHost, "guest");
            Check.Equal(RoomPhase.Linking, back.Phase, "phase");
            Check.Equal(3, back.Match, "match");
            Check.Equal(BarrierMode.HoldFrames, back.Settings.Barrier, "barrier setting");
            Check.False(back.Settings.DuplicateSend, "dup setting");
            Check.Equal(2, back.Find(0).EndPoints.Length, "endpoints");
            Check.Equal(3, back.MemberMask, "mask");
            Check.True(back.Find(1).DolphinDiffers, "dolphin flag");
            Check.Equal(3200L, back.Find(0).WaitingMs, "waiting");
            Check.IsNull(RoomSnapshot.FromJson(Json.ParseObject("{\"t\":\"room\",\"members\":[]}"), 0), "no members");
            Check.IsNull(RoomSnapshot.FromJson(Json.ParseObject("{\"members\":[{\"slot\":9}]}"), 0), "bad slot");
            Check.IsNull(RoomSnapshot.FromJson(Json.ParseObject("{\"members\":[{\"slot\":1},{\"slot\":1}]}"), 0), "same slot twice");
            RoomSnapshot sparse = RoomSnapshot.FromJson(Json.ParseObject("{\"members\":[{\"slot\":0}]}"), 0);
            Check.NotNull(sparse, "missing fields get defaults");
            Check.Equal(Proto.DefaultPlayerName, sparse.Find(0).Name, "default name");
            Check.True(sparse.Settings.DuplicateSend, "default settings");
        }

        private static void SnapshotPairRules()
        {
            RoomSnapshot s = ExampleSnapshot();
            Check.True(s.PairVerified(0, 1), "both ends report a path");
            Check.True(s.AllPairsVerified(), "all pairs");
            Check.Equal(LinkPath.Direct, s.PairPath(0, 1), "pair path");
            Check.Equal(22, s.PairRttMs(0, 1), "the larger figure");
            Check.Equal(22, s.WorstRttMs(), "worst");
            s.Members[1].Links[0].Path = LinkPath.None;
            Check.False(s.PairVerified(0, 1), "one end without a path is not verified");
            Check.Equal(LinkPath.None, s.PairPath(0, 1), "pair path none");
            s.Members[1].Links[0].Path = LinkPath.ViaHost;
            Check.Equal(LinkPath.ViaHost, s.PairPath(1, 0), "via host wins for display");
        }

        private static void FingerprintGate()
        {
            BuildFingerprint host = new BuildFingerprint();
            host.PatchVersion = "1.0.0";
            host.DolSha1 = "aa";
            host.DolphinSha1 = "d1";
            BuildFingerprint guest = new BuildFingerprint();
            guest.PatchVersion = "1.0.0";
            guest.DolSha1 = "AA";
            guest.DolphinSha1 = "d2";
            Check.IsNull(BuildFingerprint.GateCode(host, guest), "same build joins (hash case ignored)");
            Check.True(BuildFingerprint.DolphinDiffers(host, guest), "dolphin differs is only a warning");
            guest.DolSha1 = "bb";
            Check.Equal(RefuseCode.Build, BuildFingerprint.GateCode(host, guest), "different main.dol");
            guest.DolSha1 = "aa";
            guest.PatchVersion = "1.0.1";
            Check.Equal(RefuseCode.Build, BuildFingerprint.GateCode(host, guest), "different patch");
            guest.PatchVersion = "1.0.0";
            guest.Protocol = Proto.ProtocolVersion + 1;
            Check.Equal(RefuseCode.Version, BuildFingerprint.GateCode(host, guest), "different protocol");

            JsonObject hello = new JsonObject().Set("proto", Proto.ProtocolVersion).Set("app", "0.1.0").Set("name", "Ann")
                .Set("build", host.BuildToJson()).Set("dolphin", host.DolphinToJson());
            BuildFingerprint read = BuildFingerprint.FromHello(Json.ParseObject(Json.Write(hello)));
            Check.IsNull(BuildFingerprint.GateCode(host, read), "fingerprint survives HELLO");
            Check.Equal("d1", read.DolphinSha1, "dolphin hash survives HELLO");
            Check.Equal(RefuseCode.Build, BuildFingerprint.GateCode(host, BuildFingerprint.FromHello(new JsonObject().Set("proto", Proto.ProtocolVersion))), "HELLO without build");
            Check.NotNull(Texts.ForRefusal(RefuseCode.Build), "text for build");
            Check.IsNull(Texts.ForRefusal("some future code"), "unknown code has no text");
        }

        private static void CleanName()
        {
            Check.Equal("Ann", Texts.CleanName("  Ann\r\n"), "trim");
            Check.Equal(Proto.DefaultPlayerName, Texts.CleanName(null), "null");
            Check.Equal(Proto.DefaultPlayerName, Texts.CleanName(" \t "), "blank");
            Check.Equal(20, Texts.CleanName(new string('x', 50)).Length, "length cap");
            Check.Equal("ab", Texts.CleanName("a\u0000b\u202E"), "control characters removed");
        }

        private static void FakeClockWorks()
        {
            FakeClock c = new FakeClock(100);
            Check.Equal(100L, c.NowMs, "start");
            DateTime before = c.UtcNow;
            c.Advance(250);
            Check.Equal(350L, c.NowMs, "advance");
            Check.Equal(250.0, (c.UtcNow - before).TotalMilliseconds, "wall clock follows");
            Check.Throws<ArgumentOutOfRangeException>(delegate { c.Advance(-1); }, "never backwards");
            SystemClock real = new SystemClock();
            Check.True(real.NowMs >= 0, "system clock");
        }

        private static void MemoryLogWorks()
        {
            MemoryLog log = new MemoryLog();
            log.Online("rooms", LogFormat.Player(2) + " joined.\nsecond line");
            log.App("engine", "Setup finished.");
            string[] lines = log.Snapshot();
            Check.Equal(2, lines.Length, "two lines");
            Check.Equal("online|rooms|Player 3 joined. second line", lines[0], "online line, one line only");
            Check.True(log.Contains("setup finished"), "contains ignores case");
            ILog none = null;
            none.App("x", "extension methods accept a null log");
            NullLog.Instance.Online("x", "y");
            string fileLine = LogFormat.FileLine(new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc), "rooms", "Room created.");
            Check.Contains(fileLine, " [rooms] Room created.", "file line");
        }

        private static void NetTextWorks()
        {
            Check.Equal("this PC", NetText.Describe(IPAddress.Loopback), "loopback");
            Check.Equal("home network", NetText.Describe(IPAddress.Parse("192.168.1.20")), "192.168");
            Check.Equal("home network", NetText.Describe(new IPEndPoint(IPAddress.Parse("10.0.0.7"), 47820)), "10.x");
            Check.Equal("home network", NetText.Describe(IPAddress.Parse("172.20.1.1")), "172.16-31");
            Check.Equal("internet", NetText.Describe(IPAddress.Parse("172.32.1.1")), "172.32 is public");
            Check.Equal("internet", NetText.Describe(IPAddress.Parse("203.0.113.5")), "public");
            Check.True(NetText.IsCarrierGradeNat(IPAddress.Parse("100.72.3.4")), "100.64/10");
            Check.False(NetText.IsCarrierGradeNat(IPAddress.Parse("100.128.0.1")), "outside 100.64/10");
            Check.Equal("via host", NetText.PathWord(LinkPath.ViaHost), "path word");
            Check.Equal("203.0.113.5:47820", EndPointText.ToWire(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820)), "endpoint wire text");
            Check.Equal(new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820), EndPointText.FromWire("203.0.113.5:47820"), "endpoint parse");
            Check.IsNull(EndPointText.FromWire("203.0.113.5"), "no port");
            Check.IsNull(EndPointText.FromWire("host.example:47820"), "names are not accepted");
            Check.IsNull(EndPointText.FromWire("203.0.113.5:0"), "port 0");
        }

        private static void CheckHelpers()
        {
            Check.Throws<CheckFailedException>(delegate { Check.True(false, "x"); }, "True");
            Check.Throws<CheckFailedException>(delegate { Check.Equal(1, 2, "x"); }, "Equal");
            Check.Throws<CheckFailedException>(delegate { Check.BytesEqual(new byte[] { 1 }, new byte[] { 2 }, "x"); }, "BytesEqual");
            Check.Throws<CheckFailedException>(delegate { Check.Throws<ArgumentException>(delegate { }, "x"); }, "Throws when nothing is thrown");
            Check.Throws<CheckFailedException>(delegate { Check.NotNull(null, "x"); }, "NotNull");
        }

        private static void PrintExamples()
        {
            IPEndPoint ep = new IPEndPoint(IPAddress.Parse("203.0.113.5"), 47820);
            string code = RoomCode.Encode(ep, 0xABC);
            Console.WriteLine("room code for 203.0.113.5:47820, room bits 0xABC: " + RoomCode.Format(code));
            Console.WriteLine("invite for the same room with LAN endpoint 192.168.1.20:47820: "
                + Invite.Encode(0xABC, ep, new IPEndPoint[] { new IPEndPoint(IPAddress.Parse("192.168.1.20"), 47820) }));
            KeyPair pair = OverlayCrypto.DerivePairKeys(ExampleSecret(), 1, 2, 3, 4);
            Console.WriteLine("pair keys (secret 00..1f, sender slot 1, receiver slot 2, sender epoch 3, receiver epoch 4):");
            Console.WriteLine("  enc " + Bytes.ToHex(pair.EncKey));
            Console.WriteLine("  mac " + Bytes.ToHex(pair.MacKey));
            KeyPair join = OverlayCrypto.DeriveJoinKeys(0xABC);
            Console.WriteLine("join keys (room bits 0xABC):");
            Console.WriteLine("  enc " + Bytes.ToHex(join.EncKey));
            Console.WriteLine("  mac " + Bytes.ToHex(join.MacKey));
            Console.WriteLine("sealed PING (match 7, sequence 1, payload 0000000100000000000003e8):");
            Console.WriteLine("  " + Bytes.ToHex(BuildExampleDatagram()));
            Console.WriteLine("room snapshot JSON:");
            Console.WriteLine("  " + Json.Write(ExampleSnapshot().ToJson()));
        }
    }
}
