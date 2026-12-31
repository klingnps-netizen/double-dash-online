"""Runs the compiled game code in the simulator: picks, cup, points, drawing. No game needed."""
import random, sys
import pcc
import build_code as B
random.seed(int(sys.argv[2]) if len(sys.argv) > 2 else 1)
ONLY = sys.argv[1] if len(sys.argv) > 1 else "test_"         # python test_game_code.py [part of a test's name [seed]]
U, _ = B.compile_code()
LE, APP, NET, MGR, FONT, INFO = 0x80500000, 0x80501000, 0x80502000, 0x80504000, 0x80505000, 0x803C6C40
A, BB, UP, DOWN, RIGHT, LEFT = 0x100, 0x200, 0x08000000, 0x04000000, 0x02000000, 0x01000000


class Game(object):
    def __init__(self, consoles=2, me=0):
        m = self.m = pcc.Machine(0x1000000); self.n = consoles; self.log = []; self.texts = []
        m.m[B.BASE - 0x80000000:][:0]; m.m[B.BASE - 0x80000000:B.BASE - 0x80000000 + len(U.image)] = U.image
        w = lambda a, v: m.wr(a, 4, v)
        for i in range(16): w(0x80352808 + 4 * i, 0x80506000 + 0x100 * i)
        w(0x803CBE28, APP); w(APP + 0x28, LE); w(0x803CBE18, NET); m.wr(NET + 0xC58, 1, me)
        w(0x803CB7E8, MGR); w(0x803CBDC0, FONT); w(FONT, FONT + 0x40); w(FONT + 0x4C, 0x80009990)
        for i in range(16): w(0x80337928 + 4 * i, 0x100 + i)
        for s in range(8): w(MGR + 0x48 + 4 * s, 0x80508000 + 0x200 * s)
        m.wr(LE + 0x10, 1, consoles)
        for c in range(consoles): m.wr(LE + 0x15 + c, 1, 1)
        g = m.game
        for a in (0x80115E74, 0x801E6C18, 0x801E6380, 0x80026FBC, 0x800270A0, 0x800273CC, 0x8001D834, 0x80009990, 0x8018922C): g[a] = lambda *a: 0
        g[0x801E4478] = lambda *a: 0
        g[0x801E67C0] = lambda *a: 0x777
        g[0x801E53F4] = self.wait
        g[0x801E58C4] = lambda le, *a: m.wr(le, 4, 2)
        g[0x801E4A90] = lambda *a: self.log.append(("title", m.r(self.pad(0) + 0x1C, 4))) or 0
        g[0x801A06D8] = lambda *a: self.over
        g[0x8001D8EC] = lambda f, s, n, one, *a: self.texts.append((m.f[1], m.f[2], m.f[3], m.text(s))) or 0
        self.over = 0
        self.call("h_rules", 0, 0)

    def pad(self, c): return 0x80506000 + 0x100 * c
    def call(self, f, *a): return self.m.run(U.syms[f], *a)
    def b(self, t, i=0): return self.m.r(U.syms[t] + i, 1)
    def w(self, t, i=0): return self.m.r(U.syms[t] + 4 * i, 4)

    def wait(self, le, *a):                     # what the game's own join screen does
        m = self.m; mask = m.r(le + 0x14, 1)
        for c in range(self.n):
            t = m.r(self.pad(c) + 0x1C, 4)
            if t & A: mask |= 1 << c
            elif t & BB: mask &= ~(1 << c)
        m.wr(le + 0x14, 1, mask); m.wr(le + 0xC, 4, bin(mask).count("1"))
        if mask == (1 << self.n) - 1: m.wr(le, 4, 2)

    def frame(self, trig={}, rep={}):
        for c in range(self.n):
            self.m.wr(self.pad(c) + 0x1C, 4, trig.get(c, 0)); self.m.wr(self.pad(c) + 0x30, 4, rep.get(c, 0))
        self.call("h_wait", LE)

    def join_screen(self): self.m.wr(LE, 4, 1); self.m.wr(LE + 0x14, 1, 0)
    def picks(self): return [(self.b("front", c), self.b("back", c), self.b("kart", c)) for c in range(8)]

    def start(self):
        self.call("h_shuffle", INFO, 8); r = self.call("h_course", INFO); return r

    def race(self, ranks, drive=None, consoles=None):
        """ranks[slot] = place; drive = slots whose player holds A"""
        m = self.m; n = len(ranks); m.wr(0x803B145C + 0x1C, 2, n); self.over = 0
        for s in range(n):
            m.wr(self.pad(s) + 0x18, 4, A if drive is None or s in drive else 0)
            m.wr(0x80508000 + 0x200 * s + 0x88, 4, ranks[s]); m.wr(0x80508000 + 0x200 * s + 0x29, 1, 0)
        for _ in range(5): assert self.call("h_raceend", 0) == 0
        self.over = 1; assert self.call("h_raceend", 0) == 1; assert self.call("h_raceend", 0) == 1
        for s in range(n): m.wr(self.pad(s) + 0x18, 4, 0)


def check_picks(g):
    p = g.picks(); ch = [x for a, b, _ in p for x in (a, b)]; ka = [k for _, _, k in p]
    assert len(set(ch)) == 16 and len(set(ka)) == 8 and max(ch) < 20 and max(ka) < 21, p
    for a, b, k in p: assert k == 20 or B.KWEIGHT[k] == max(B.CWEIGHT[a], B.CWEIGHT[b]), (a, b, k)


def test_picks():
    g = Game(8); check_picks(g); seen = set()
    for i in range(1500):
        g.frame({}, dict((c, random.choice([0, 0, UP, DOWN, LEFT, RIGHT, LEFT | UP])) for c in range(8)))
        check_picks(g); seen.update(x for a, b, _ in g.picks() for x in (a, b))
        for c in range(8): assert not (g.b("row", c) != 3 and g.m.r(g.pad(c) + 0x30, 4) & 0x03000000), "left/right leaked"
    assert len(seen) == 20
    # a console that has joined can no longer change its team
    g = Game(2); g.frame({0: A}); before = g.picks()[0]
    for _ in range(9): g.frame({}, {0: RIGHT})
    assert g.picks()[0] == before
    g.start(); assert g.call("h_front", INFO, 0) == 7 and g.call("h_back", INFO, 0) == 8 and g.m.r(INFO + 0x1C, 1) == 0


def test_split_screen():
    for _ in range(40):
        n = random.randint(2, 8); g = Game(n); left = 8 - n; mask = 0
        for c in range(n):
            x = min(left, random.randint(0, 3)); left -= x; g.m.wr(LE + 0x15 + c, 1, 1 + x); mask |= 1 << c
        for _ in range(60): g.frame({}, dict((c, random.choice([LEFT, RIGHT, DOWN])) for c in range(n)))
        g.m.wr(LE + 0x14, 1, mask); tot = sum(g.m.r(LE + 0x15 + c, 1) for c in range(n)); g.start()
        ch = [g.call(f, INFO, s) for s in range(tot) for f in ("h_front", "h_back")]
        ka = [g.m.r(INFO + 0x1C + 4 * s, 1) for s in range(tot)]
        assert len(set(ch)) == len(ch) and min(ch) >= 1 and max(ch) <= 20 and len(set(ka)) == tot, (ch, ka)
        for s in range(tot):
            w = max(B.CWEIGHT[ch[2 * s] - 1], B.CWEIGHT[ch[2 * s + 1] - 1]); assert ka[s] == 20 or B.KWEIGHT[ka[s]] == w


def cup(n, tracks=(3, 3, 14, 15)):
    g = Game(n); g.join_screen()
    for _ in range(4): g.frame({}, {0: DOWN})
    g.frame({}, {0: RIGHT}); assert g.b("cup_on") == 1
    for i, t in enumerate(tracks):
        g.frame({}, {0: DOWN})
        while g.b("trk", i) != t: g.frame({}, {0: LEFT})
    g.frame(dict((c, A) for c in range(n))); return g


def test_cup():
    g = cup(3); assert g.start() == 0x103
    want = [0, 0, 0]
    for r in range(4):
        ranks = [1, 2, 3]; random.shuffle(ranks); g.race(ranks)
        for s in range(3): want[s] += [15, 12, 10][ranks[s] - 1]
        assert [g.w("score", 4 * c) for c in range(3)] == want and g.b("cup_race") == r + 1
        g.call("h_draw_race", 0); g.call("h_title", 0x80509000); assert g.log[-1] == ("title", A)
        g.join_screen(); g.texts = []; g.call("h_draw_join", LE, 0); t = [x[3].strip() for x in g.texts]
        assert ("FINAL RESULTS" if r == 3 else "STANDINGS AFTER RACE") in t and str(max(want)) in t
        if r < 3:
            k = 0
            while g.m.r(LE, 4) == 1: g.frame(); k += 1
            assert k == 600 and g.start() == 0x100 + (3, 3, 14, 15)[r + 1]
        else:
            for _ in range(40): g.frame()
            g.frame({0: A}); assert g.b("cup_run") == 0
            g.frame({0: A, 1: A, 2: A}); assert g.start() == 0x103 and g.w("score") == 0


def test_cup_leaver():
    g = cup(4); g.start(); g.race([4, 1, 2, 3], drive=[1, 2, 3])
    assert g.w("score", 0) == 0 and g.w("score", 4) == 15
    g.join_screen()
    for _ in range(40): g.frame()
    g.frame({1: A}); assert g.m.r(LE, 4) == 2 and g.m.r(LE + 0x14, 1) == 0b1110, "goes on without the one who left"
    g.start(); g.race([2, 1, 3]); assert [g.w("score", 4 * c) for c in range(4)] == [0, 27, 27, 20]
    g.join_screen()
    for _ in range(40): g.frame()
    g.frame({1: BB}); assert g.b("cup_run") == 0, "B ends the cup"


def test_idle_and_plain():
    g = Game(4); g.join_screen(); g.frame(dict((c, A) for c in range(4))); assert g.start() == 0x777 and g.b("cup_run") == 0
    m = g.m; m.wr(0x803B145C + 0x1C, 2, 4)
    for s in range(2): m.wr(g.pad(s) + 0x18, 4, A)
    for i in range(3700): assert g.call("h_raceend", 0) == 0
    m.wr(0x80508000 + 0x29, 1, 1); assert g.call("h_raceend", 0) == 1, "two are away, one has finished"
    m.wr(INFO, 1, 1); assert g.call("h_raceend", 0) == 0, "battles are left alone"
    m.wr(INFO, 1, 0); m.wr(0x803B145C + 0x1C, 2, 1); assert g.call("h_raceend", 0) == 0


def test_draw():
    g = Game(8, me=3); g.call("h_draw_join", LE, 0); t = [x[3] for x in g.texts]
    assert "DK" in t and "YOSHI" in t and "PARADE KART" not in t
    s = [x for x in g.texts if x[3].strip() == ""]; assert not s
    for v in (0, 7, 10, 60, 100, 255):
        g.texts = []; g.call("draw_num", 0, 0, 16, v, 0); assert g.texts[0][3] == str(v), g.texts
    print("  join screen: %d steps to draw" % g.m.steps)


for k, f in list(globals().items()):
    if k.startswith("test_") and ONLY in k: f(); print("PASS", k)
