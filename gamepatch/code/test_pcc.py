import random, pcc
SRC = '''
def fib(n):
    if n < 2: return n
    return fib(n - 1) + fib(n - 2)
def ops(a, b):
    return ((a + b * 3) ^ (a - b)) + (a // b) - (a % b) + ((a & 255) << 3) + ((a | b) >> 2) + (~a) + (-b)
def cond(a, b, c):
    r = 0
    if a < b and (b < c or a == c) or not a: r = 1
    elif a != b and not (b >= c): r = 2
    else: r = 3
    return r * 10 + (a > b) + (a <= c)
def loop(p, n):
    i = 0
    s = 0
    while 1:
        i += 1
        if i > n: break
        if i % 3 == 0: continue
        st8(p + i, i)
        s += ld8(p + i) + ld32(tab + 4 * (i & 1))
    return s
def flo(x): return fcall(0x80001000, x, 2, x + 1, -5, x * 2, "hey")
'''
u = pcc.Unit(SRC, 0x80100000, {}, {"tab": [7, 100000]}, {})
m = pcc.Machine(); m.m[0x100000:0x100000 + len(u.image)] = u.image
got = []; m.game[0x80001000] = lambda *a: got.append((a[0], m.f[1], m.f[2], a[1], m.text(a[2]))) or 9
S = lambda v: v - (1 << 32) if v >> 31 else v
assert m.run(u.syms["fib"], 12) == 144
env = {}; exec(SRC.split("def loop")[0], env)
for _ in range(300):
    a, b, c = random.randint(0, 9999), random.randint(1, 99), random.randint(0, 99)
    assert S(m.run(u.syms["ops"], a, b)) == env["ops"](a, b)
    a, b, c = [random.randint(0, 3) for _ in range(3)]
    assert m.run(u.syms["cond"], a, b, c) == env["cond"](a, b, c)
assert m.run(u.syms["loop"], 0x80200000, 10) == sum(i + [7, 100000][i & 1] for i in range(1, 11) if i % 3)
assert m.run(u.syms["flo"], 21) == 9 and got == [(21, 22.0, -5.0, 42, "hey")]
print("pcc ok,", m.steps, "steps")
