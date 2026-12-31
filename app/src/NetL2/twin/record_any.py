#!/usr/bin/env python3
"""record_any - like record.py, but the room's host (address 1) and the first console leave as well: for the C# twin's self-test.

    python record_any.py OUT.gz

Same lines as record.py. Each case lets somebody go whom record.py never lets go, at another moment of the session;
at least two stay, go on to the next race and must have played the same one.
"""
import argparse, gzip, random, struct
from console import T_VI
from sim import World
from site26512 import RUN, SLEEPING, WAKING

K = {"net": "n", "pad": "p", "game": "g"}
SOON = lambda r: (lambda j: 0.05 * r.random())
LATE = lambda r: (lambda j: 0.6 * r.random())


def X(t):
    return struct.pack(">d", t).hex()      # .NET Framework does not read every decimal back exactly


def first(phase):
    return lambda w: any(s.phase == phase for i, s in enumerate(w.site) if i not in w.dead and s.epoch >= 1)


def asked(i):
    return lambda w: w.site[i].frozen


def waking(i):
    return lambda w: w.site[i].phase == WAKING


NOW = lambda r: (lambda j: 0.0)


# players, first console, seed, then what happens: ("run", seconds) | ("until", condition) | ("gone", who, who is told when) |
# ("deaf", from, to): nothing that the one says reaches the other any more
CASES = (
    (3, 0, 11, ("run", 2.3), ("gone", 0, SOON)),                                          # host and first console at once, in a race
    (3, 1, 12, ("run", 2.9), ("gone", 0, LATE)),                                          # the host, somebody else began
    (3, 2, 13, ("run", 0.45), ("gone", 2, SOON)),                                         # the first console, before the first race
    (4, 1, 14, ("run", 2.1), ("gone", 0, LATE), ("run", 0.2), ("gone", 1, SOON)),         # host, then first console
    (4, 0, 15, ("run", 3.3), ("gone", 0, SOON), ("run", 0.1), ("gone", 1, LATE)),         # the lead, then the next lead
    (4, 0, 16, ("run", 2.0), ("gone", 3, SOON), ("until", asked(1)), ("deaf", 0, 1), ("run", 0.35), ("gone", 0, SOON)),   # the lead settles it, the next one never hears
    (5, 3, 17, ("run", 2.0), ("gone", 4, SOON), ("until", asked(1)), ("deaf", 0, 1), ("run", 0.35), ("gone", 0, SOON)),   # the same with another first console
    (3, 0, 18, ("run", 3.0), ("until", first(SLEEPING)), ("gone", 0, SOON)),                     # at the end of a race
    (4, 2, 19, ("run", 3.0), ("until", first(WAKING)), ("gone", 2, SOON), ("gone", 0, SOON)),    # while the consoles wake up
    (3, 1, 20, ("run", 3.0), ("until", first(WAKING)), ("run", 0.03), ("gone", 0, SOON)),        # the lead then, but not the first console
    (4, 1, 21, ("run", 3.0), ("until", first(SLEEPING)), ("deaf", 2, 0), ("gone", 3, SOON), ("until", waking(0)), ("gone", 2, NOW)),   # the last answer the lead waits for never comes
)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out")
    a = ap.parse_args()
    out, stats = [], {}
    for k, (n, head, seed, *plan) in enumerate(CASES):
        r = random.Random(seed * 7919 + 13)
        delay = (2, 3, 4)[k % 3]
        base = (0.005, 0.02, 0.045)[k * 5 % 3]
        w = World(n, "bypass", delay=delay, link=dict(delay=base, jitter=(0.0, 0.004, 0.01)[k % 3], loss=(0.0, 0.01, 0.03)[k * 2 % 3]), seed=seed,
                  drift_ppm=50, loop_loss=(0.0, 0.002)[k & 1], menu_len=25, load_time=lambda i, q=random.Random(seed): 0.15 + q.random() * 0.5,
                  races_left=4, race_len=150)
        own = bool(k & 1)
        logs = [["C %d %d %d" % (i, s.delay, own)] for i, s in enumerate(w.site)]
        for i, s in enumerate(w.site):
            w.c[i].own_check = own
            w.c[i].stall_limit = 0x384
            s.own_check = own

            def wrap(s=s, log=logs[i]):
                L, N, P, T, D = s.on_local, s.on_net, s.on_pad, s.on_tick, s.drop

                def done(line, acts):
                    log.append(line)
                    for x in acts:
                        log.append("a g 0 %s" % x[1].hex() if x[0] == "game" else "a %s %d %s" % (K[x[0]], x[1][3], x[2].hex()))
                    return acts
                s.on_local = lambda p, d, t: done("L %d %s %s" % (d[3], p.hex(), X(t)), L(p, d, t))
                s.on_net = lambda p, t: done("N %s %s" % (p.hex(), X(t)), N(p, t))
                s.pad_from = lambda m, src, t: done("P %d %s %s" % (src + 1, m.hex(), X(t)), P(m, t))
                s.on_tick = lambda t: done("T %s" % X(t), T(t))
                s.drop = lambda ip, t: done("D %d %s" % (ip[3], X(t)), D(ip, t))
            wrap()
        w.start(head)
        for step in plan:
            if step[0] == "run":
                w.run(step[1])
            elif step[0] == "until":
                assert w.run(20.0, until=step[1]), "case %d never got there" % k
            elif step[0] == "deaf":
                w.links[(step[1], step[2])].loss = 1.0
            else:
                w.kill(step[1], step[2](r))
        at = max(s.epoch for i, s in enumerate(w.site) if i not in w.dead)
        w.run(20.0, until=lambda q: (q.k & 255) == 0 and all(s.epoch >= at + 2 and s.done > 60 for i, s in enumerate(q.site) if i not in q.dead))
        w.run(0.1)
        alive = [i for i in range(n) if i not in w.dead]
        for i in alive:
            for name, x in w.site[i].stats.items():
                stats[name] = stats.get(name, 0) + x
        epochs = [w.site[i].epoch for i in alive]
        same, differ = w.same_race()
        print("case %d: %d players, first console %d, delay %d, gone %s at epoch %d; the others reached %s, %d race frames alike" % (k, n, head, delay, sorted(w.dead), at, epochs, same))
        assert not w.errors() and differ is None and min(epochs) >= at + 2 and len(alive) >= 2, (w.errors(), differ)
        for l in logs:
            out += l
    for name in ("told_what_was_settled", "settled_before", "closed_asleep", "closing_put_off"):
        print("%s: %d" % (name, stats.get(name, 0)))
        assert stats.get(name), "no case for this rule"
    with gzip.GzipFile(a.out, "wb", 9, mtime=0) as f:
        f.write(("\n".join(out) + "\n").encode("ascii"))
    print(len(out), "lines")


main()
