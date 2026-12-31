using System;
using System.Collections.Generic;

namespace Ddo.NetL2
{
    internal enum SiteActionKind
    {
        /// <summary>Forward the game's own payload to that player, unchanged.</summary>
        Net = 0,
        /// <summary>Send this app-to-app message to that player's app (never to a game).</summary>
        Pad = 1,
        /// <summary>Hand this payload to the local console (UDP 26512, from another console's address).</summary>
        Game = 2
    }

    internal struct SiteAction
    {
        public SiteActionKind Kind;
        /// <summary>Net and Pad: last byte of the target's address (slot + 1).</summary>
        public byte To;
        public byte[] Data;
    }

    internal enum SitePhase { Idle = 0, Syncing = 1, Run = 2, Sleeping = 3, Waking = 4 }

    /// <summary>
    /// What this player's app does with the game's race traffic (UDP 26512): the "ring bypass".
    ///
    /// In the game every frame's button presses travel round a ring of consoles, 2n-2 network hops in
    /// a row, which is far too slow for the internet. Here each app ends that ring locally: it asks its
    /// own console for its presses, sends them straight to everybody, and hands its console the
    /// finished set as soon as all of them are here. One hop per frame, whatever the number of players.
    ///
    /// A line-by-line twin of bypass/site26512.py, where the reasoning and the simulations are. The
    /// self-test replays recorded sessions of that file and compares every byte; change both together.
    /// Pure logic: no sockets, no clock (times are seconds, passed in), no locking of its own.
    /// Only addresses 10.77.1.x occur, so a console is named by the last byte of its address.
    /// </summary>
    internal sealed class RaceSite
    {
        private const int Link = 1, Sync = 2, Pad = 3, Sleep = 4, Awake = 5;
        private const int MPads = 0xD1, MCtl = 0xD2;
        private const int HdrBytes = 18, CtlBytes = 6;
        private const int SyncAsk = 1, SyncDone = 2, SleepAsk = 3, SleepDone = 4, AwakeAsk = 5, AwakeDone = 6, DropAsk = 7;
        private const int FCheckKnown = 1, FHave = 2, FFinal = 4, FNone = 8;
        private const int MaxFrames = 16, Remembered = 3;

        private const double SecondCopy = 0.006, Resend = 0.016, AskAgain = 0.022, HandAgain = 0.019;
        private const double GiveEvery = 0.030, AssumeJoined = 0.25, DropEvery = 0.040, CallsStopped = 1.0;

        private struct Sample
        {
            public byte[] Pads;
            public int Sleep;
            public Sample(byte[] pads, int sleep) { Pads = pads; Sleep = sleep; }
        }

        private static readonly byte[] NoPads = new byte[8];

        private readonly byte me;
        private readonly int delay;
        private readonly int window;
        private readonly bool ownCheck;

        private int n;
        private byte[] order = new byte[0];
        private int seat = -1;
        private int tag = -1;
        private int epoch;
        private readonly Dictionary<int, byte[]> early = new Dictionary<int, byte[]>();
        private int gone, frozen, closed;             // bit = seat
        private bool joining;
        private int joinTag;
        private double joinFirst, joinLast;

        private Dictionary<int, Sample>[] data = new Dictionary<int, Sample>[0];
        private Dictionary<int, byte[]>[] checks = new Dictionary<int, byte[]>[0];
        private int last;
        private readonly SortedDictionary<int, Sample> ahead = new SortedDictionary<int, Sample>();
        private double newT, handedT, fedT, sentT, dropT, givenT, backT, driveT;
        private bool copyDue, backGiven;
        /// <summary>A frame in which everybody asked to sleep has been handed over: this race (or menu) is at its end.</summary>
        private bool ending;
        /// <summary>When my console, asleep, was last told to wake up; -1 if it has not been.</summary>
        private double calledT;
        private double copyAt;
        private int done, asked, answers, sinceBack;
        private readonly int[] final = new int[Proto.MaxPlayers];
        private readonly int[] haves = new int[Proto.MaxPlayers];
        private List<SiteAction> outList;

        public RaceSite(int slot, int delay, bool ownCheck)
        {
            me = (byte)(slot + 1);
            this.delay = delay;
            this.ownCheck = ownCheck;
            window = Math.Min(2 * delay, MaxFrames);
            Phase = SitePhase.Idle;
            NoSession();
        }

        public SitePhase Phase { get; private set; }
        public int Players { get { return n; } }
        public int Delay { get { return delay; } }
        /// <summary>Races and menus started so far in this session.</summary>
        public int Epoch { get { return epoch; } }
        /// <summary>Frames of this epoch everybody's presses were here for.</summary>
        public int FramesDone { get { return done; } }
        /// <summary>The consoles worked out different positions: they are no longer playing the same race.</summary>
        public bool Desync { get; private set; }
        public int DesyncEpoch { get; private set; }
        public int DesyncFrame { get; private set; }

        /// <summary>
        /// The game goes link screen, menus, race, menus, race ... and starts counting its frames anew each
        /// time, so epoch 1 is the link screen, even ones are menus and the odd ones after that are races.
        /// </summary>
        private bool InMenus { get { return (epoch & 1) == 0; } }

        /// <summary>
        /// Is this what a console sends once somebody has pressed START? On its link screen ("N systems are connected") it
        /// sends 60 packets a second as well, and START itself is a packet of its own.
        /// </summary>
        public static bool IsAfterStart(byte[] payload) { return payload.Length > 0 && payload[0] != Link && payload[0] != Sync; }

        /// <summary>In the menus now, with my player's buttons standing in for the first console's, because that player is gone.</summary>
        public bool ChoosesForTheGone { get { return n >= 2 && Phase == SitePhase.Run && InMenus && Has(closed, 0) && StandIn(gone) == seat; } }

        /// <summary>
        /// Between two races, and everybody waits for my own game: the first console has to come back from loading by
        /// itself, any other has to answer while it is being called. (Called before it had loaded, and then no more
        /// because the first console went silent, it owes nothing.) Loading takes about a second.
        /// </summary>
        public bool IsGameAwaited(double t)
        {
            if (n < 2) return false;
            if (Head) return Phase == SitePhase.Sleeping || Phase == SitePhase.Waking;
            return Phase == SitePhase.Sleeping && calledT >= 0.0 && t - calledT < CallsStopped;
        }

        // ---- session and epoch ------------------------------------------------------------------

        private void NoSession()
        {
            Phase = SitePhase.Idle;
            n = 0;
            order = new byte[0];
            seat = -1;
            tag = -1;
            epoch = 0;
            early.Clear();
            gone = frozen = closed = 0;
            joining = false;
            ResetEpoch(0.0);
        }

        private void ResetEpoch(double t)
        {
            data = new Dictionary<int, Sample>[n];
            checks = new Dictionary<int, byte[]>[n];
            for (int i = 0; i < n; i++)
            {
                data[i] = new Dictionary<int, Sample>();
                checks[i] = new Dictionary<int, byte[]>();
            }
            last = -1;
            ahead.Clear();
            newT = handedT = fedT = sentT = dropT = driveT = t;
            ending = false;
            calledT = -1.0;
            done = 0;
            asked = 0;
            copyDue = false;
            for (int i = 0; i < final.Length; i++)
            {
                final[i] = -1;
                haves[i] = 0;
            }
            ResetAnswers();
            givenT = -1.0;
        }

        private void ResetAnswers()
        {
            answers = 0;
            backGiven = false;
            sinceBack = 0;
        }

        private void Session(byte[] newOrder, int newTag, double t)
        {
            NoSession();
            n = newOrder.Length;
            order = newOrder;
            tag = newTag;
            seat = Array.IndexOf(order, me);
            Phase = SitePhase.Syncing;
            ResetEpoch(t);
        }

        private bool Head { get { return seat == 0; } }

        private bool AllAnswered()
        {
            int all = (1 << n) - 1;
            return ((answers | gone | (1 << seat)) & all) == all;
        }

        /// <summary>
        /// The seat that settles what a leaving player's last frame was: the lowest address of those who
        /// are still there. That is the room's host, until its own game is gone.
        /// </summary>
        private int Lead { get { return Lowest(gone); } }

        /// <summary>
        /// The seat that sends everybody to sleep at the end of a race and wakes them when they have
        /// loaded. The game's first console does both by itself; when it is gone, the lead's app does
        /// what that console would have done.
        /// </summary>
        private int Driver { get { return Has(gone, 0) ? Lead : 0; } }

        /// <summary>The seat with the lowest address, leaving some out; -1 if that leaves nobody.</summary>
        private int Lowest(int without)
        {
            int best = -1;
            for (int i = 0; i < n; i++) if (!Has(without, i) && (best < 0 || order[i] < order[best])) best = i;
            return best;
        }

        /// <summary>Whose buttons count for the first console's in the menus when that player is gone.</summary>
        private int StandIn(int without) { return Lowest(without | 1); }

        private void OpenEpoch(int number, double t)
        {
            epoch = number;
            Phase = SitePhase.Run;
            ResetEpoch(t);
        }

        // ---- the outside ---------------------------------------------------------------------------

        /// <summary>A payload my console sent to another console.</summary>
        public List<SiteAction> OnLocal(byte[] p, byte to, double t)
        {
            Begin();
            int k = p.Length > 0 ? p[0] : 0;
            if (k == Pad) LocalToken(p, t);
            else if (k == Sync) LocalSync(p, t);
            else if (k == Sleep) LocalSleep(t);
            else if (k == Awake) LocalAwake(t);
            else
            {
                if (k == Link && Phase != SitePhase.Idle) NoSession();     // it is looking for others again
                Add(SiteActionKind.Net, to, p);
            }
            return End();
        }

        /// <summary>A game payload that came over the network as itself. Only Link and Halt do.</summary>
        public List<SiteAction> OnNet(byte[] p, double t)
        {
            Begin();
            int k = p.Length > 0 ? p[0] : 0;
            if (k != Sync && k != Pad && k != Sleep && k != Awake) Add(SiteActionKind.Game, 0, p);
            return End();
        }

        /// <summary>A message from another player's app. from = last byte of that player's address; a message that claims another seat is dropped.</summary>
        public List<SiteAction> OnPad(byte[] m, byte from, double t)
        {
            Begin();
            if (SenderFits(m, from)) FromSite(m, t);
            return End();
        }

        /// <summary>Call this every few milliseconds.</summary>
        public List<SiteAction> OnTick(double t)
        {
            Begin();
            Tick(t);
            return End();
        }

        /// <summary>Drops everybody of this session who is not in the room (bit = slot). Cheap; call it often.</summary>
        public List<SiteAction> DropMissing(int slotMask, double t)
        {
            for (int i = 0; i < n; i++)
            {
                if (!Has(slotMask, order[i] - 1) && !Has(gone, i) && i != seat) return Drop(order[i], t);
            }
            return null;
        }

        /// <summary>My game counts this console among the players of the running session, here or gone.</summary>
        public bool InRing(int address)
        {
            return n >= 2 && address >= 0 && Array.IndexOf(order, (byte)address) >= 0;
        }

        /// <summary>Last address byte of a console my game believes a race packet can come from: the one before it in the ring.</summary>
        public byte RingSource
        {
            get { return n >= 2 ? order[(seat + n - 1) % n] : (byte)(me != 1 ? 1 : 2); }
        }

        /// <summary>The room says this player is gone for good.</summary>
        public List<SiteAction> Drop(byte address, double t)
        {
            Begin();
            int s = Array.IndexOf(order, address);
            if (n >= 2 && address != me && s >= 0 && !Has(gone, s))
            {
                gone |= 1 << s;
                early.Remove(s);
                Settle(t);
            }
            return End();
        }

        private void Begin() { outList = null; }

        private List<SiteAction> End()
        {
            List<SiteAction> r = outList;
            outList = null;
            return r;
        }

        private void Add(SiteActionKind kind, byte to, byte[] payload)
        {
            SiteAction a = new SiteAction();
            a.Kind = kind;
            a.To = to;
            a.Data = payload;
            if (outList == null) outList = new List<SiteAction>();
            outList.Add(a);
        }

        private static bool Has(int mask, int s) { return (mask >> s & 1) != 0; }

        private bool SenderFits(byte[] m, byte from)
        {
            if (m == null || m.Length < CtlBytes) return false;
            int s = m[1] >> 4;
            if (m[0] == MCtl)
            {
                if ((m[1] & 15) != SyncAsk) return s < n && order[s] == from;
                return m.Length > CtlBytes + 12 && m[CtlBytes + 11] == from;     // the head comes first in its own Sync
            }
            if (m.Length < HdrBytes) return false;
            if ((m[15] & (FHave | FFinal)) != 0) s = m[m.Length - 1];
            return s < n && order[s] == from;
        }

        // ---- from my console -------------------------------------------------------------------------

        /// <summary>The console addresses in a Sync packet, in ring order, or null if it is not a sound one.</summary>
        private static byte[] SyncOrder(byte[] p, int at)
        {
            int length = p.Length - at;
            if (length < 8 || p[at] != Sync || p[at + 1] < 2 || p[at + 1] > 8 || length < 8 + 4 * p[at + 1]) return null;
            byte[] o = new byte[p[at + 1]];
            int seen = 0;
            for (int i = 0; i < o.Length; i++)
            {
                int q = at + 8 + 4 * i;
                int host = p[q + 3];
                if (p[q] != 10 || p[q + 1] != 77 || p[q + 2] != 1 || host < 1 || host > Proto.MaxPlayers || Has(seen, host)) return null;
                seen |= 1 << host;
                o[i] = (byte)host;
            }
            return o;
        }

        private int SyncTag(byte[] p, int at)
        {
            uint c = 0xFFFFFFFF;
            int end = at + 8 + 4 * p[at + 1];
            for (int i = at; i < end; i++) c = CrcStep(c, p[i]);
            c = CrcStep(c, (byte)delay);
            return (int)(~c & 0xFFFF);
        }

        private static uint CrcStep(uint c, byte b)
        {
            c ^= b;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            return c;
        }

        private void LocalSync(byte[] p, double t)
        {
            byte[] o = SyncOrder(p, 0);
            if (o == null || Array.IndexOf(o, me) < 0) return;
            int g = SyncTag(p, 0);
            if (o[0] == me)
            {
                if (g != tag || Phase != SitePhase.Syncing && Phase != SitePhase.Run) Session(o, g, t);
                if (AllAnswered()) Add(SiteActionKind.Game, 0, p);
                else AskSites(SyncAsk, p);
                return;
            }
            if (g == tag && Phase != SitePhase.Idle) TellDriver(SyncDone);
            else Joined(o, g, t);
        }

        private void Joined(byte[] o, int g, double t)
        {
            Session(o, g, t);
            OpenEpoch(1, t);
            TellDriver(SyncDone);
            Ask(0, t);
        }

        private void LocalSleep(double t)
        {
            if (n < 2) return;
            if (Phase == SitePhase.Run)
            {
                Phase = SitePhase.Sleeping;
                ResetAnswers();
            }
            if (!Head) TellDriver(SleepDone);
            else if (AllAnswered()) Add(SiteActionKind.Game, 0, new byte[] { Sleep, 0, 0, 0 });
            else AskSites(SleepAsk, null);
        }

        private void LocalAwake(double t)
        {
            if (n < 2) return;
            if (!Head)
            {
                if (Phase == SitePhase.Run) return;
                if (Phase != SitePhase.Waking) ResetAnswers();
                Phase = SitePhase.Waking;
                TellDriver(AwakeDone);
                return;
            }
            if (Phase != SitePhase.Waking)
            {
                Phase = SitePhase.Waking;
                ResetAnswers();
            }
            if (backGiven) sinceBack++;
            if (AllAnswered()) AwakeBack(t);
            else AskSites(AwakeAsk, null);
        }

        private void AwakeBack(double t)
        {
            if (backGiven && (sinceBack < 8 || t - backT < 0.1)) return;
            backGiven = true;
            backT = t;
            sinceBack = 0;
            Add(SiteActionKind.Game, 0, new byte[] { Awake, 0, 0, 0 });
        }

        private void LocalToken(byte[] p, double t)
        {
            if (n < 2 || p.Length < 24 || p[1] >> 4 != 1) return;
            int f8 = p[3];
            if (Head && (Phase == SitePhase.Syncing || Phase == SitePhase.Waking))
            {
                if (f8 > delay) return;
                OpenEpoch(epoch + 1, t);
                List<byte[]> kept = new List<byte[]>(early.Values);
                early.Clear();
                List<SiteAction> mine = outList;
                for (int i = 0; i < kept.Count; i++) FromSite(kept[i], t);
                outList = mine;
            }
            else if (Phase != SitePhase.Run) return;

            int step = last >= 0 ? (f8 - last) & 255 : f8 + 1;
            if (step >= 128) return;
            if (step == 0)
            {
                StillWaiting(t);
                return;
            }
            int f = last + step;
            if ((Head || ownCheck) && !checks[seat].ContainsKey(f)) checks[seat][f] = Part(p, 4, 4);
            if (!ahead.ContainsKey(f)) ahead[f] = new Sample(Part(p, 8, 8), p[2] & 1);
            if (Head && (p[1] & 15) != 0 && step > 1 && !ahead.ContainsKey(f - 1)) ahead[f - 1] = new Sample(Part(p, 16, 8), p[2] & 1);
            Advance(t);
        }

        private static byte[] Part(byte[] b, int at, int count)
        {
            byte[] r = new byte[count];
            Buffer.BlockCopy(b, at, r, 0, count);
            return r;
        }

        private void Advance(double t)
        {
            int before = last;
            while (ahead.Count > 0)
            {
                int f = last + 1;
                Sample got;
                if (ahead.TryGetValue(f, out got))
                {
                    ahead.Remove(f);
                }
                else
                {
                    int newest = f;
                    foreach (int x in ahead.Keys) newest = x;
                    if (newest - f < Remembered) break;
                    if (!data[seat].TryGetValue(f - 1, out got)) got = new Sample(NoPads, 0);
                }
                if (f < 2) got = new Sample(NoPads, got.Sleep);
                data[seat][f] = got;
                last = f;
            }
            if (last > before)
            {
                newT = t;
                asked = 0;
                PadsOut(t);
                copyDue = true;
                copyAt = t + SecondCopy;
            }
            if (!Head || ahead.Count > 0) Ask(last + 1, t);
            Finish(t);
        }

        private void StillWaiting(double t)
        {
            if (t - handedT >= HandAgain) HandOverAgain(t);
            if (!Head) Ask(last + 1, t);
        }

        // ---- to my console -----------------------------------------------------------------------------

        private void Ask(int f, double t)
        {
            fedT = t;
            Add(SiteActionKind.Game, 0, new byte[] { Pad, 1, 0, (byte)f, 0, 0, 0, 0 });
        }

        private byte[] Finished(int f)
        {
            byte[] b = new byte[8 + 16 * n];
            b[0] = Pad;
            b[1] = (byte)(n << 4);
            b[3] = (byte)f;
            byte[] c;
            if (checks[0].TryGetValue(f, out c)) Buffer.BlockCopy(c, 0, b, 4, 4);
            for (int s = 0; s < n; s++)
            {
                Sample now = data[s][f];
                if (now.Sleep != 0) b[2] |= (byte)(1 << s);
                Buffer.BlockCopy(now.Pads, 0, b, 8 + 16 * s, 8);
                Sample before;
                if (data[s].TryGetValue(f - 1, out before)) Buffer.BlockCopy(before.Pads, 0, b, 16 + 16 * s, 8);
            }
            return b;
        }

        private void Finish(double t)
        {
            while (HaveAll())
            {
                byte[] frame = Finished(done);
                Add(SiteActionKind.Game, 0, frame);
                if (frame[2] == (1 << n) - 1) ending = true;
                handedT = t;
                Compare(done);
                done++;
                int old = done - 2 * window - 2;
                for (int s = 0; s < n; s++)
                {
                    data[s].Remove(old);
                    checks[s].Remove(old - 64);
                }
            }
        }

        /// <summary>
        /// Everybody's buttons for the next frame are here. A player who is gone presses nothing and is ready
        /// to sleep, on every site from the same frame on. In the menus, though, only the first console can move
        /// on, so there another player's buttons count for it as well.
        /// </summary>
        private bool HaveAll()
        {
            int empty = 0;
            for (int s = 0; s < n; s++)
            {
                if (data[s].ContainsKey(done)) continue;
                if (!Has(closed, s) || done <= final[s]) return false;
                empty |= 1 << s;
            }
            for (int s = 0; s < n; s++) if (Has(empty, s)) data[s][done] = new Sample(NoPads, 1);
            if (Has(empty, 0) && InMenus) data[0][done] = new Sample(data[StandIn(empty)][done].Pads, 1);
            return true;
        }

        private void HandOverAgain(double t)
        {
            int first = Math.Max(0, last - (delay - 1));
            if (done <= first) return;
            handedT = t;
            for (int f = first; f < done; f++) Add(SiteActionKind.Game, 0, Finished(f));
        }

        private void Store(int s, int f, byte[] pads, int sleep)
        {
            if (f >= done && !data[s].ContainsKey(f)) data[s][f] = new Sample(pads, sleep);
        }

        private void Compare(int f)
        {
            if (Desync) return;
            byte[] one = null;
            for (int s = 0; s < n; s++)
            {
                byte[] c;
                // Somebody who is gone may have had a last button that never reached the others.
                if (Has(gone, s) || !checks[s].TryGetValue(f, out c)) continue;
                if (one == null)
                {
                    one = c;
                    continue;
                }
                if (one[0] == c[0] && one[1] == c[1] && one[2] == c[2] && one[3] == c[3]) continue;
                Desync = true;
                DesyncEpoch = epoch;
                DesyncFrame = f;
                return;
            }
        }

        private void Give(byte[] what, double t)
        {
            if (t - givenT < GiveEvery) return;
            givenT = t;
            Add(SiteActionKind.Game, 0, what);
        }

        // ---- to the other apps ----------------------------------------------------------------------------

        private byte[] Control(int what, byte[] extra)
        {
            byte[] m = new byte[CtlBytes + (extra == null ? 0 : extra.Length)];
            m[0] = MCtl;
            m[1] = (byte)(seat << 4 | what);
            Put16(m, 2, tag);
            Put16(m, 4, epoch);
            if (extra != null) Buffer.BlockCopy(extra, 0, m, CtlBytes, extra.Length);
            return m;
        }

        private void AskSites(int what, byte[] extra)
        {
            byte[] m = Control(what, extra);
            for (int s = 0; s < n; s++) if (s != seat && !Has(answers | gone, s)) Add(SiteActionKind.Pad, order[s], m);
        }

        private void TellDriver(int what)
        {
            int to = Driver;
            if (to != seat) Add(SiteActionKind.Pad, order[to], Control(what, null));
        }

        private void PadsOut(double t)
        {
            sentT = t;
            ToAll(PadsMessage(seat, last, 0, 0));
        }

        private void ToAll(byte[] m)
        {
            for (int s = 0; s < n; s++) if (s != seat && !Has(gone, s)) Add(SiteActionKind.Pad, order[s], m);
        }

        private byte[] PadsMessage(int s, int f, int moreFlags, int extraBytes)
        {
            Dictionary<int, Sample> mine = data[s];
            int count = 0;
            int ports = 0;
            int sleep = 0;
            while (count < window && mine.ContainsKey(f - count))
            {
                Sample x = mine[f - count];
                sleep |= x.Sleep << count;
                for (int port = 0; port < 4; port++) if (x.Pads[2 * port] != 0 || x.Pads[2 * port + 1] != 0) ports |= 1 << port;
                count++;
            }
            int per = 0;
            for (int port = 0; port < 4; port++) if (Has(ports, port)) per += 2;
            byte[] m = new byte[HdrBytes + per * count + extraBytes];
            byte[] check = null;
            if (moreFlags == 0) checks[s].TryGetValue(f, out check);
            Header(m, s, count, f, ports, (check != null ? FCheckKnown : 0) | moreFlags, sleep);
            if (check != null) Buffer.BlockCopy(check, 0, m, 10, 4);
            int o = HdrBytes;
            for (int k = 0; k < count; k++)
            {
                byte[] pads = mine[f - k].Pads;
                for (int port = 0; port < 4; port++)
                {
                    if (!Has(ports, port)) continue;
                    m[o++] = pads[2 * port];
                    m[o++] = pads[2 * port + 1];
                }
            }
            return m;
        }

        // kind, seat<<4|count-1, tag (2), epoch (2), newest frame (4), check (4), ports, flags, sleep bits (2)
        private void Header(byte[] m, int s, int count, int f, int ports, int flags, int sleep)
        {
            m[0] = MPads;
            m[1] = (byte)(s << 4 | (count - 1));
            Put16(m, 2, tag);
            Put16(m, 4, epoch);
            m[6] = (byte)(f >> 24);
            m[7] = (byte)(f >> 16);
            Put16(m, 8, f);
            m[14] = (byte)ports;
            m[15] = (byte)flags;
            Put16(m, 16, sleep);
        }

        private static void Put16(byte[] b, int at, int v)
        {
            b[at] = (byte)(v >> 8);
            b[at + 1] = (byte)v;
        }

        // ---- from the other apps ------------------------------------------------------------------------------

        private void FromSite(byte[] m, double t)
        {
            if (m.Length >= CtlBytes && m[0] == MCtl)
            {
                FromSiteControl(m, t);
                return;
            }
            if (m.Length < HdrBytes || m[0] != MPads) return;
            int s = m[1] >> 4;
            int count = (m[1] & 15) + 1;
            int g = L2Wire.U16(m, 2);
            int e = L2Wire.U16(m, 4);
            uint wide = (uint)L2Wire.U16(m, 6) << 16 | (uint)L2Wire.U16(m, 8);
            int ports = m[14] & 15;
            int flags = m[15];
            int per = 0;
            for (int port = 0; port < 4; port++) if (Has(ports, port)) per += 2;
            bool sound = wide <= 0x7FFFFFFF && wide + 1 >= (uint)count;
            int newest = (int)(wide & 0x7FFFFFFF);
            if ((flags & (FHave | FFinal)) != 0)
            {
                if (sound && m.Length == HdrBytes + per * count + 1) AboutGone(m, s, count, g, e, newest, ports, flags, t);
                return;
            }
            if (g != tag || s >= n || s == seat || Has(frozen, s)) return;
            if (!sound || m.Length != HdrBytes + per * count || e < epoch) return;
            if (e > epoch)
            {
                if (Head)
                {
                    if (e == epoch + 1 && (Phase == SitePhase.Syncing || Phase == SitePhase.Waking)) early[s] = m;
                    return;
                }
                if (Phase != SitePhase.Waking) return;
                OpenEpoch(e, t);
                Ask(0, t);
            }
            else if (Phase != SitePhase.Run) return;
            StoreAll(m, s, count, newest, ports);
            if ((flags & FCheckKnown) != 0) checks[s][newest] = Part(m, 10, 4);
            Finish(t);
        }

        private void StoreAll(byte[] m, int s, int count, int newest, int ports)
        {
            int o = HdrBytes;
            for (int k = 0; k < count; k++)
            {
                byte[] pads = new byte[8];
                for (int port = 0; port < 4; port++)
                {
                    if (!Has(ports, port)) continue;
                    pads[2 * port] = m[o++];
                    pads[2 * port + 1] = m[o++];
                }
                Store(s, newest - k, pads, L2Wire.U16(m, 16) >> k & 1);
            }
        }

        private void FromSiteControl(byte[] m, double t)
        {
            int s = m[1] >> 4;
            int what = m[1] & 15;
            int g = L2Wire.U16(m, 2);
            if (what == SyncAsk)
            {
                SyncAsked(m, t);
                return;
            }
            if (g != tag || n < 2 || s >= n || s == seat) return;
            if (what == SyncDone)
            {
                if (Head && Phase == SitePhase.Syncing) answers |= 1 << s;
                return;
            }
            if (L2Wire.U16(m, 4) != epoch) return;
            if (what == DropAsk)
            {
                if (s != Lead || Phase != SitePhase.Run && Phase != SitePhase.Sleeping || m.Length != CtlBytes + 1) return;
                int left = m[CtlBytes];
                if (left >= n || left == seat || left == s) return;
                gone |= 1 << left;
                frozen |= 1 << left;
                if (!Has(closed, left)) Add(SiteActionKind.Pad, order[s], LastWords(left, FHave));
                else if (LeadHasMoved) Add(SiteActionKind.Pad, order[s], LastWords(left, FFinal));      // the lead before this one settled it
            }
            else if ((what == SleepAsk || what == AwakeAsk) && s == Driver)
            {
                if (what == SleepAsk)
                {
                    if (Phase == SitePhase.Run) Give(new byte[] { Sleep, 1, 0, 0 }, t);
                    else TellDriver(SleepDone);
                }
                else if (Phase == SitePhase.Sleeping) CallMine(t);
                else if (Phase == SitePhase.Waking) TellDriver(AwakeDone);
            }
            else if (what == SleepDone && seat == Driver && Phase == SitePhase.Sleeping)
            {
                answers |= 1 << s;
                if (Head && AllAnswered()) Add(SiteActionKind.Game, 0, new byte[] { Sleep, 0, 0, 0 });
            }
            else if (what == AwakeDone && seat == Driver && Phase == SitePhase.Waking)
            {
                answers |= 1 << s;
                if (Head && AllAnswered()) AwakeBack(t);
            }
        }

        /// <summary>
        /// The first console is gone and I am the lead: my app does what that console did. My own console is
        /// one of the others and takes the same packets from me as it would have taken from the ring.
        /// </summary>
        private void Drive(double t)
        {
            if (Phase == SitePhase.Run)
            {
                if (ending) Give(new byte[] { Sleep, 1, 0, 0 }, t);
                return;
            }
            if (Phase != SitePhase.Sleeping && Phase != SitePhase.Waking) return;
            if (!AllAnswered())
            {
                if (t - driveT < GiveEvery) return;
                driveT = t;
                AskSites(Phase == SitePhase.Sleeping ? SleepAsk : AwakeAsk, null);
            }
            else if (Phase == SitePhase.Sleeping) CallMine(t);
            else
            {
                OpenEpoch(epoch + 1, t);       // the others follow when my first buttons arrive
                Ask(0, t);
            }
        }

        private void CallMine(double t)
        {
            calledT = t;
            Give(new byte[] { Awake, 0, 1, 0 }, t);
        }

        private void SyncAsked(byte[] m, double t)
        {
            byte[] o = SyncOrder(m, CtlBytes);
            if (o == null || Array.IndexOf(o, me) < 0 || o[0] == me) return;
            int g = SyncTag(m, CtlBytes);
            if (g != L2Wire.U16(m, 2)) return;         // its game runs with another input delay
            if (g == tag && Phase != SitePhase.Idle)
            {
                TellDriver(SyncDone);
                return;
            }
            if (!joining || joinTag != g || t - joinLast > 1.0)
            {
                joining = true;
                joinTag = g;
                joinFirst = joinLast = t;
            }
            else if (t - joinFirst >= AssumeJoined)
            {
                Joined(o, g, t);
                return;
            }
            else
            {
                if (t - joinLast < GiveEvery) return;
                joinLast = t;
            }
            Add(SiteActionKind.Game, 0, Part(m, CtlBytes, m.Length - CtlBytes));
        }

        // ---- a player leaves ---------------------------------------------------------------------------------------

        private void Settle(double t)
        {
            dropT = t;
            int lead = Lead;
            for (int s = 0; s < n; s++)
            {
                if (!Has(gone, s) || Has(closed, s)) continue;
                if (seat == lead)
                {
                    frozen |= 1 << s;
                    byte[] m = null;
                    for (int x = 0; x < n; x++)
                    {
                        if (x == seat || Has(gone | haves[s], x)) continue;
                        if (m == null) m = Control(DropAsk, new byte[] { (byte)s });
                        Add(SiteActionKind.Pad, order[x], m);
                    }
                    // While the consoles wake up nothing is closed: that could finish a frame of the race before,
                    // and it would reach a console that has just begun anew. The next race begins with it.
                    if (m != null || Phase != SitePhase.Run && Phase != SitePhase.Sleeping) continue;
                    closed |= 1 << s;
                    final[s] = Newest(s);
                    ToAll(LastWords(s, FFinal));
                    Finish(t);
                }
                else if (Has(frozen, s)) Add(SiteActionKind.Pad, order[lead], LastWords(s, FHave));
            }
        }

        /// <summary>The first lead of this session is gone, so some of what is asked again may be settled already.</summary>
        private bool LeadHasMoved { get { return Has(gone, Lowest(0)); } }

        private int Newest(int s)
        {
            int f = done - 1;
            while (data[s].ContainsKey(f + 1)) f++;
            return f;
        }

        private byte[] LastWords(int s, int flag)
        {
            int f = flag == FFinal ? final[s] : Newest(s);
            byte[] m;
            if (f < 0)
            {
                m = new byte[HdrBytes + 1];
                Header(m, s, 1, 0, 0, flag | FNone, 0);
            }
            else m = PadsMessage(s, f, flag, 1);
            m[m.Length - 1] = (byte)seat;
            return m;
        }

        private void AboutGone(byte[] m, int s, int count, int g, int e, int newest, int ports, int flags, double t)
        {
            int sender = m[m.Length - 1];
            if (g != tag || s >= n || s == seat || sender >= n || sender == s || sender == seat) return;
            if (e != epoch || Phase != SitePhase.Run && Phase != SitePhase.Sleeping) return;
            if ((flags & FHave) != 0)
            {
                if (seat != Lead || !Has(gone, s)) return;
                if (Has(closed, s))
                {
                    Add(SiteActionKind.Pad, order[sender], LastWords(s, FFinal));
                    return;
                }
                if ((flags & FNone) == 0) StoreAll(m, s, count, newest, ports);
                haves[s] |= 1 << sender;
                Settle(t);
                return;
            }
            if (Has(closed, s)) return;
            // I am the lead myself now, and this is the answer to my question: the lead before me had settled it.
            bool settledBefore = seat == Lead && LeadHasMoved && Has(gone, s) && !Has(gone, sender);
            if (sender != Lead && !settledBefore) return;
            gone |= 1 << s;
            frozen |= 1 << s;
            if ((flags & FNone) == 0) StoreAll(m, s, count, newest, ports);
            closed |= 1 << s;
            final[s] = (flags & FNone) != 0 ? -1 : newest;
            if (settledBefore) ToAll(LastWords(s, FFinal));
            Finish(t);
        }

        // ---- time -----------------------------------------------------------------------------------------------------

        private void Tick(double t)
        {
            if (n >= 2 && !Head && seat == Driver) Drive(t);
            if (Phase != SitePhase.Run && Phase != SitePhase.Sleeping) return;
            if (gone != closed && t - dropT >= DropEvery) Settle(t);
            if (last >= 0)
            {
                if (copyDue && t >= copyAt)
                {
                    copyDue = false;
                    PadsOut(t);
                }
                else if (t - sentT >= (Phase == SitePhase.Run ? Resend : 4 * Resend) && t - newT < 10.0) PadsOut(t);
            }
            if (Phase != SitePhase.Run) return;
            if ((!Head || ahead.Count > 0) && t - fedT >= AskAgain)
            {
                asked++;
                Ask(last + 1, t);
                if (asked >= 3 && delay > Remembered)
                {
                    // Perhaps it has forgotten that frame. The newest one it can have reached would tell.
                    Add(SiteActionKind.Game, 0, new byte[] { Pad, 1, 0, (byte)(last + delay), 0, 0, 0, 0 });
                }
            }
            if (t - Math.Max(newT, handedT) >= 2 * HandAgain) HandOverAgain(t);
        }
    }
}
