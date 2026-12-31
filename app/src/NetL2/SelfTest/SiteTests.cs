using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>RaceSite against its Python twin: recorded sessions replayed call by call, every byte compared (made by bypass/record.py).</summary>
    internal static class SiteTests
    {
        public static void Register(TestRunner r)
        {
            r.Add("site: recorded sessions give the same bytes as the simulated original", Replay);
            r.Add("site: the same where the host and the first console leave", ReplayDrops);
            r.Add("switch: races go through the site, byte for byte", ThroughTheSwitch);
            r.Add("switch: the address of a player who left", AddressOfTheGone);
            r.Add("switch: a game that hangs in a race", HungGame);
            r.Add("switch: races on several threads", SwitchThreads);
            r.Add("site: garbage never throws and never reaches the game", Garbage);
        }

        internal static string FindRecording() { return Find(Path.Combine("tests", "data", "race-site.txt.gz")); }

        private static string Find(string name)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 6 && dir != null; i++)
            {
                string f = Path.Combine(dir, name);
                if (File.Exists(f)) return f;
                dir = Path.GetDirectoryName(dir.TrimEnd('\\'));
            }
            return null;
        }

        private static double Time(string s) { return BitConverter.Int64BitsToDouble(long.Parse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture)); }

        private static byte[] Hex(string s)
        {
            byte[] b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = byte.Parse(s.Substring(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return b;
        }

        private static void Replay() { Replay(FindRecording()); }

        /// <summary>twin\record_any.py: ten sessions of the Python twin; the room's host leaves, or the first console, or both.</summary>
        private static void ReplayDrops() { Replay(Find(Path.Combine("src", "NetL2", "SelfTest", "race-site-drops.txt.gz"))); }

        private static void Replay(string file)
        {
            Check.True(file != null, "the recording is there");
            RaceSite site = null;
            List<SiteAction> got = null;
            int next = 0;
            int line = 0;
            int calls = 0;
            int actions = 0;
            string call = "";
            using (StreamReader reader = new StreamReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress)))
            {
                while (true)
                {
                    string text = reader.ReadLine();
                    line++;
                    if (text != null && text.StartsWith("a ", StringComparison.Ordinal))
                    {
                        Check.True(got != null && next < got.Count, "line " + line + ": action missing after " + call);
                        SiteAction a = got[next++];
                        string mine = "a " + "npg"[(int)a.Kind] + " " + a.To + " " + BitConverter.ToString(a.Data).Replace("-", "").ToLowerInvariant();
                        if (mine != text) Check.True(false, "line " + line + " after " + call + ": wanted " + text + ", got " + mine);
                        actions++;
                        continue;
                    }
                    Check.True(got == null || next == got.Count, "line " + line + ": too many actions after " + call);
                    if (text == null) break;
                    string[] w = text.Split(' ');
                    call = text;
                    next = 0;
                    got = null;
                    calls++;
                    switch (w[0])
                    {
                        case "C": site = new RaceSite(int.Parse(w[1]), int.Parse(w[2]), w[3] == "1"); break;
                        case "L": got = site.OnLocal(Hex(w[2]), byte.Parse(w[1]), Time(w[3])); break;
                        case "N": got = site.OnNet(Hex(w[1]), Time(w[2])); break;
                        case "P": got = site.OnPad(Hex(w[2]), byte.Parse(w[1]), Time(w[3])); break;
                        case "T": got = site.OnTick(Time(w[1])); break;
                        case "D": got = site.Drop(byte.Parse(w[1]), Time(w[2])); break;
                        default: Check.True(false, "line " + line + " is unknown"); break;
                    }
                }
            }
            Check.True(calls > 10000 && actions > 10000, "the recording is long enough (" + calls + " calls, " + actions + " actions)");
        }

        private static byte[] RaceFrame(int from, int to, byte[] message)
        {
            byte[] f = new byte[14 + message.Length];
            Buffer.BlockCopy(Frames.Mac(to), 0, f, 0, 6);
            Buffer.BlockCopy(Frames.Mac(from), 0, f, 6, 6);
            f[12] = 0x88;
            f[13] = 0xB5;
            Buffer.BlockCopy(message, 0, f, 14, message.Length);
            return f;
        }

        private static Rig RaceRig(int me, int mask, int delay)
        {
            Rig rig = new Rig(me, mask, BarrierMode.HoldDhcp);
            SwitchOptions o = new SwitchOptions();
            o.InputDelayFrames = delay;
            rig.Switch.SetOptions(o);
            rig.Port.AttachGame();
            rig.Switch.Release();
            return rig;
        }

        /// <summary>
        /// The recorded sessions once more, now as frames through a whole FrameSwitch, next to a bare
        /// RaceSite that is given the same calls at the same times. Whatever the bare one says must come
        /// out of the switch as the right frame, on the right side, in the right order.
        /// </summary>
        private static void ThroughTheSwitch()
        {
            const int Everybody = 0xFF;
            Rig rig = null;
            RaceSite bare = null;
            int me = 0;
            int mask = Everybody;
            int sites = 0;
            long toGame = 0;
            long toPeers = 0;
            using (StreamReader reader = new StreamReader(new GZipStream(File.OpenRead(FindRecording()), CompressionMode.Decompress)))
            {
                string text;
                while ((text = reader.ReadLine()) != null)
                {
                    if (text.StartsWith("a ", StringComparison.Ordinal)) continue;
                    string[] w = text.Split(' ');
                    if (w[0] == "C")
                    {
                        if (rig != null) rig.CheckAccounting("site " + sites);
                        if (++sites > 24) break;
                        me = int.Parse(w[1]);
                        mask = Everybody;
                        // The switch always works with the "own check" words in the game.
                        rig = RaceRig(me, mask, int.Parse(w[2]));
                        bare = new RaceSite(me, int.Parse(w[2]), true);
                        continue;
                    }
                    long at = 5000 + (long)(Time(w[w.Length - 1]) * 1000);
                    if (at > rig.Clock.NowMs) rig.Clock.Advance(at - rig.Clock.NowMs);
                    double t = rig.Clock.NowMs / 1000.0;
                    rig.Port.ClearDelivered();
                    rig.Carrier.Sends.Clear();
                    List<SiteAction> want = new List<SiteAction>();
                    byte[] original = null;
                    int other = (me + 1) % 8;
                    switch (w[0])
                    {
                        case "L":
                            other = int.Parse(w[1]) - 1;
                            original = Frames.Udp(Frames.Mac(other), Frames.Mac(me), Frames.Ip(me), Frames.Ip(other), 26512, 26512, Hex(w[2]));
                            Append(want, bare.OnLocal(Hex(w[2]), byte.Parse(w[1]), t));
                            rig.Port.GameSends(original);
                            // Nothing of the game's own goes to a seat that is empty now.
                            if ((mask >> other & 1) == 0) want.RemoveAll(delegate(SiteAction a) { return a.Kind == SiteActionKind.Net; });
                            break;
                        case "N":
                            Append(want, bare.OnNet(Hex(w[1]), t));
                            rig.Carrier.PeerSends(other, Frames.Udp(Frames.Mac(me), Frames.Mac(other), Frames.Ip(other), Frames.Ip(me), 26512, 26512, Hex(w[1])));
                            break;
                        case "P":
                            other = int.Parse(w[1]) - 1;
                            if (other == me || (mask >> other & 1) == 0) continue;
                            Append(want, bare.OnPad(Hex(w[2]), byte.Parse(w[1]), t));
                            rig.Carrier.PeerSends(other, RaceFrame(other, me, Hex(w[2])));
                            break;
                        case "D":
                            mask &= ~(1 << (int.Parse(w[1]) - 1));
                            rig.Switch.SetSlotTable(new SlotTable(me, mask));
                            goto case "T";
                        case "T":
                            Append(want, bare.DropMissing(mask, t));
                            Append(want, bare.OnTick(t));
                            rig.Switch.Tick();
                            break;
                    }
                    int g = 0;
                    int c = 0;
                    for (int i = 0; i < want.Count; i++)
                    {
                        if (want[i].Kind == SiteActionKind.Game)
                        {
                            Check.True(g < rig.Port.Delivered.Count, "given to the game after " + text);
                            byte[] f = rig.Port.Delivered[g++];
                            if (w[0] == "N")
                            {
                                Check.BytesEqual(want[i].Data, Bytes.Slice(f, 42, f.Length - 42), "passed on as it came");
                                continue;
                            }
                            int source = bare.RingSource - 1;
                            Check.BytesEqual(Frames.Udp(Frames.Mac(me), Frames.Mac(source), Frames.Ip(source), Frames.Ip(me), 26512, 26512, want[i].Data), Normal(f), "frame for the game after " + text);
                            toGame++;
                        }
                        else
                        {
                            Check.True(c < rig.Carrier.Sends.Count, "sent to the others after " + text + " (site " + sites + ", " + rig.Switch.GetStats().FromGameDropped + " dropped, want " + want[i].Kind + " to " + want[i].To + ", mask " + mask + ", item " + i + " of " + want.Count + ")");
                            RecordingCarrier.Sent sent = rig.Carrier.Sends[c++];
                            if (want[i].Kind == SiteActionKind.Net) Check.BytesEqual(original, sent.Frame, "passed on as the game sent it");
                            else
                            {
                                Check.Equal(1 << (want[i].To - 1), sent.Mask, "to one player");
                                Check.BytesEqual(RaceFrame(me, want[i].To - 1, want[i].Data), sent.Frame, "race message after " + text);
                                toPeers++;
                            }
                            Check.False(sent.Duplicate, "the site repeats what needs repeating itself");
                        }
                    }
                    Check.Equal(g, rig.Port.Delivered.Count, "nothing more for the game after " + text);
                    Check.Equal(c, rig.Carrier.Sends.Count, "nothing more for the others after " + text);
                }
            }
            Check.True(toGame > 5000 && toPeers > 5000, "enough happened: " + toGame + " / " + toPeers);
        }

        private static void Append(List<SiteAction> all, List<SiteAction> more)
        {
            if (more != null) all.AddRange(more);
        }

        /// <summary>A recorded race is played up to a packet for the game, which then never answers.</summary>
        private static void HungGame()
        {
            Rig rig = null;
            int me = 0;
            int given = 0;
            using (StreamReader reader = new StreamReader(new GZipStream(File.OpenRead(FindRecording()), CompressionMode.Decompress)))
            {
                string text;
                while ((text = reader.ReadLine()) != null)
                {
                    string[] w = text.Split(' ');
                    if (w[0] == "C")
                    {
                        given = 0;                           // the last session was too short, or somebody left it
                        me = int.Parse(w[1]);
                        rig = RaceRig(me, 0xFF, int.Parse(w[2]));
                    }
                    if (w[0] != "T" && w[0] != "L" && w[0] != "P") continue;
                    long at = 5000 + (long)(Time(w[w.Length - 1]) * 1000);
                    if (at > rig.Clock.NowMs) rig.Clock.Advance(at - rig.Clock.NowMs);
                    int before = rig.Port.Delivered.Count;
                    int other = w[0] == "T" ? 0 : int.Parse(w[1]) - 1;
                    if (w[0] == "T") rig.Switch.Tick();
                    else if (w[0] == "L") rig.Port.GameSends(Frames.Udp(Frames.Mac(other), Frames.Mac(me), Frames.Ip(me), Frames.Ip(other), 26512, 26512, Hex(w[2])));
                    else rig.Carrier.PeerSends(other, RaceFrame(other, me, Hex(w[2])));
                    given += rig.Port.Delivered.Count - before;
                    if (given > 200 && rig.Port.Delivered.Count > before && rig.Port.Delivered[before][42] == 3) break;
                }
            }
            Check.True(given > 200, "a recorded session that is long enough");
            GameStage racing = rig.Switch.Stage;
            Check.True(racing == GameStage.Racing || racing == GameStage.Linked, "in a race: " + racing);
            rig.Advance(5900);
            Check.True(rig.Switch.Stage == GameStage.Racing || rig.Switch.Stage == GameStage.Linked, "a short stall is nothing");
            rig.Advance(200);
            Check.Equal(GameStage.Booted, rig.Switch.Stage, "after six seconds the others are told not to wait");
        }

        /// <summary>The console before the empty seat asks for its address again: answered on this PC.</summary>
        private static void AddressOfTheGone()
        {
            Rig rig = RaceRig(0, 7, 3);
            byte[] sync = new byte[8 + 12];
            sync[0] = 2;
            sync[1] = 3;
            for (int i = 0; i < 3; i++) Buffer.BlockCopy(Frames.Ip(i), 0, sync, 8 + 4 * i, 4);
            rig.Port.GameSends(Frames.Udp(Frames.Mac(1), Frames.Mac(0), Frames.Ip(0), Frames.Ip(1), 26512, 26512, sync));
            rig.Port.ClearDelivered();
            byte[] ask = Frames.ArpRequest(0, Frames.Ip(1));
            rig.Port.GameSends(ask);
            Check.Equal(0, rig.Port.Delivered.Count, "a player who is there answers for themselves");
            Check.BytesEqual(ask, rig.Carrier.Last.Frame, "asked over the network");
            rig.Switch.SetSlotTable(new SlotTable(0, 5));
            int sent = rig.Carrier.Count;
            rig.Port.GameSends(ask);
            Check.Equal(sent, rig.Carrier.Count, "nobody else is bothered");
            Check.Equal(1, rig.Port.Delivered.Count, "one answer");
            Check.BytesEqual(Frames.ArpReply(1, 0), Bytes.Slice(rig.Port.Delivered[0], 0, 42), "the answer the player would have given");
            rig.Port.GameSends(Frames.ArpRequest(0, Frames.Ip(5)));
            Check.Equal(1, rig.Port.Delivered.Count, "somebody who was never in the race is not answered for");
            rig.CheckAccounting("addresses");
        }

        /// <summary>A frame built again from its parts by the test's own builder, so that every header byte is compared except the ones that carry no meaning.</summary>
        private static byte[] Normal(byte[] f)
        {
            Check.True(Frames.IpChecksumOk(f) && Frames.TransportChecksumOk(f), "checksums");
            return Frames.Udp(Bytes.Slice(f, 0, 6), Bytes.Slice(f, 6, 6), Bytes.Slice(f, 26, 4), Bytes.Slice(f, 30, 4), Bytes.ReadU16(f, 34), Bytes.ReadU16(f, 36), Bytes.Slice(f, 42, f.Length - 42));
        }

        /// <summary>The game, two players and the timer on their own threads, while the room changes: no deadlock, no exception, every frame counted.</summary>
        private static void SwitchThreads()
        {
            Rig rig = RaceRig(0, 7, 3);
            rig.Port.KeepDelivered = false;
            Exception failure = null;
            bool stop = false;
            byte[] sync = new byte[8 + 12];
            sync[0] = 2;
            sync[1] = 3;
            for (int i = 0; i < 3; i++) Buffer.BlockCopy(Frames.Ip(i), 0, sync, 8 + 4 * i, 4);
            System.Threading.ThreadStart[] jobs =
            {
                delegate
                {
                    Random r = new Random(1);
                    while (!stop)
                    {
                        byte[] p = sync;
                        if (r.Next(50) != 0) { p = new byte[r.Next(1, 90)]; r.NextBytes(p); p[0] = (byte)r.Next(1, 7); }
                        rig.Port.GameSends(Frames.Udp(Frames.Mac(1), Frames.Mac(0), Frames.Ip(0), Frames.Ip(1), 26512, 26512, p));
                    }
                },
                delegate { Peer(rig, 1, delegate { return stop; }); },
                delegate { Peer(rig, 2, delegate { return stop; }); },
                delegate { while (!stop) { rig.Clock.Advance(1); rig.Switch.Tick(); rig.Switch.GetStats(); } },
                delegate
                {
                    Random r = new Random(4);
                    while (!stop)
                    {
                        System.Threading.Thread.Sleep(2);
                        int what = r.Next(10);
                        if (what < 5) rig.Switch.SetSlotTable(new SlotTable(0, 1 | r.Next(4) << 1));
                        else if (what == 5) { rig.Switch.Hold(); rig.Switch.Release(); }
                        else if (what == 6) { rig.Port.LoseGame("test"); rig.Port.AttachGame(); }
                        else if (what == 7) { SwitchOptions o = new SwitchOptions(); o.InputDelayFrames = r.Next(5); rig.Switch.SetOptions(o); }
                    }
                }
            };
            List<System.Threading.Thread> threads = new List<System.Threading.Thread>();
            for (int i = 0; i < jobs.Length; i++)
            {
                System.Threading.ThreadStart job = jobs[i];
                System.Threading.Thread th = new System.Threading.Thread(delegate() { try { job(); } catch (Exception e) { failure = e; stop = true; } });
                th.IsBackground = true;
                threads.Add(th);
                th.Start();
            }
            System.Threading.Thread.Sleep(3000);
            stop = true;
            for (int i = 0; i < threads.Count; i++) Check.True(threads[i].Join(5000), "thread " + i + " ends");
            if (failure != null) throw failure;
            rig.CheckAccounting("at the end");
        }

        private static void Peer(Rig rig, int slot, Func<bool> stopped)
        {
            Random r = new Random(slot + 10);
            while (!stopped())
            {
                byte[] m = new byte[r.Next(1, 70)];
                r.NextBytes(m);
                m[0] = (byte)(r.Next(2) == 0 ? 0xD1 : 0xD2);
                if (m.Length > 1) m[1] = (byte)(r.Next(3) << 4 | r.Next(8));
                if (r.Next(4) != 0) rig.Carrier.PeerSends(slot, RaceFrame(slot, 0, m));
                else rig.Carrier.PeerSends(slot, Frames.Udp(Frames.Mac(0), Frames.Mac(slot), Frames.Ip(slot), Frames.Ip(0), 26512, 26512, m));
            }
        }

        private static void Garbage()
        {
            Random rnd = new Random(5);
            for (int round = 0; round < 200; round++)
            {
                RaceSite site = new RaceSite(1, 2 + rnd.Next(3), rnd.Next(2) == 0);
                byte[] sync = new byte[8 + 4 * 3];
                sync[0] = 2;
                sync[1] = 3;
                for (int i = 0; i < 3; i++)
                {
                    sync[8 + 4 * i] = 10;
                    sync[9 + 4 * i] = 77;
                    sync[10 + 4 * i] = 1;
                    sync[11 + 4 * i] = (byte)(i + 1);
                }
                site.OnLocal(sync, 3, 1.0);
                Check.Equal(3, site.Players, "in a session");
                double t = 1.0;
                for (int k = 0; k < 300; k++)
                {
                    byte[] m = new byte[rnd.Next(60)];
                    rnd.NextBytes(m);
                    if (m.Length > 1 && rnd.Next(3) > 0)
                    {
                        m[0] = (byte)(rnd.Next(2) == 0 ? 0xD1 : 0xD2);
                        m[1] = (byte)(rnd.Next(4) << 4 | rnd.Next(16));
                    }
                    t += 0.002;
                    site.OnPad(m, (byte)rnd.Next(1, 9), t);
                    site.OnNet(m, t);
                    site.OnLocal(m, 1, t);
                    site.OnTick(t);
                    if (rnd.Next(100) == 0) site.Drop((byte)rnd.Next(1, 9), t);
                }
            }
        }
    }
}
