using System;
using System.Collections.Generic;
using System.Text;

namespace Ddo.NetL2.SelfTest
{
    /// <summary>
    /// A stand-in for the game's LAN race code, ported from bypass/console.py, which was transcribed
    /// from the game routine by routine (re/net). It eats and makes the real UDP 26512 payloads.
    ///
    /// The part on top follows re/menu/FLOW.md, because it decides what the race traffic has to survive:
    ///   link screen -> sleep, load -> menus -> sleep, load -> race -> sleep, load -> menus -> ...
    /// In the menus only the first console of the ring can move on from the title (it reads kart pad 0
    /// only); on the join screen every console joins with its own pad. The race is made up: its state is a
    /// hash of every button of every kart, so two consoles agree exactly when they played the same race.
    /// </summary>
    internal sealed class SimConsole
    {
        private const int Sync = 2, Pad = 3, Sleep = 4, Awake = 5;
        public const double Retrace = 1001.0 / 60000.0;

        private sealed class Node
        {
            public int Valid;
            public int Frame;
            public byte[] Pads = new byte[8];
            public byte[] Check = new byte[4];
        }

        public readonly byte Address;
        private readonly int delay;
        private readonly Random hand;

        public int State = 9;
        private int frame, warm, sampling, sleepReq, stalled, stall, waitedLoaded, waitedToken;
        private byte[] check = new byte[4];
        private byte[] order;
        private int seat;
        private int n = 1;
        private int tokenState;
        private readonly Node[][] q = new Node[8][];
        private readonly int[] cur = new int[8];
        private readonly Node[] own = new Node[3];
        private int ownCur;
        private readonly byte[][] hist = new byte[3][];
        private int histCur;
        private int seed;

        public readonly List<KeyValuePair<byte, byte[]>> Out = new List<KeyValuePair<byte, byte[]>>();
        public readonly List<string> Errors = new List<string>();
        /// <summary>Retraces the game waits before it shows the communication error: 15 s with the app's patch.</summary>
        public int StallLimit = 900;
        public int LongestStall;
        /// <summary>Game frames run.</summary>
        public long Passes;

        // ---- the LAN mode on top
        public string Screen = "link";
        private string next = "title";
        private double loadUntil;
        public double LoadTime = 0.6;
        public int RaceFrames = 240;
        public int JoinFrames = 150;
        /// <summary>One list per time in the menus and per race, in order: a hash per frame.</summary>
        public readonly List<List<uint>> Runs = new List<List<uint>>();
        public readonly List<string> RunNames = new List<string>();
        public int Races;
        public int Joined;
        private uint hash;
        private int joinTimer;
        private readonly bool[] held = new bool[8];
        private byte[][] kart = new byte[8][];
        private int samples;
        private readonly int finger;

        public SimConsole(int slot, int delay, int seed)
        {
            Address = (byte)(slot + 1);
            this.delay = delay;
            this.seed = 17 + slot;
            hand = new Random(seed * 131 + slot);
            finger = hand.Next(40);
            order = new byte[] { Address };
            for (int s = 0; s < 8; s++)
            {
                q[s] = new Node[5];
                for (int i = 0; i < 5; i++)
                {
                    q[s][i] = new Node();
                    q[s][i].Frame = i;
                }
                kart[s] = new byte[8];
            }
            for (int i = 0; i < 3; i++) own[i] = new Node();
        }

        private bool First { get { return n == 1 || seat == 0; } }

        private void Send(byte[] data) { Out.Add(new KeyValuePair<byte, byte[]>(order[(seat + 1) % n], data)); }

        private void Error(string text)
        {
            Errors.Add(text + " on " + Screen);
            State = 0x14;
        }

        public void PressStart(byte[] others)
        {
            order = new byte[others.Length + 1];
            order[0] = Address;
            Array.Copy(others, 0, order, 1, others.Length);
            n = order.Length;
            seat = 0;
            State = 0xB;
        }

        private void DoSleep() { if (State == 0xD) sleepReq = 1; }

        private void DoAwake()
        {
            if (State != 0xF) return;
            State = 0x10;
            frame = warm = 0;
            waitedLoaded = 0;
            for (int s = 0; s < n; s++)
            {
                for (int i = 0; i < 5; i++)
                {
                    q[s][i].Valid = 0;
                    q[s][i].Frame = i;
                }
                cur[s] = 0;
            }
            for (int i = 0; i < 3; i++) own[i].Valid = 0;
            hist[0] = null;
            hist[1] = null;
        }

        // ---- packets in

        public void Receive(byte[] p)
        {
            if (p.Length < 4) return;
            if (p[0] == Sync) ReceiveSync(p);
            else if (p[0] == Pad) ReceivePad(p);
            else if (p[0] == Sleep)
            {
                if (State < 0xD || State >= 0x10) return;
                if (p[1] != 0) Send(new byte[] { Sleep, (byte)(p[1] - 1), p[2], p[3] });
                State = 0xF;
                sleepReq = 0;
            }
            else if (p[0] == Awake)
            {
                if (State != 0xC && State != 0xD && State != 0x10 && State != 0x11) return;
                if (State == 0xD && (Screen == "race" || Screen == "title" || Screen == "join")) Errors.Add("an awake reached a console that is playing");
                if (p[2] != 0)
                {
                    Send(new byte[] { Awake, p[1], (byte)(p[2] - 1), p[3] });
                    State = 0x11;
                    waitedToken = 0;
                }
                else State = 0xC;
                frame = 0;
                sampling = 0;
                check = new byte[4];
            }
        }

        private void ReceiveSync(byte[] p)
        {
            if (State != 9 && State != 0xB) return;
            byte[] list = new byte[p[1]];
            for (int i = 0; i < list.Length; i++) list[i] = p[8 + 4 * i + 3];
            if (list[0] != Address)
            {
                if (State == 0xB && Address <= list[0]) return;
                order = list;
                n = list.Length;
                seat = Math.Max(0, Array.IndexOf(list, Address));
                Send((byte[])p.Clone());
                for (int i = 0; i < n; i++) cur[i] = 0;
                seed = p[3];
            }
            State = 0xC;
            frame = sampling = 0;
            check = new byte[4];
        }

        private void ReceivePad(byte[] p)
        {
            if (State == 0x11) State = 0xC;
            else if (State != 0xC && State != 0xD) return;
            byte[] b = new byte[Math.Max(0x88, p.Length)];
            Array.Copy(p, b, p.Length);
            if ((b[1] >> 4) < n)
            {
                Remember(b, b[3]);
                tokenState = Append(b[3], b) ? 1 : 2;
            }
            if (tokenState == 1 || (b[1] >> 4) == n)
            {
                int mask = (1 << n) - 1;
                if (First && (b[2] & mask) == mask) State = 0xE;
                else if ((b[1] & 15) != 0)
                {
                    PassOn((byte[])b.Clone());
                    tokenState = 0;
                }
            }
            if ((b[1] >> 4) == n) Distribute(b);
        }

        private void Remember(byte[] b, int f)
        {
            if (hist[histCur] != null && hist[histCur][3] == (byte)f) return;
            histCur = (histCur + 1) % 3;
            hist[histCur] = (byte[])b.Clone();
        }

        private void PassOn(byte[] b)
        {
            b[1] = (byte)(b[1] & 0xF0 | (b[1] & 15) - 1);
            byte[] cut = new byte[0x88 - (8 - (b[1] >> 4)) * 16];
            Array.Copy(b, cut, cut.Length);
            Send(cut);
        }

        private bool Append(int f, byte[] b)
        {
            f &= 255;
            int mine = -1;
            for (int k = 0, i = ownCur; k < 3; k++, i = (i + 2) % 3)
            {
                if (own[i].Valid != 1 || own[i].Frame != f) continue;
                mine = i;
                break;
            }
            if (mine < 0) return false;
            byte[] exact = null, before = null, after = null;
            for (int k = 0, i = histCur; k < 3; k++, i = (i + 2) % 3)
            {
                byte[] h = hist[i];
                if (h == null) continue;
                if (h[3] == f)
                {
                    exact = h;
                    break;
                }
                if (h[3] == (f - 1 & 255)) before = h;
                if (h[3] == (f + 1 & 255)) after = h;
            }
            if (exact != null)
            {
                Array.Copy(exact, b, 0x88);
                Array.Copy(own[mine].Check, 0, b, 4, 4);       // the app's patch: every console reports its own check
            }
            else if (before != null && after != null)
            {
                b[0] = before[0];
                b[1] = before[1];
                b[2] = 0;
                b[3] = (byte)f;
                for (int k = 0; k < Math.Min(before[1] >> 4, 8); k++)
                {
                    Array.Copy(after, 16 + 16 * k, b, 8 + 16 * k, 8);
                    Array.Copy(before, 8 + 16 * k, b, 16 + 16 * k, 8);
                }
                Array.Clear(b, 4, 4);
            }
            else return false;
            int c = b[1] >> 4;
            if (c >= 8) return false;
            Array.Copy(own[mine].Pads, 0, b, 8 + 16 * c, 8);
            Array.Copy(own[(mine + 2) % 3].Pads, 0, b, 16 + 16 * c, 8);
            if (sleepReq != 0) b[2] |= (byte)(1 << c);
            else b[2] &= (byte)~(1 << c);
            b[1] = (byte)(b[1] & 15 | c + 1 << 4);
            return true;
        }

        private void Distribute(byte[] b)
        {
            for (int s = 0; s < n; s++)
            {
                for (int k = 0, i = cur[s]; k < 5; k++, i = (i + 1) % 5)
                {
                    if (q[s][i].Frame != b[3]) continue;
                    q[s][i].Valid = 1;
                    q[s][i].Pads = Bytes.Slice(b, 8 + 16 * s, 8);
                    Node p = q[s][(i + 4) % 5];
                    if (p.Frame == (b[3] - 1 & 255) && p.Valid != 1)
                    {
                        p.Valid = 1;
                        p.Pads = Bytes.Slice(b, 16 + 16 * s, 8);
                    }
                    break;
                }
            }
            if (sampling == 0) return;
            for (int k = 0, i = ownCur; k < 3; k++, i = (i + 2) % 3)
            {
                if (own[i].Valid != 1 || own[i].Frame != b[3]) continue;
                if (!Bytes.Same(own[i].Pads, 0, b, 8 + 16 * seat, 8)) Error("its own buttons came back changed");
                break;
            }
        }

        // ---- one video frame

        private byte[] FirstToken()
        {
            byte[] b = new byte[0x88];
            b[0] = Pad;
            b[1] = (byte)((n - 1) * 2 & 15);
            b[3] = (byte)frame;
            Array.Copy(check, 0, b, 4, 4);
            Remember(b, frame);
            tokenState = 2;
            return b;
        }

        private void Answer(byte[] b)
        {
            if (tokenState != 2 || !Append(frame, b)) return;
            int mask = (1 << n) - 1;
            if (First && (b[2] & mask) == mask) State = 0xE;
            else if ((b[1] & 15) != 0) PassOn(b);
            if ((b[1] >> 4) == n) Distribute(b);
            tokenState = 0;
        }

        private void Framework()
        {
            if (State == 0xB && First)
            {
                byte[] b = new byte[40];
                b[0] = Sync;
                b[1] = (byte)n;
                b[3] = (byte)seed;
                for (int i = 0; i < n; i++)
                {
                    b[8 + 4 * i] = 10;
                    b[9 + 4 * i] = 77;
                    b[10 + 4 * i] = 1;
                    b[11 + 4 * i] = order[i];
                }
                Send(b);
            }
            else if (State == 0xC || State == 0xD)
            {
                State = 0xD;
                Answer(First ? FirstToken() : new byte[0x88]);
            }
            else if (State == 0xE && First) Send(new byte[] { Sleep, (byte)(n - 1), 0, 0 });
            else if (State == 0x10)
            {
                if (First) Send(new byte[] { Awake, 0, (byte)(n - 1), 0 });
                if (++waitedLoaded > 2 * StallLimit) Error("communication error: loaded, but never woken");
            }
            else if (State == 0x11 && ++waitedToken > StallLimit) Error("communication error: no token after the awake");
        }

        private bool Ready()
        {
            int want = frame - (delay - 1) & 255;
            for (int s = 0; s < n; s++) if (q[s][cur[s]].Frame != want || q[s][cur[s]].Valid != 1) return false;
            return true;
        }

        private bool Waiting()
        {
            stalled = 1;
            stall++;
            LongestStall = Math.Max(LongestStall, stall);
            if (stall <= StallLimit) return true;
            Error("communication error: the race stood still");
            stalled = 0;
            return true;
        }

        /// <summary>One retrace. True when a game frame ran; its application part is due a few ms later.</summary>
        public bool Tick()
        {
            if (stalled != 0 && State != 0 && State != 0xF && State < 0x13) Answer(First ? FirstToken() : new byte[0x88]);
            if (State == 0x14) return false;
            if (stalled != 0)
            {
                if (State == 0xD && !Ready())
                {
                    Waiting();
                    return false;
                }
                stalled = 0;
                MakeCheck();
                frame = frame + 1 & 255;
                stall = 0;
            }
            else if (State == 0xD)
            {
                if (warm < delay - 1) frame = frame + 1 & 255;
                else
                {
                    stall = 0;
                    MakeCheck();
                    if (!Ready())
                    {
                        Waiting();
                        return false;
                    }
                    frame = frame + 1 & 255;
                }
            }
            return RestOfFrame();
        }

        private bool RestOfFrame()
        {
            for (int s = 0; s < 8; s++)
            {
                bool here = State == 0xD && s < n && q[s][cur[s]].Valid == 1 && warm >= delay - 1;
                kart[s] = here ? q[s][cur[s]].Pads : new byte[8];
            }
            if (State == 0xD)
            {
                if (warm < delay - 1) warm++;
                else
                {
                    int want = frame - delay & 255;
                    for (int s = 0; s < n; s++)
                    {
                        Node x = q[s][cur[s]];
                        if (x.Valid != 1 || x.Frame != want)
                        {
                            Error("no data for a frame");
                            return false;
                        }
                        x.Valid = 2;
                        x.Frame = x.Frame + 5 & 255;
                        cur[s] = (cur[s] + 1) % 5;
                    }
                }
            }
            ownCur = (ownCur + 1) % 3;
            Node nd = own[ownCur];
            nd.Frame = frame;
            nd.Valid = 1;
            nd.Pads = sampling != 0 ? Fingers() : new byte[8];
            if (sampling == 0 && frame != 0) sampling = 1;
            nd.Check = check;
            Framework();
            if (State == 0xD) Passes++;
            return State != 0x14;
        }

        /// <summary>In the menus this player taps A now and then; in a race the buttons are anything.</summary>
        private byte[] Fingers()
        {
            byte[] p = new byte[8];
            samples++;
            if (Screen == "race")
            {
                p[0] = (byte)hand.Next(256);
                p[1] = (byte)hand.Next(4);
            }
            else if ((Screen == "title" || Screen == "join") && (samples + finger) % 40 < 3) p[0] = 1;
            return p;
        }

        private void MakeCheck()
        {
            check = new byte[4];
            if (Screen == "race" && Runs[Runs.Count - 1].Count >= 30) Bytes.WriteU32(check, 0, 0x45000000 | hash & 0x3FFFFF);
        }

        // ---- the LAN mode

        private void GoTo(string where)
        {
            DoSleep();
            Screen = "sleep";
            next = where;
        }

        private bool Pressed(int s)
        {
            bool now = (kart[s][0] & 1) != 0;
            bool fresh = now && !held[s];
            held[s] = now;
            return fresh;
        }

        public void Application(double now)
        {
            if (State == 0x14) return;
            switch (Screen)
            {
                case "link":
                    if (State == 0xD) GoTo("title");
                    return;
                case "sleep":
                    if (State != 0xF) return;
                    Screen = "load";
                    loadUntil = now + LoadTime;
                    return;
                case "load":
                    if (now < loadUntil) return;
                    DoAwake();
                    Screen = "wake";
                    return;
                case "wake":
                    if (State != 0xD) return;
                    Screen = next;
                    Runs.Add(new List<uint>());
                    RunNames.Add(next == "race" ? "race" : "menus");
                    hash = 2166136261u + (uint)seed + (uint)Joined * 7;
                    if (next == "race") return;
                    Joined = 0;
                    joinTimer = 0;
                    Array.Clear(held, 0, held.Length);
                    return;
            }

            for (int s = 0; s < 8; s++) for (int i = 0; i < 8; i++) hash = (hash ^ kart[s][i]) * 16777619u;
            Runs[Runs.Count - 1].Add(hash);
            if (Screen == "race")
            {
                if (Runs[Runs.Count - 1].Count < RaceFrames) return;
                Races++;
                GoTo("title");
                return;
            }
            if (Screen == "title")
            {
                if (Pressed(0)) Screen = "join";
                for (int s = 1; s < n; s++) Pressed(s);
                return;
            }
            for (int s = 0; s < n; s++)
            {
                if (!Pressed(s)) continue;
                bool fresh = (Joined >> s & 1) == 0;
                Joined |= 1 << s;
                if (fresh && (Joined & Joined - 1) != 0) joinTimer = JoinFrames;
            }
            if (Joined == (1 << n) - 1 || joinTimer > 0 && --joinTimer == 0) GoTo("race");
        }
    }

    /// <summary>
    /// Several consoles, each behind its RaceSite, on a made-up network in virtual time. After bypass/sim.py.
    /// Made with whole = true, every player has the whole FrameSwitch instead, and there is a room as in the app: it
    /// tells everybody who has left, and in a race whose game is not linked any more (AppController.OnSnapshot).
    /// </summary>
    internal sealed class SimWorld
    {
        private struct Event
        {
            public double At;
            public long Order;
            public char Kind;
            public int Who;
            public int From;
            public byte[] Data;
        }

        private const double Loop = 0.0004;

        public readonly int N;
        public readonly SimConsole[] Consoles;
        private readonly RaceSite[] sites;
        /// <summary>Null when only the RaceSites run.</summary>
        public readonly FrameSwitch[] Switches;
        public readonly FakePort[] Ports;
        private readonly Line[] lines;
        private readonly int delay;
        private readonly GameStage[] stages = new GameStage[8];
        private readonly int[] members = new int[8], absent = new int[8];
        /// <summary>The room's phase: everybody has been linked.</summary>
        public bool Racing { get; private set; }
        public double Now;
        /// <summary>One way, in seconds.</summary>
        public double Lag = 0.030, Jitter;
        /// <summary>Chance per packet: lost on the way, arriving twice, lost between the app and its own game, a burst of losses beginning.</summary>
        public double Loss, Twice, LoopLoss, Burst;
        public double BurstLength = 0.1;
        /// <summary>Players whose PC or game is no longer there.</summary>
        public int Dead;
        /// <summary>Players whose game has gone but whose app is still in the room (whole switches only).</summary>
        public int Closed;
        public readonly double[] FrozenUntil = new double[8];
        /// <summary>Per player: those its app has heard are gone (bit = player), and when it heard of the last one.</summary>
        public readonly int[] Heard = new int[8];
        public readonly double[] HeardAt = new double[8];
        public readonly StringBuilder Story = new StringBuilder();
        /// <summary>Packets a test wants to be lost: from, to, content.</summary>
        public Func<int, int, byte[], bool> Lost { get; set; }
        /// <summary>For looking into a failed round: every packet and call, as text.</summary>
        public Action<string> Trace { get; set; }

        private readonly Random rnd;
        private readonly double[] period = new double[8];
        private readonly double[] quietUntil = new double[64];
        private readonly List<Event> heap = new List<Event>();
        private long events;

        public SimWorld(int players, int delay, int seed) : this(players, delay, seed, false) { }

        public SimWorld(int players, int delay, int seed, bool whole)
        {
            N = players;
            this.delay = delay;
            rnd = new Random(seed);
            Consoles = new SimConsole[players];
            sites = new RaceSite[players];
            for (int i = 0; i < players; i++)
            {
                Consoles[i] = new SimConsole(i, delay, seed);
                Consoles[i].LoadTime = 0.2 + rnd.NextDouble() * 0.9;
                sites[i] = new RaceSite(i, delay, true);
                period[i] = SimConsole.Retrace * (1.0 + (rnd.NextDouble() - 0.5) * 0.0001);
                Put(rnd.NextDouble() * period[i], 'v', i, -1, null);
                Put(rnd.NextDouble() * 0.004, 't', i, -1, null);
            }
            Story.Append(players).Append(" players, delay ").Append(delay);
            if (!whole) return;

            Switches = new FrameSwitch[players];
            Ports = new FakePort[players];
            lines = new Line[players];
            WorldClock clock = new WorldClock(this);
            for (int i = 0; i < players; i++)
            {
                int me = i;
                Ports[i] = new FakePort();
                Ports[i].KeepDelivered = false;
                Ports[i].OnDeliver = delegate(byte[] f)
                {
                    if (L2Wire.IsGameData(f) && (LoopLoss == 0.0 || rnd.NextDouble() >= LoopLoss)) Put(Now + Loop, 'c', me, -1, Bytes.Slice(f, 42, f.Length - 42));
                };
                lines[i] = new Line(this, i);
                Switches[i] = new FrameSwitch(clock, new MemoryLog());
                Switches[i].StageChanged += delegate(GameStage stage) { OnStage(me, stage); };
                Switches[i].Attach(Ports[i], lines[i]);
                members[i] = (1 << players) - 1;
                SetOptions(i);
                Switches[i].SetSlotTable(new SlotTable(i, members[i]));
                Switches[i].Hold();
                Ports[i].AttachGame();
                Switches[i].Release();
            }
            Story.Append(", whole switches");
        }

        private sealed class WorldClock : IClock
        {
            private readonly SimWorld world;
            public WorldClock(SimWorld world) { this.world = world; }
            public long NowMs { get { return 5000 + (long)(world.Now * 1000.0); } }
            public DateTime UtcNow { get { return new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(world.Now); } }
        }

        private sealed class Line : IFrameCarrier
        {
            private readonly SimWorld world;
            private readonly int me;
            public Line(SimWorld world, int me) { this.world = world; this.me = me; }
            public event PeerFrameHandler FrameReceived;

            public void SendFrame(int targetMask, byte[] frame, bool duplicate)
            {
                for (int to = 0; to < world.N; to++) if ((targetMask >> to & 1) != 0) world.Cross(me, to, 'f', frame);
            }

            public void Arrive(int from, byte[] frame)
            {
                PeerFrameHandler h = FrameReceived;
                if (h != null) h(from, frame);
            }
        }

        public RaceSite Site(int i) { return Switches == null ? sites[i] : Switches[i].Site; }

        /// <summary>Whom that player's switch counts as gone (bit = player), as the room has told it. Whole switches only.</summary>
        public int GoneFor(int i) { return ((1 << N) - 1) & ~members[i] | absent[i]; }

        // ---- the room (whole switches only)

        private void SetOptions(int i)
        {
            SwitchOptions o = new SwitchOptions();
            o.InputDelayFrames = delay;
            o.AbsentMask = absent[i];
            Switches[i].SetOptions(o);
        }

        private void OnStage(int who, GameStage stage)
        {
            stages[who] = stage;
            if (!Racing)
            {
                for (int i = 0; i < N; i++) if (!IsDead(i) && stages[i] < GameStage.Linked) return;
                Racing = true;
                return;
            }
            for (int i = 0; i < N; i++) if (i != who) Put(Now + 0.02 + rnd.NextDouble() * 0.25, 'r', i, who, new byte[] { (byte)stage });
        }

        private void RoomNews(int i, int who, GameStage stage)
        {
            if (stage >= GameStage.Linked || (absent[i] >> who & 1) != 0) return;
            absent[i] |= 1 << who;
            SetOptions(i);
        }

        /// <summary>That player's game closes; the app stays in the room.</summary>
        public void CloseGame(int who)
        {
            Tell("closes the game", who);
            Closed |= 1 << who;
            Ports[who].LoseGame("closed");
        }

        /// <summary>That player leaves Online Race in the game: it says goodbye and gives its address back.</summary>
        public void LeaveSession(int who)
        {
            Tell("leaves Online Race", who);
            Closed |= 1 << who;
            for (int k = 0; k < 9; k++) Ports[who].GameSends(Frames.Notify(who, k % 3, false));
            Ports[who].GameSends(Frames.DhcpRelease(who, 9));
        }

        /// <summary>That player's game does nothing any more for that long, or for ever.</summary>
        public void Freeze(int who, double seconds)
        {
            Tell(double.IsInfinity(seconds) ? "hangs" : "stands still for " + seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s", who);
            FrozenUntil[who] = Now + seconds;
        }

        /// <summary>
        /// "Back to lobby": every game is started again behind the same switch, whatever state it was in, and the start is
        /// given. Then somebody can press START.
        /// </summary>
        public void BackToLobby(int seed)
        {
            Story.Append(", back to the lobby at ").Append(Now.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
            Racing = false;
            for (int i = 0; i < N; i++)
            {
                if (IsDead(i)) continue;
                Switches[i].Hold();
                Ports[i].LoseGame("restart");
                absent[i] = 0;
                SetOptions(i);
                double load = Consoles[i].LoadTime;
                Consoles[i] = new SimConsole(i, delay, seed);
                Consoles[i].LoadTime = load;
                FrozenUntil[i] = 0.0;
                if ((Closed >> i & 1) != 0) Put(Now + rnd.NextDouble() * period[i], 'v', i, -1, null);
                Ports[i].AttachGame();
            }
            Closed = 0;
            Run(1.0, null);
            for (int i = 0; i < N; i++) if (!IsDead(i)) Switches[i].Release();
        }

        private void Tell(string what, int who)
        {
            Story.Append(", ").Append(who).Append(' ').Append(what).Append(" at ").Append(Now.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append(" on ").Append(Consoles[who].Screen);
        }

        public bool IsDead(int i) { return (Dead >> i & 1) != 0; }

        private void Put(double at, char kind, int who, int from, byte[] data)
        {
            Event e = new Event();
            e.At = at;
            e.Order = events++;
            e.Kind = kind;
            e.Who = who;
            e.From = from;
            e.Data = data;
            heap.Add(e);
            int i = heap.Count - 1;
            while (i > 0 && Before(heap[i], heap[(i - 1) / 2]))
            {
                Swap(i, (i - 1) / 2);
                i = (i - 1) / 2;
            }
        }

        private static bool Before(Event a, Event b) { return a.At != b.At ? a.At < b.At : a.Order < b.Order; }

        private void Swap(int i, int j)
        {
            Event e = heap[i];
            heap[i] = heap[j];
            heap[j] = e;
        }

        private Event Take()
        {
            Event top = heap[0];
            heap[0] = heap[heap.Count - 1];
            heap.RemoveAt(heap.Count - 1);
            int i = 0;
            while (true)
            {
                int c = 2 * i + 1;
                if (c >= heap.Count) return top;
                if (c + 1 < heap.Count && Before(heap[c + 1], heap[c])) c++;
                if (!Before(heap[c], heap[i])) return top;
                Swap(c, i);
                i = c;
            }
        }

        /// <summary>That player presses START; the others follow in any order.</summary>
        public void Start(int first)
        {
            List<byte> others = new List<byte>();
            for (int i = 0; i < N; i++) if (i != first && !IsDead(i)) others.Insert(rnd.Next(others.Count + 1), (byte)(i + 1));
            Consoles[first].PressStart(others.ToArray());
            Story.Append(", player ").Append(first).Append(" pressed START");
        }

        /// <summary>That player's game is gone from now on; everybody else's app hears of it within the given time.</summary>
        public void Kill(int who, double from, double to)
        {
            Story.Append(", ").Append(who).Append(" gone at ").Append(Now.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).Append(" on ").Append(Consoles[who].Screen);
            Dead |= 1 << who;
            Tell(who, from, to);
        }

        public void Tell(int who, double from, double to)
        {
            for (int i = 0; i < N; i++) if (i != who) TellLater(i, who, from + rnd.NextDouble() * (to - from));
        }

        /// <summary>That player's app hears after so many seconds that the other one is gone.</summary>
        public void TellLater(int player, int gone, double seconds) { Put(Now + seconds, 'g', player, gone, null); }

        private void Out(int i)
        {
            List<KeyValuePair<byte, byte[]>> all = Consoles[i].Out;
            for (int k = 0; k < all.Count; k++)
            {
                if (LoopLoss == 0.0 || rnd.NextDouble() >= LoopLoss) Put(Now + Loop, 'l', i, all[k].Key, all[k].Value);
            }
            all.Clear();
        }

        private void Do(int i, List<SiteAction> actions)
        {
            if (actions == null) return;
            for (int k = 0; k < actions.Count; k++)
            {
                SiteAction a = actions[k];
                if (a.Kind == SiteActionKind.Game)
                {
                    if (LoopLoss == 0.0 || rnd.NextDouble() >= LoopLoss) Put(Now + Loop, 'c', i, -1, a.Data);
                    continue;
                }
                Cross(i, a.To - 1, a.Kind == SiteActionKind.Pad ? 'p' : 'n', a.Data);
            }
        }

        private void Cross(int from, int to, char kind, byte[] data)
        {
            if (Lost != null && Lost(from, to, data)) return;
            int path = 8 * from + to;
            if (Burst > 0.0 && Now >= quietUntil[path] && rnd.NextDouble() < Burst) quietUntil[path] = Now + BurstLength;
            if (Now < quietUntil[path]) return;
            int copies = Twice > 0.0 && rnd.NextDouble() < Twice ? 2 : 1;
            for (int c = 0; c < copies; c++)
            {
                if (rnd.NextDouble() >= Loss) Put(Now + Lag + rnd.NextDouble() * Jitter + c * 0.0003, kind, to, from, data);
            }
        }

        /// <summary>Runs until the time is up or the condition holds; true in the second case. The condition is looked at once per video frame.</summary>
        public bool Run(double seconds, Func<bool> until) { return Run(seconds, until, false); }

        /// <summary>The same; with always = true the condition is looked at after every single event.</summary>
        public bool Run(double seconds, Func<bool> until, bool always)
        {
            double end = Now + seconds;
            while (heap.Count > 0 && heap[0].At <= end)
            {
                Event e = Take();
                Now = e.At;
                int i = e.Who;
                if (IsDead(i)) continue;
                if ((Closed >> i & 1) != 0 && (e.Kind == 'v' || e.Kind == 'a' || e.Kind == 'c' || e.Kind == 'l')) continue;
                bool frozen = Now < FrozenUntil[i];
                if (Trace != null && e.Data != null)
                {
                    Trace(Now.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + " " + e.Kind + " at " + i + " from " + e.From + " state 0x" + Consoles[i].State.ToString("x")
                        + " " + Consoles[i].Screen + " site " + Site(i).Phase + " " + Site(i).Epoch + "/" + Site(i).FramesDone + ": " + Bytes.ToHex(e.Data.Length > 60 ? Bytes.Slice(e.Data, 0, 60) : e.Data));
                }
                switch (e.Kind)
                {
                    case 'v':
                        if (!frozen && Consoles[i].Tick()) Put(Now + 0.003, 'a', i, -1, null);
                        Out(i);
                        Put(Now + period[i], 'v', i, -1, null);
                        if (until != null && !always && until()) return true;
                        break;
                    case 'a': Consoles[i].Application(Now); break;
                    case 'l':
                        if (Switches == null) Do(i, sites[i].OnLocal(e.Data, (byte)e.From, Now));
                        else Ports[i].GameSends(L2Wire.GameDataFrame(Consoles[i].Address, (byte)e.From, e.Data));
                        break;
                    case 'c':
                        if (frozen) break;
                        Consoles[i].Receive(e.Data);
                        Out(i);
                        break;
                    case 'p': Do(i, sites[i].OnPad(e.Data, (byte)(e.From + 1), Now)); break;
                    case 'n': Do(i, sites[i].OnNet(e.Data, Now)); break;
                    case 'f': lines[i].Arrive(e.From, e.Data); break;
                    case 'r': RoomNews(i, e.From, (GameStage)e.Data[0]); break;
                    case 'g':
                        Heard[i] |= 1 << e.From;
                        HeardAt[i] = Now;
                        if (Switches == null) break;
                        members[i] &= ~(1 << e.From);
                        Switches[i].SetSlotTable(new SlotTable(i, members[i]));
                        break;
                    case 't':
                        if (Switches != null)
                        {
                            Switches[i].Tick();
                            Put(Now + 0.005, 't', i, -1, null);
                            break;
                        }
                        Do(i, sites[i].DropMissing(~Heard[i], Now));       // as the switch does, on every tick
                        Do(i, sites[i].OnTick(Now));
                        Put(Now + 0.004, 't', i, -1, null);
                        break;
                }
                if (always && until()) return true;
            }
            Now = end;
            return false;
        }

        // ---- verdicts

        /// <summary>The players who are still playing (not dead, and not given up by the test).</summary>
        public List<SimConsole> Left(int without)
        {
            List<SimConsole> r = new List<SimConsole>();
            for (int i = 0; i < N; i++) if (((Dead | Closed | without) >> i & 1) == 0) r.Add(Consoles[i]);
            return r;
        }

        /// <summary>What went wrong for the players who are left, or null: an error screen, or two of them saw different things.</summary>
        public string Trouble(int without)
        {
            List<SimConsole> left = Left(without);
            for (int i = 0; i < left.Count; i++)
            {
                if (left[i].Errors.Count > 0) return "player " + (left[i].Address - 1) + ": " + left[i].Errors[0];
                if (Site(left[i].Address - 1).Desync) return "player " + (left[i].Address - 1) + "'s app sees different positions";
            }
            SimConsole one = left[0];
            for (int i = 1; i < left.Count; i++)
            {
                for (int k = 0; k < Math.Min(one.Runs.Count, left[i].Runs.Count); k++)
                {
                    List<uint> a = one.Runs[k];
                    List<uint> b = left[i].Runs[k];
                    for (int f = 0; f < Math.Min(a.Count, b.Count); f++)
                    {
                        if (a[f] != b[f]) return "players " + (one.Address - 1) + " and " + (left[i].Address - 1) + " differ in " + one.RunNames[k] + " " + k + ", frame " + f;
                    }
                    bool over = k + 1 < Math.Min(one.Runs.Count, left[i].Runs.Count);
                    if (over && a.Count != b.Count) return one.RunNames[k] + " " + k + " had " + a.Count + " frames for one player and " + b.Count + " for another";
                }
            }
            return null;
        }

        /// <summary>Where everybody is, for a failed check.</summary>
        public string Where(int without)
        {
            StringBuilder b = new StringBuilder();
            List<SimConsole> left = Left(without);
            for (int i = 0; i < left.Count; i++)
            {
                RaceSite s = Site(left[i].Address - 1);
                b.Append(i == 0 ? "" : "; ").Append(left[i].Address - 1).Append(": ").Append(left[i].Screen).Append(" state 0x").Append(left[i].State.ToString("x"))
                    .Append(" races ").Append(left[i].Races).Append(" site ").Append(s.Phase).Append(' ').Append(s.Epoch).Append('/').Append(s.FramesDone);
            }
            return b.ToString();
        }
    }
}
