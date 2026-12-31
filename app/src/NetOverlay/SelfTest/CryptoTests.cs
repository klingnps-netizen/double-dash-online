using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Ddo.NetOverlay.SelfTest
{
    /// <summary>Published test vectors and the wire example of CONTRACTS.md 4.5.</summary>
    internal static class CryptoTests
    {
        public static void Register(TestRunner t)
        {
            t.Add("crypto_hkdf_rfc5869_cases_1_2_3", HkdfVectors);
            t.Add("crypto_hmac_sha256_rfc4231", HmacVectors);
            t.Add("crypto_aes_ctr_rfc3686_and_nist", AesCtrVectors);
            t.Add("crypto_pair_cipher_matches_contract_example", ContractExample);
            t.Add("crypto_pair_cipher_matches_reference_all_sizes", MatchesReference);
            t.Add("crypto_tamper_any_bit_rejected", TamperRejected);
            t.Add("crypto_keys_bound_to_slots_and_epochs", KeysBound);
            t.Add("replay_window_rules", ReplayRules);
            t.Add("replay_window_against_model", ReplayModel);
            t.Add("loss_meter_from_gaps", LossMeterWorks);
        }

        private static byte[] Range(int from, int count)
        {
            byte[] b = new byte[count];
            for (int i = 0; i < count; i++) b[i] = (byte)(from + i);
            return b;
        }

        private static byte[] Fill(byte value, int count)
        {
            byte[] b = new byte[count];
            for (int i = 0; i < count; i++) b[i] = value;
            return b;
        }

        private static void HkdfVectors()
        {
            // RFC 5869 appendix A.1
            Check.Equal("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf34007208d5b887185865",
                Bytes.ToHex(OverlayCrypto.Hkdf(Fill(0x0b, 22), Range(0, 13), Range(0xf0, 10), 42)), "RFC 5869 case 1");
            // A.2: long inputs
            Check.Equal("b11e398dc80327a1c8e7f78c596a49344f012eda2d4efad8a050cc4c19afa97c59045a99cac7827271cb41c65e590e09"
                + "da3275600c2f09b8367793a9aca3db71cc30c58179ec3e87c14c01d5c1f3434f1d87",
                Bytes.ToHex(OverlayCrypto.Hkdf(Range(0x00, 80), Range(0x60, 80), Range(0xb0, 80), 82)), "RFC 5869 case 2");
            // A.3: empty salt and info
            Check.Equal("8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8",
                Bytes.ToHex(OverlayCrypto.Hkdf(Fill(0x0b, 22), new byte[0], new byte[0], 42)), "RFC 5869 case 3");
            Check.Equal("8da4e775a563c18f715f802a063c5a31b8a11f5c5ee1879ec3454e5f3c738d2d9d201395faa4b61a96c8",
                Bytes.ToHex(OverlayCrypto.Hkdf(Fill(0x0b, 22), null, null, 42)), "RFC 5869 case 3 with nulls");
        }

        private static void HmacVectors()
        {
            // RFC 4231 test cases 1, 2 and 5 (truncated to 128 bits - the overlay's tag length)
            using (HMACSHA256 h = new HMACSHA256(Fill(0x0b, 20)))
            {
                Check.Equal("b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7",
                    Bytes.ToHex(h.ComputeHash(Encoding.ASCII.GetBytes("Hi There"))), "RFC 4231 case 1");
            }
            using (HMACSHA256 h = new HMACSHA256(Encoding.ASCII.GetBytes("Jefe")))
            {
                Check.Equal("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843",
                    Bytes.ToHex(h.ComputeHash(Encoding.ASCII.GetBytes("what do ya want for nothing?"))), "RFC 4231 case 2");
            }
            byte[] data = Encoding.ASCII.GetBytes("Test With Truncation");
            Check.Equal("a3b6167473100ee06e0c796c2955552b", Bytes.ToHex(OverlayCrypto.Tag(Fill(0x0c, 20), data, 0, data.Length)),
                "RFC 4231 case 5: the 16-byte tag");
        }

        private static void CtrCase(string key, string counterBlock, string plain, string cipher, string what)
        {
            byte[] data = Bytes.FromHex(plain);
            using (AesCtr ctr = new AesCtr(Bytes.FromHex(key)))
            {
                ctr.Apply(Bytes.FromHex(counterBlock), 0, data, 0, data.Length);
                Check.Equal(cipher, Bytes.ToHex(data), what + " encrypt");
                ctr.Apply(Bytes.FromHex(counterBlock), 0, data, 0, data.Length);
                Check.Equal(plain.ToLowerInvariant(), Bytes.ToHex(data), what + " decrypt");
            }
        }

        private static void AesCtrVectors()
        {
            // RFC 3686 section 6, AES-256: counter block = nonce (4) | IV (8) | 00000001
            CtrCase("776beff2851db06f4c8a0542c8696f6c6a81af1eec96b4d37fc1d689e6c1c104",
                "00000060db5672c97aa8f0b200000001",
                "53696e676c6520626c6f636b206d7367",
                "145ad01dbf824ec7560863dc71e3e0c0", "RFC 3686 vector 7");
            CtrCase("f6d66d6bd52d59bb0796365879eff886c66dd51a5b6a99744b50590c87a23884",
                "00faac24c1585ef15a43d87500000001",
                "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f",
                "f05e231b3894612c49ee000b804eb2a9b8306b508f839d6a5530831d9344af1c", "RFC 3686 vector 8");
            CtrCase("ff7a617ce69148e4f1726e2f43581de2aa62d9f805532edff1eed687fb54153d",
                "001cc5b751a51d70a1c1114800000001",
                "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20212223",
                "eb6c52821d0bbbf7ce7594462aca4faab407df866569fd07f48cc0b583d6071f1ec0e6b8", "RFC 3686 vector 9 (partial last block)");
            // NIST SP 800-38A F.5.5 CTR-AES256.Encrypt, four blocks
            CtrCase("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4",
                "f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff",
                "6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710",
                "601ec313775789a5b7a7f504bbf3d228f443e3ca4d62b59aca84e990cacaf5c52b0930daa23de94ce87017ba2d84988ddfc9c58db67aada613c2dd08457941a6",
                "NIST SP 800-38A F.5.5");
            // The reference in Contracts must give the same stream as this package's cipher.
            byte[] key = Range(7, 32);
            byte[] nonce = Range(100, 8);
            byte[] a = Range(0, 100);
            byte[] b = Range(0, 100);
            OverlayCrypto.Ctr(key, nonce, 0, a, 0, a.Length);
            byte[] block = new byte[16];
            Buffer.BlockCopy(nonce, 0, block, 0, 8);
            using (AesCtr ctr = new AesCtr(key)) ctr.Apply(block, 0, b, 0, b.Length);
            Check.BytesEqual(a, b, "overlay counter layout: nonce | 00000000 | block number from 0");
        }

        private static byte[] ExampleSecret()
        {
            return Range(0, 32);
        }

        private static void ContractExample()
        {
            // CONTRACTS.md 4.5: secret 00..1f, slot 1 (epoch 3) to slot 2 (epoch 4), PING, match 7, sequence 1.
            KeyPair keys = OverlayCrypto.DerivePairKeys(ExampleSecret(), 1, 2, 3, 4);
            Check.Equal("e492c56217410bc8a9ce97a8972eb0001c0cd000fd66d12543fc80b833df8672", Bytes.ToHex(keys.EncKey), "EncKey");
            Check.Equal("2116f1f78342595e29d1e29b0d672462a340c229e8c14879c303830a2de4a9a4", Bytes.ToHex(keys.MacKey), "MacKey");
            byte[] payload = Bytes.FromHex("0000000100000000000003e8");
            using (PairCipher c = new PairCipher(keys))
            {
                byte[] d = c.Seal(Wire.TypePing, 1, 2, 3, 7, 1, payload, 0, payload.Length);
                Check.Equal("dd110102000300070000000000000001a515937aebf7eb4dc5709c113e154720ff0ca5c0a953531698ad0ff3", Bytes.ToHex(d), "datagram bytes");
                Check.True(c.VerifyTag(d), "tag verifies");
                Check.BytesEqual(payload, c.Open(d), "opens to the payload");
            }
            Check.Equal("851a4f8d520462a206cc461493a0bdafb05ce3e2ffae8b72947bf3040ed6f451",
                Bytes.ToHex(OverlayCrypto.DeriveJoinKeys(0xABC).MacKey), "join MacKey");
        }

        private static void MatchesReference()
        {
            Random r = new Random(12345);
            KeyPair keys = OverlayCrypto.DerivePairKeys(ExampleSecret(), 5, 0, 9, 1);
            using (PairCipher c = new PairCipher(keys))
            {
                int[] sizes = { 0, 1, 12, 15, 16, 17, 31, 32, 33, 64, 100, 255, 256, 1099, 1100, 1105, 1299, 1300 };
                for (int i = 0; i < sizes.Length; i++)
                {
                    byte[] payload = new byte[sizes[i]];
                    r.NextBytes(payload);
                    ulong seq = (ulong)r.Next() * 977UL + (ulong)i;
                    byte[] header = new byte[Wire.HeaderBytes];
                    Wire.WriteHeader(header, Wire.TypeFrame, 5, 0, 9, 40000 + i, seq);
                    byte[] expected = OverlayCrypto.SealSession(keys, header, payload, 0, payload.Length);
                    byte[] actual = c.Seal(Wire.TypeFrame, 5, 0, 9, 40000 + i, seq, payload, 0, payload.Length);
                    Check.BytesEqual(expected, actual, "seal, size " + sizes[i]);
                    Check.BytesEqual(payload, c.Open(expected), "open, size " + sizes[i]);
                    Check.BytesEqual(payload, OverlayCrypto.OpenSession(keys, actual), "reference opens ours, size " + sizes[i]);
                }
            }
        }

        private static void TamperRejected()
        {
            KeyPair keys = OverlayCrypto.DerivePairKeys(ExampleSecret(), 3, 4, 2, 2);
            using (PairCipher c = new PairCipher(keys))
            {
                byte[] payload = Range(1, 60);
                byte[] good = c.Seal(Wire.TypeFrame, 3, 4, 2, 1, 77, payload, 0, payload.Length);
                Check.True(c.VerifyTag(good), "untouched datagram verifies");
                for (int i = 0; i < good.Length; i++)
                {
                    for (int bit = 0; bit < 8; bit += 3)
                    {
                        byte[] bad = (byte[])good.Clone();
                        bad[i] ^= (byte)(1 << bit);
                        Check.False(c.VerifyTag(bad), "flipped bit " + bit + " of byte " + i + " (header, ciphertext or tag)");
                        Check.IsNull(c.Open(bad), "open refuses byte " + i);
                    }
                }
                Check.False(c.VerifyTag(Bytes.Slice(good, 0, good.Length - 1)), "truncated");
                byte[] longer = new byte[good.Length + 1];
                Buffer.BlockCopy(good, 0, longer, 0, good.Length);
                Check.False(c.VerifyTag(longer), "extended");
                Check.False(c.VerifyTag(new byte[10]), "too short for a header and a tag");
                Check.False(c.VerifyTag(null), "null");
            }
        }

        private static void KeysBound()
        {
            byte[] secret = ExampleSecret();
            byte[] payload = Range(9, 40);
            KeyPair ab = OverlayCrypto.DerivePairKeys(secret, 1, 2, 5, 6);
            using (PairCipher sender = new PairCipher(ab))
            {
                byte[] d = sender.Seal(Wire.TypeFrame, 1, 2, 5, 0, 1, payload, 0, payload.Length);
                KeyPair[] others =
                {
                    OverlayCrypto.DerivePairKeys(secret, 2, 1, 6, 5),     // the other direction
                    OverlayCrypto.DerivePairKeys(secret, 1, 3, 5, 6),     // another receiver
                    OverlayCrypto.DerivePairKeys(secret, 3, 2, 5, 6),     // another sender
                    OverlayCrypto.DerivePairKeys(secret, 1, 2, 7, 6),     // the sender rejoined
                    OverlayCrypto.DerivePairKeys(secret, 1, 2, 5, 8),     // the receiver's slot was taken by a newcomer
                    OverlayCrypto.DerivePairKeys(Range(1, 32), 1, 2, 5, 6) // another room
                };
                string[] names = { "direction", "receiver slot", "sender slot", "sender epoch", "receiver epoch", "room secret" };
                for (int i = 0; i < others.Length; i++)
                {
                    using (PairCipher wrong = new PairCipher(others[i]))
                    {
                        Check.False(wrong.VerifyTag(d), "a key that differs in " + names[i] + " must not verify");
                    }
                    Check.NotEqual(Bytes.ToHex(ab.EncKey), Bytes.ToHex(others[i].EncKey), "EncKey differs in " + names[i]);
                }
                using (PairCipher right = new PairCipher(OverlayCrypto.DerivePairKeys(secret, 1, 2, 5, 6)))
                {
                    Check.BytesEqual(payload, right.Open(d), "the right key opens it");
                }
            }
        }

        private static void ReplayRules()
        {
            ReplayWindow w = new ReplayWindow();
            Check.False(w.IsFresh(0), "zero is never valid");
            Check.True(w.IsFresh(1), "first");
            w.Mark(1);
            Check.False(w.IsFresh(1), "seen");
            Check.True(w.IsFresh(2), "next");
            w.Mark(5);
            Check.True(w.IsFresh(3), "a gap is still fresh");
            w.Mark(3);
            Check.False(w.IsFresh(3), "gap filled");
            w.Mark(200);
            Check.Equal(200UL, w.Highest, "highest");
            Check.True(w.IsFresh(73), "highest - 127 is inside the window");
            Check.False(w.IsFresh(72), "highest - 128 is outside");
            Check.False(w.IsFresh(2), "long gone");
            w.Mark(73);
            Check.False(w.IsFresh(73), "edge marked");
            w.Mark(201);
            Check.False(w.IsFresh(73), "73 is now exactly highest - 128");
            Check.True(w.IsFresh(74), "74 still inside");
            Check.Equal(6L, w.Accepted, "six different numbers accepted");
            w.Mark(ulong.MaxValue - 5);
            Check.False(w.IsFresh(201), "a big jump clears the window");
            Check.True(w.IsFresh(ulong.MaxValue - 6), "just below the new highest");
        }

        private static void ReplayModel()
        {
            Random r = new Random(99);
            for (int round = 0; round < 20; round++)
            {
                ReplayWindow w = new ReplayWindow();
                HashSet<ulong> seen = new HashSet<ulong>();
                ulong highest = 0;
                ulong cursor = 1;
                for (int i = 0; i < 4000; i++)
                {
                    int kind = r.Next(10);
                    ulong s;
                    if (kind < 6) s = cursor++;
                    else if (kind < 9) s = cursor > 200 ? cursor - (ulong)r.Next(200) : (ulong)r.Next(1, 50);
                    else { cursor += (ulong)r.Next(1, 150); s = cursor; }
                    bool expected = s != 0 && (s > highest || (highest - s < 128 && !seen.Contains(s)));
                    Check.Equal(expected, w.IsFresh(s), "round " + round + " step " + i + " sequence " + s + " highest " + highest);
                    if (expected)
                    {
                        w.Mark(s);
                        seen.Add(s);
                        if (s > highest) highest = s;
                    }
                }
                Check.Equal((long)seen.Count, w.Accepted, "accepted count");
            }
        }

        private static void LossMeterWorks()
        {
            ReplayWindow w = new ReplayWindow();
            LossMeter m = new LossMeter();
            long now = 0;
            ulong seq = 0;
            m.Tick(now, w);
            // 10 s with nothing lost
            for (int s = 0; s < 10; s++)
            {
                for (int i = 0; i < 50; i++) w.Mark(++seq);
                now += 1000;
                m.Tick(now, w);
            }
            Check.Equal(0, m.Percent, "no gaps, no loss");
            // every fifth number missing: 20 %
            for (int s = 0; s < 6; s++)
            {
                for (int i = 0; i < 50; i++)
                {
                    seq++;
                    if (i % 5 != 0) w.Mark(seq);
                }
                now += 1000;
                m.Tick(now, w);
            }
            Check.True(m.Percent >= 19 && m.Percent <= 21, "one in five missing reads as about 20 percent, was " + m.Percent);
            // clean again: back to zero after five seconds
            for (int s = 0; s < 6; s++)
            {
                for (int i = 0; i < 50; i++) w.Mark(++seq);
                now += 1000;
                m.Tick(now, w);
            }
            Check.Equal(0, m.Percent, "old loss ages out after five seconds");
            // silence: nothing expected, nothing lost
            for (int s = 0; s < 6; s++)
            {
                now += 1000;
                m.Tick(now, w);
            }
            Check.Equal(0, m.Percent, "silence is not loss");
        }
    }
}
