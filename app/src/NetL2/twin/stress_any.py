#!/usr/bin/env python3
"""stress_any - like stress.py --drops, but ANY player may vanish: the room's host (address 1), the first console, the lead after them.

    python stress_any.py [--cases 200] [--first 0] [--workers 2] [--one SEED] [--least 2]

1 to 4 players of 3 to 8 vanish at any moment, at least --least stay. The players' apps are told at different times.
"""
import argparse, random, sys, time
from concurrent.futures import ProcessPoolExecutor
import stress


def run(a):
    seed, hard, least = a
    r = random.Random(seed * 131 + 77)
    n = r.choice((3, 3, 4, 4, 5, 6, 7, 8, 8))
    w, what = stress.case(seed, "bypass", hard, n)
    for c in w.c:
        c.stall_limit = 0x384
    head = r.randrange(n)
    w.start(head)
    what += " | first console %d" % head
    over = lambda q: (q.k & 1023) == 0 and (stress.finished(q) or bool(q.errors()))
    budget = 13.0                          # what is reported late adds up: the game itself gives up after 15 s
    gone = []
    for _ in range(r.choice((1, 1, 2, 3, 4))):
        left = [i for i in range(n) if i not in w.dead]
        if len(left) <= least:
            break
        w.run(r.choice((0.0, 0.02, 1.0, 6.0)) * r.random() + (1.5 if not w.dead else 0.0), until=over)
        if stress.finished(w) or w.errors():
            break
        special = [i for i in (0, head, min(left)) if i in left]
        who = r.choice(special) if r.random() < 0.6 else r.choice(left)
        late = min(r.choice((0.05, 0.5, 4.0, 8.0)), budget)
        budget -= late
        what += " | %d gone at %.2f, told after %.1f" % (who, w.t, late)
        gone.append(who)
        w.kill(who, lambda j: late * (0.5 + r.random() / 2))
    w.run(170.0, until=over)
    m, d = w.same_race()
    lens = [tuple(len(x) for x in c.races[:-1]) for c in w.alive()]
    bad = []
    if w.errors():
        bad.append("errors %s" % (w.errors()[:3],))
    elif not stress.finished(w):
        bad.append("stuck: %s" % [(c.app, hex(c.state), c.races_left) for c in w.alive()])
    if d is not None:
        bad.append("different race: race %d, frame %d" % d)
    elif not bad and len(set(lens)) != 1:
        bad.append("race lengths differ %s" % (lens,))
    if any(s.desync for i, s in enumerate(w.site) if i not in w.dead):
        bad.append("sites saw different check values")
    return seed, what, bad, w.t, m, max(c.longest_stall for c in w.alive()), 0 in gone, head in gone


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cases", type=int, default=200)
    ap.add_argument("--first", type=int, default=0)
    ap.add_argument("--hard", action="store_true")
    ap.add_argument("--workers", type=int, default=2)
    ap.add_argument("--least", type=int, default=2)
    ap.add_argument("--one", type=int)
    a = ap.parse_args()
    if a.one is not None:
        print(run((a.one, a.hard, a.least)))
        return
    t0 = time.time()
    fails, frames, host, first = [], 0, 0, 0
    with ProcessPoolExecutor(a.workers) as ex:
        for r in ex.map(run, [(s, a.hard, a.least) for s in range(a.first, a.first + a.cases)], chunksize=2):
            frames += r[4]
            host += r[6]
            first += r[7]
            if r[2]:
                fails.append(r)
    print("any player%s: %d of %d sessions fine (the host left in %d, the first console in %d), %d race frames compared, %.0f s" % (
        " (hard)" if a.hard else "", a.cases - len(fails), a.cases, host, first, frames, time.time() - t0))
    for f in fails[:12]:
        print("  seed %d | %s | %s | t=%.1f s" % (f[0], f[1], "; ".join(f[2]), f[3]))
    sys.exit(1 if fails else 0)


if __name__ == "__main__":
    main()
