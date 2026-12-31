using System;
using System.Collections.Generic;
using System.IO;

namespace Ddo.Engine
{
    /// <summary>
    /// The few program words that depend on the room, written into the private copy of main.dol just
    /// before the game starts (never into the disc image): how many frames the game waits between a
    /// button and its effect, longer patience with missing players, and "report my own check value",
    /// which lets the apps notice games that no longer agree. The addresses are explained in
    /// re/net/DELAY-PATCH.md; every one was tried in the real game (bypass/README.md).
    ///
    /// These words are left out of the program's fingerprint: Fingerprint() reads the file as if they
    /// were the original ones, so two players' files compare equal whatever they last played.
    /// </summary>
    internal static class RacePatch
    {
        private const uint FileBase = 0x800030C0;          // address minus file offset, main code section

        private struct Word
        {
            public uint Address;
            public uint Stock;
            public uint New;
            public Word(uint address, uint stock, uint changed) { Address = address; Stock = stock; New = changed; }
        }

        private static List<Word> Words(int delay)
        {
            uint d = (uint)delay;
            List<Word> w = new List<Word>();
            w.Add(new Word(0x801D8AA0, 0x3BC4FFFF, 0x3BC40000 | (0x10000 - (d - 1))));
            w.Add(new Word(0x801D8CEC, 0x3803FFFE, 0x38030000 | (0x10000 - d)));
            w.Add(new Word(0x801D8A88, 0x28000001, 0x28000000 | (d - 1)));
            w.Add(new Word(0x801D8C54, 0x28030001, 0x28030000 | (d - 1)));
            w.Add(new Word(0x801D8A1C, 0x28000001, 0x28000000 | (d - 1)));
            w.Add(new Word(0x801D8BB4, 0x2C00012C, 0x2C000384));      // waits 15 s for the others in a race, not 5
            w.Add(new Word(0x801D8080, 0x2C00012C, 0x2C000384));      // the same right after a loading screen
            w.Add(new Word(0x801D8154, 0x2C000258, 0x2C000708));      // and 30 s for slow loaders, not 10
            w.Add(new Word(0x801D75B4, 0xC03D0004, 0xD01D0004));      // put my own check value into my answer
            w.Add(new Word(0x801D75B8, 0xFC000800, 0x48000104));      // instead of comparing it here
            return w;
        }

        /// <summary>Writes the words for this delay (2 to 4), or the original ones for 0 (then a file that never had ours is left as it is). False when the file is not the program these words belong to.</summary>
        public static bool Write(string mainDol, int delay)
        {
            if (delay != 0 && !Proto.IsInputDelay(delay)) throw new ArgumentException("no such input delay");
            byte[] b = File.ReadAllBytes(mainDol);
            byte[] clean = (byte[])b.Clone();
            Restore(clean);
            List<Word> words = Words(delay == 0 ? Proto.DefaultInputDelay : delay);
            for (int i = 0; i < words.Count; i++)
            {
                int at = At(words[i]);
                if (at + 4 > clean.Length || Bytes.ReadU32(clean, at) != words[i].Stock) return delay == 0;
                Put(clean, at, delay == 0 ? words[i].Stock : words[i].New);
            }
            using (FileStream f = new FileStream(mainDol, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                for (int i = 0; i < words.Count; i++)
                {
                    int at = At(words[i]);
                    if (Bytes.ReadU32(b, at) == Bytes.ReadU32(clean, at)) continue;
                    f.Position = at;
                    f.Write(clean, at, 4);
                }
            }
            return true;
        }

        /// <summary>SHA-1 of the program with the words above read as the original ones.</summary>
        public static string Fingerprint(string mainDol)
        {
            byte[] b = File.ReadAllBytes(mainDol);
            Restore(b);
            return Hashing.Sha1Hex(b);
        }

        /// <summary>Puts the original word back wherever one of ours stands. Anything else is left alone, so damage still shows.</summary>
        private static void Restore(byte[] b)
        {
            for (int d = Proto.MinInputDelay; d <= Proto.MaxInputDelay; d++)
            {
                List<Word> words = Words(d);
                for (int i = 0; i < words.Count; i++)
                {
                    int at = At(words[i]);
                    if (at + 4 <= b.Length && Bytes.ReadU32(b, at) == words[i].New) Put(b, at, words[i].Stock);
                }
            }
        }

        private static int At(Word w) { return (int)(w.Address - FileBase); }

        private static void Put(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24);
            b[at + 1] = (byte)(v >> 16);
            b[at + 2] = (byte)(v >> 8);
            b[at + 3] = (byte)v;
        }
    }
}
