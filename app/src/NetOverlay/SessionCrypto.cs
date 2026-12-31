using System;
using System.Security.Cryptography;

namespace Ddo.NetOverlay
{
    /// <summary>
    /// AES in counter mode built on ECB. The counter block is 16 bytes; its last four bytes are a
    /// big-endian block number that goes up by one per block. (The overlay starts it at
    /// sequence | 00 00 00 00 | 00 00 00 00; RFC 3686 and NIST SP 800-38A vectors start it elsewhere,
    /// which is how the self-test checks this code against published numbers.)
    /// </summary>
    public sealed class AesCtr : IDisposable
    {
        private readonly SymmetricAlgorithm aes;
        private readonly ICryptoTransform ecb;
        private byte[] counters = new byte[16 * 8];
        private byte[] stream = new byte[16 * 8];

        public AesCtr(byte[] key)
        {
            if (key == null || (key.Length != 16 && key.Length != 24 && key.Length != 32)) throw new ArgumentException("AES key must be 16, 24 or 32 bytes");
            SymmetricAlgorithm a;
            try
            {
                a = new AesCryptoServiceProvider();
            }
            catch (Exception)
            {
                a = new AesManaged();
            }
            a.Mode = CipherMode.ECB;
            a.Padding = PaddingMode.None;
            a.KeySize = key.Length * 8;
            a.Key = key;
            aes = a;
            ecb = a.CreateEncryptor();
        }

        /// <summary>XORs the keystream into data in place. counterBlock (16 bytes at counterOffset) is not changed.</summary>
        public void Apply(byte[] counterBlock, int counterOffset, byte[] data, int offset, int count)
        {
            if (count <= 0) return;
            int blocks = (count + 15) / 16;
            int need = blocks * 16;
            if (counters.Length < need)
            {
                counters = new byte[need];
                stream = new byte[need];
            }
            uint first = Bytes.ReadU32(counterBlock, counterOffset + 12);
            for (int i = 0; i < blocks; i++)
            {
                Buffer.BlockCopy(counterBlock, counterOffset, counters, i * 16, 12);
                Bytes.WriteU32(counters, i * 16 + 12, unchecked(first + (uint)i));
            }
            int done = ecb.TransformBlock(counters, 0, need, stream, 0);
            if (done != need)
            {
                // Some providers hold nothing back for encryption, but be exact anyway.
                byte[] all = ecb.TransformFinalBlock(counters, 0, need);
                Buffer.BlockCopy(all, 0, stream, 0, need);
            }
            for (int i = 0; i < count; i++) data[offset + i] ^= stream[i];
        }

        public void Dispose()
        {
            ecb.Dispose();
            aes.Clear();
        }
    }

    /// <summary>
    /// One direction of one pair: seals (or opens) session datagrams with cached AES and HMAC
    /// objects. The bytes are identical to Ddo.OverlayCrypto.SealSession / OpenSession. Not
    /// thread-safe; the overlay uses it under its own lock.
    /// </summary>
    public sealed class PairCipher : IDisposable
    {
        private readonly AesCtr ctr;
        private readonly HMACSHA256 mac;
        private readonly byte[] counterBlock = new byte[16];

        public PairCipher(KeyPair keys)
        {
            if (keys == null || keys.EncKey == null || keys.MacKey == null) throw new ArgumentNullException("keys");
            ctr = new AesCtr(keys.EncKey);
            mac = new HMACSHA256(keys.MacKey);
        }

        /// <summary>header (16) | ciphertext | tag (16).</summary>
        public byte[] Seal(byte type, int senderSlot, int receiverSlot, int senderEpoch, int match, ulong sequence,
                           byte[] payload, int offset, int count)
        {
            byte[] datagram = new byte[Wire.HeaderBytes + count + Wire.TagBytes];
            Wire.WriteHeader(datagram, type, senderSlot, receiverSlot, senderEpoch, match, sequence);
            if (count > 0)
            {
                Buffer.BlockCopy(payload, offset, datagram, Wire.HeaderBytes, count);
                Buffer.BlockCopy(datagram, Wire.OffSequence, counterBlock, 0, 8);
                ctr.Apply(counterBlock, 0, datagram, Wire.HeaderBytes, count);
            }
            byte[] tag = mac.ComputeHash(datagram, 0, Wire.HeaderBytes + count);
            Buffer.BlockCopy(tag, 0, datagram, Wire.HeaderBytes + count, Wire.TagBytes);
            return datagram;
        }

        /// <summary>True if the last 16 bytes are the right tag for the rest. Compared in constant time.</summary>
        public bool VerifyTag(byte[] datagram)
        {
            if (datagram == null || datagram.Length < Wire.HeaderBytes + Wire.TagBytes) return false;
            int body = datagram.Length - Wire.TagBytes;
            byte[] tag = mac.ComputeHash(datagram, 0, body);
            return Bytes.SameConstantTime(tag, 0, datagram, body, Wire.TagBytes);
        }

        /// <summary>The payload of a datagram whose tag has already been verified.</summary>
        public byte[] Decrypt(byte[] datagram)
        {
            int count = datagram.Length - Wire.HeaderBytes - Wire.TagBytes;
            byte[] payload = new byte[count];
            if (count > 0)
            {
                Buffer.BlockCopy(datagram, Wire.HeaderBytes, payload, 0, count);
                Buffer.BlockCopy(datagram, Wire.OffSequence, counterBlock, 0, 8);
                ctr.Apply(counterBlock, 0, payload, 0, count);
            }
            return payload;
        }

        /// <summary>Null if the tag is wrong.</summary>
        public byte[] Open(byte[] datagram)
        {
            if (!VerifyTag(datagram)) return null;
            return Decrypt(datagram);
        }

        public void Dispose()
        {
            ctr.Dispose();
            mac.Dispose();
        }
    }

    /// <summary>
    /// Highest sequence number seen plus a 128-entry window (CONTRACTS.md 4.4). A number at or below
    /// highest - 128, or one already marked, is not fresh.
    /// </summary>
    public sealed class ReplayWindow
    {
        private ulong highest;
        private ulong low;   // bit i = (highest - i) seen, i in 0..63
        private ulong high;  // bit i = (highest - 64 - i) seen
        private long accepted;

        public ulong Highest { get { return highest; } }
        /// <summary>How many different numbers have been marked.</summary>
        public long Accepted { get { return accepted; } }

        public bool IsFresh(ulong sequence)
        {
            if (sequence == 0) return false;
            if (sequence > highest) return true;
            ulong back = highest - sequence;
            if (back >= (ulong)Proto.ReplayWindow) return false;
            if (back < 64) return (low & (1UL << (int)back)) == 0;
            return (high & (1UL << (int)(back - 64))) == 0;
        }

        /// <summary>Call only after IsFresh said yes and the tag was verified.</summary>
        public void Mark(ulong sequence)
        {
            if (sequence == 0) return;
            if (sequence > highest)
            {
                ulong shift = sequence - highest;
                if (shift >= 128)
                {
                    low = 0;
                    high = 0;
                }
                else if (shift >= 64)
                {
                    high = shift == 64 ? low : (low << (int)(shift - 64));
                    low = 0;
                }
                else
                {
                    high = (high << (int)shift) | (low >> (int)(64 - shift));
                    low <<= (int)shift;
                }
                low |= 1UL;
                highest = sequence;
                accepted++;
                return;
            }
            ulong back = highest - sequence;
            if (back >= (ulong)Proto.ReplayWindow) return;
            if (back < 64)
            {
                ulong bit = 1UL << (int)back;
                if ((low & bit) == 0) { low |= bit; accepted++; }
            }
            else
            {
                ulong bit = 1UL << (int)(back - 64);
                if ((high & bit) == 0) { high |= bit; accepted++; }
            }
        }
    }

    /// <summary>
    /// Loss from sequence gaps over the last five seconds: one sample a second of (highest number
    /// seen, how many different numbers arrived); loss = numbers that never arrived / numbers expected.
    /// </summary>
    public sealed class LossMeter
    {
        private const int Samples = 5;
        private readonly ulong[] highs = new ulong[Samples];
        private readonly long[] counts = new long[Samples];
        private int filled;
        private int next;
        private long lastSampleMs = long.MinValue;
        private int percent;

        public int Percent { get { return percent; } }

        public void Tick(long nowMs, ReplayWindow window)
        {
            if (lastSampleMs != long.MinValue && nowMs - lastSampleMs < 1000) return;
            lastSampleMs = nowMs;
            ulong high = window.Highest;
            long count = window.Accepted;
            if (filled > 0)
            {
                int oldest = filled < Samples ? 0 : next;
                ulong expected = high - highs[oldest];
                long got = count - counts[oldest];
                if (expected == 0) percent = 0;
                else
                {
                    double missing = (double)expected - got;
                    if (missing < 0) missing = 0;
                    int p = (int)Math.Round(100.0 * missing / expected);
                    percent = p < 0 ? 0 : (p > 100 ? 100 : p);
                }
            }
            highs[next] = high;
            counts[next] = count;
            next = (next + 1) % Samples;
            if (filled < Samples) filled++;
        }
    }
}
