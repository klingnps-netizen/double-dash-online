using System;
using System.Security.Cryptography;
using System.Text;

namespace Ddo
{
    /// <summary>Numbers of the overlay wire format (CONTRACTS.md sections 4 and 5).</summary>
    public static class Wire
    {
        /// <summary>First byte of every session datagram.</summary>
        public const byte SessionMagic = 0xDD;

        // session datagram types (byte 1)
        public const byte TypeFrame = 0x10;
        public const byte TypePing = 0x11;
        public const byte TypePong = 0x12;
        public const byte TypeControl = 0x13;
        public const byte TypeAck = 0x14;
        public const byte TypeBye = 0x15;

        // session header offsets
        public const int OffMagic = 0;
        public const int OffType = 1;
        public const int OffSender = 2;
        public const int OffReceiver = 3;
        public const int OffEpoch = 4;
        public const int OffMatch = 6;
        public const int OffSequence = 8;
        public const int HeaderBytes = 16;
        public const int TagBytes = 16;

        // handshake datagrams: the first four bytes, ASCII
        public const string MagicHello = "DDOH";
        public const string MagicRefuse = "DDOR";
        public const string MagicJoined = "DDOJ";
        public const string MagicLanQuery = "DDOQ";
        public const string MagicLanAnswer = "DDOA";

        // control fragment flags
        public const byte ControlFirst = 0x01;
        public const byte ControlLast = 0x02;

        /// <summary>True if the datagram starts with the four ASCII characters of magic.</summary>
        public static bool HasMagic(byte[] datagram, string magic)
        {
            if (datagram == null || datagram.Length < 4) return false;
            return datagram[0] == (byte)magic[0] && datagram[1] == (byte)magic[1]
                && datagram[2] == (byte)magic[2] && datagram[3] == (byte)magic[3];
        }

        /// <summary>Fills the 16-byte session header at the start of buffer.</summary>
        public static void WriteHeader(byte[] buffer, byte type, int senderSlot, int receiverSlot, int senderEpoch, int match, ulong sequence)
        {
            buffer[OffMagic] = SessionMagic;
            buffer[OffType] = type;
            buffer[OffSender] = (byte)senderSlot;
            buffer[OffReceiver] = (byte)receiverSlot;
            Bytes.WriteU16(buffer, OffEpoch, senderEpoch & 0xFFFF);
            Bytes.WriteU16(buffer, OffMatch, match & 0xFFFF);
            Bytes.WriteU64(buffer, OffSequence, sequence);
        }
    }

    /// <summary>The two keys for one direction of one pair (or for the join handshake).</summary>
    public sealed class KeyPair
    {
        /// <summary>32 bytes: AES-256 key for CTR mode.</summary>
        public byte[] EncKey;
        /// <summary>32 bytes: HMAC-SHA256 key.</summary>
        public byte[] MacKey;
    }

    /// <summary>
    /// Reference implementation of the overlay's cryptography (DESIGN 7.3 + 7.7.3, CONTRACTS.md
    /// section 4). NetOverlay may call it directly or keep faster cached equivalents - the bytes on
    /// the wire must be identical. Honest limits: every member holds the room secret, so members are
    /// not protected from each other; the join key comes from only 12 bits, so it stops strangers,
    /// not a determined attacker who knows the host's address.
    /// </summary>
    public static class OverlayCrypto
    {
        private static readonly byte[] Salt = Encoding.ASCII.GetBytes("DoubleDashOnline");

        /// <summary>HKDF-SHA256 (RFC 5869), extract then expand.</summary>
        public static byte[] Hkdf(byte[] inputKey, byte[] salt, byte[] info, int length)
        {
            if (length < 1 || length > 255 * 32) throw new ArgumentOutOfRangeException("length");
            byte[] prk;
            using (HMACSHA256 extract = new HMACSHA256(salt == null || salt.Length == 0 ? new byte[32] : salt))
            {
                prk = extract.ComputeHash(inputKey);
            }
            byte[] output = new byte[length];
            byte[] previous = new byte[0];
            int done = 0;
            byte counter = 1;
            using (HMACSHA256 expand = new HMACSHA256(prk))
            {
                while (done < length)
                {
                    byte[] block = new byte[previous.Length + (info == null ? 0 : info.Length) + 1];
                    Buffer.BlockCopy(previous, 0, block, 0, previous.Length);
                    if (info != null) Buffer.BlockCopy(info, 0, block, previous.Length, info.Length);
                    block[block.Length - 1] = counter;
                    previous = expand.ComputeHash(block);
                    int take = Math.Min(previous.Length, length - done);
                    Buffer.BlockCopy(previous, 0, output, done, take);
                    done += take;
                    counter++;
                }
            }
            return output;
        }

        /// <summary>
        /// Keys for datagrams FROM senderSlot TO receiverSlot:
        /// HKDF(ikm = room secret, salt = "DoubleDashOnline",
        ///      info = "ddo-v1" | 0x00 | senderSlot | receiverSlot | senderEpoch (2, BE) | receiverEpoch (2, BE), 64 bytes)
        /// first 32 bytes = EncKey, last 32 = MacKey.
        /// </summary>
        public static KeyPair DerivePairKeys(byte[] roomSecret, int senderSlot, int receiverSlot, int senderEpoch, int receiverEpoch)
        {
            if (roomSecret == null || roomSecret.Length != 32) throw new ArgumentException("room secret must be 32 bytes");
            byte[] info = new byte[13];
            Encoding.ASCII.GetBytes("ddo-v1", 0, 6, info, 0);
            info[6] = 0;
            info[7] = (byte)senderSlot;
            info[8] = (byte)receiverSlot;
            Bytes.WriteU16(info, 9, senderEpoch & 0xFFFF);
            Bytes.WriteU16(info, 11, receiverEpoch & 0xFFFF);
            return Split(Hkdf(roomSecret, Salt, info, 64));
        }

        /// <summary>
        /// Keys for HELLO's tag and for JOINED:
        /// HKDF(ikm = room bits as 2 bytes BE, salt = "DoubleDashOnline", info = "ddo-join-v1", 64 bytes).
        /// </summary>
        public static KeyPair DeriveJoinKeys(int roomBits)
        {
            byte[] ikm = new byte[2];
            Bytes.WriteU16(ikm, 0, roomBits & 0xFFF);
            return Split(Hkdf(ikm, Salt, Encoding.ASCII.GetBytes("ddo-join-v1"), 64));
        }

        private static KeyPair Split(byte[] okm)
        {
            KeyPair k = new KeyPair();
            k.EncKey = Bytes.Slice(okm, 0, 32);
            k.MacKey = Bytes.Slice(okm, 32, 32);
            return k;
        }

        /// <summary>
        /// AES-256 in counter mode, in place. Counter block = nonce (8 bytes) | 00 00 00 00 | block
        /// number (4 bytes BE, starting at 0). Encrypting and decrypting are the same operation.
        /// </summary>
        public static void Ctr(byte[] encKey, byte[] nonce, int nonceOffset, byte[] data, int offset, int count)
        {
            if (count <= 0) return;
            using (AesManaged aes = new AesManaged())
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.KeySize = 256;
                aes.Key = encKey;
                using (ICryptoTransform enc = aes.CreateEncryptor())
                {
                    int blocks = (count + 15) / 16;
                    byte[] counters = new byte[blocks * 16];
                    for (int i = 0; i < blocks; i++)
                    {
                        Buffer.BlockCopy(nonce, nonceOffset, counters, i * 16, 8);
                        Bytes.WriteU32(counters, i * 16 + 12, (uint)i);
                    }
                    byte[] stream = enc.TransformFinalBlock(counters, 0, counters.Length);
                    for (int i = 0; i < count; i++) data[offset + i] ^= stream[i];
                }
            }
        }

        /// <summary>First 16 bytes of HMAC-SHA256(macKey, data[offset..offset+count)).</summary>
        public static byte[] Tag(byte[] macKey, byte[] data, int offset, int count)
        {
            using (HMACSHA256 mac = new HMACSHA256(macKey))
            {
                return Bytes.Slice(mac.ComputeHash(data, offset, count), 0, Wire.TagBytes);
            }
        }

        /// <summary>
        /// Builds a complete session datagram: header (16) | ciphertext | tag (16).
        /// The CTR nonce is the header's sequence number (bytes 8-15); the tag covers header and ciphertext.
        /// </summary>
        public static byte[] SealSession(KeyPair keys, byte[] header, byte[] payload, int offset, int count)
        {
            if (header == null || header.Length != Wire.HeaderBytes) throw new ArgumentException("header must be 16 bytes");
            byte[] datagram = new byte[Wire.HeaderBytes + count + Wire.TagBytes];
            Buffer.BlockCopy(header, 0, datagram, 0, Wire.HeaderBytes);
            if (count > 0) Buffer.BlockCopy(payload, offset, datagram, Wire.HeaderBytes, count);
            Ctr(keys.EncKey, datagram, Wire.OffSequence, datagram, Wire.HeaderBytes, count);
            byte[] tag = Tag(keys.MacKey, datagram, 0, Wire.HeaderBytes + count);
            Buffer.BlockCopy(tag, 0, datagram, Wire.HeaderBytes + count, Wire.TagBytes);
            return datagram;
        }

        /// <summary>
        /// Checks the tag and returns the decrypted payload, or null if the datagram is too short or
        /// the tag is wrong. The caller checks magic, slots, epoch, replay window and match.
        /// </summary>
        public static byte[] OpenSession(KeyPair keys, byte[] datagram)
        {
            if (datagram == null || datagram.Length < Wire.HeaderBytes + Wire.TagBytes) return null;
            int count = datagram.Length - Wire.HeaderBytes - Wire.TagBytes;
            byte[] tag = Tag(keys.MacKey, datagram, 0, Wire.HeaderBytes + count);
            if (!Bytes.SameConstantTime(tag, 0, datagram, Wire.HeaderBytes + count, Wire.TagBytes)) return null;
            byte[] payload = Bytes.Slice(datagram, Wire.HeaderBytes, count);
            Ctr(keys.EncKey, datagram, Wire.OffSequence, payload, 0, count);
            return payload;
        }
    }
}
