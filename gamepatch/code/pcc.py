"""pcc - a very small compiler: functions written in a corner of Python -> PowerPC machine code. And an
interpreter for exactly the instructions it emits, so the machine code can be tested without the game.

The language: `def f(a, b):` with 32-bit integers only; assignment, if/while/break/continue/return, + - * // % & | ^
<< >> (logical), comparisons (signed), and/or/not; "text" gives the address of a zero-ended string; names of
tables and of other functions give their address (functions: only with addr(f)).
Built in: ld8 ld16 ld32 st8 st16 st32, call(address, ...) and fcall(address, r3, nf, f1..., more integer arguments...)
which passes nf integers as floats in f1.. (for the game's drawing routines) and the rest in r4...
"""
import ast
import struct

BIN = {ast.Add: "add", ast.Sub: "sub", ast.Mult: "mul", ast.FloorDiv: "div", ast.Mod: "mod", ast.BitAnd: "and",
       ast.BitOr: "or", ast.BitXor: "xor", ast.LShift: "slw", ast.RShift: "srw"}
# condition -> (BO, BI) that is true
CMP = {ast.Eq: (12, 2), ast.NotEq: (4, 2), ast.Lt: (12, 0), ast.GtE: (4, 0), ast.Gt: (12, 1), ast.LtE: (4, 1)}
NOT = {ast.Eq: ast.NotEq, ast.NotEq: ast.Eq, ast.Lt: ast.GtE, ast.GtE: ast.Lt, ast.Gt: ast.LtE, ast.LtE: ast.Gt}
TMP, NTMP = 0x20, 24                       # temporaries on the stack; 0x08..0x1F is scratch for int -> float


def D(op, rt, ra, imm): return op << 26 | rt << 21 | ra << 16 | imm & 0xFFFF
def X(rt, ra, rb, xo): return 31 << 26 | rt << 21 | ra << 16 | rb << 11 | xo << 1


class Fn(object):
    def __init__(self, unit, node):
        self.u, self.node, self.code, self.labels, self.slots = unit, node, [], {}, {}
        self.nl, self.loops, self.depth = 0, [], 0
        for a in node.args.args:
            self.slot(a.arg)
        for n in ast.walk(node):
            if isinstance(n, ast.Name) and isinstance(n.ctx, ast.Store):
                assert n.id not in unit.syms and n.id not in unit.consts, n.id
                self.slot(n.id)
        self.frame = (TMP + 4 * NTMP + 4 * len(self.slots) + 15) & ~15
        self.w(D(37, 1, 1, -self.frame)); self.w(0x7C0802A6); self.w(D(36, 0, 1, self.frame + 4))
        for i, a in enumerate(node.args.args):
            self.w(D(36, 3 + i, 1, self.slots[a.arg]))
        self.end = self.label()
        for s in node.body:
            self.stmt(s)
        self.put(self.end)
        self.w(D(32, 0, 1, self.frame + 4)); self.w(0x7C0803A6); self.w(D(14, 1, 1, self.frame)); self.w(0x4E800020)

    def slot(self, n):
        if n not in self.slots:
            self.slots[n] = TMP + 4 * NTMP + 4 * len(self.slots)

    def w(self, x): self.code.append(x)
    def label(self): self.nl += 1; return self.nl
    def put(self, l): self.labels[l] = len(self.code)
    def b(self, l): self.w(("b", l))
    def bc(self, cond, l): self.w(("bc", cond, l))

    def li(self, r, v):
        v &= 0xFFFFFFFF
        s = v - (1 << 32) if v >> 31 else v
        if -32768 <= s < 32768:
            self.w(D(14, r, 0, s))
        else:
            self.w(D(15, r, 0, v >> 16))
            if v & 0xFFFF: self.w(24 << 26 | r << 21 | r << 16 | v & 0xFFFF)

    def const(self, e):
        if isinstance(e, ast.Constant) and isinstance(e.value, int): return e.value
        if isinstance(e, ast.Name) and e.id in self.u.consts: return self.u.consts[e.id]
        if isinstance(e, ast.UnaryOp) and isinstance(e.op, (ast.USub, ast.Invert)):
            c = self.const(e.operand)
            if c is not None: return -c if isinstance(e.op, ast.USub) else ~c
        if isinstance(e, ast.BinOp):
            a, b = self.const(e.left), self.const(e.right)
            if a is not None and b is not None:
                return {"add": a + b, "sub": a - b, "mul": a * b, "or": a | b, "and": a & b, "slw": a << (b & 31)}.get(BIN[type(e.op)])
        return None

    def simple(self, e, r):
        """Load a constant, local or address into r without touching anything else; False if it is not that simple."""
        c = self.const(e)
        if c is not None: self.li(r, c)
        elif isinstance(e, ast.Constant): self.w(("addr", r, self.u.string(e.value))); self.w(None)
        elif isinstance(e, ast.Name) and e.id in self.slots: self.w(D(32, r, 1, self.slots[e.id]))
        elif isinstance(e, ast.Name) and e.id in self.u.syms: self.w(("addr", r, e.id)); self.w(None)
        else: return False
        return True

    def pair(self, l, r):
        """l -> r3, r -> r4"""
        self.expr(l)
        if not self.simple(r, 4):
            t = self.push(); self.expr(r); self.w(D(24, 3, 4, 0)); self.pop(t, 3)

    def push(self):
        assert self.depth < NTMP
        t = TMP + 4 * self.depth; self.depth += 1; self.w(D(36, 3, 1, t)); return t

    def pop(self, t, r): self.depth -= 1; self.w(D(32, r, 1, t))

    def expr(self, e):
        if self.simple(e, 3): return
        if isinstance(e, ast.BinOp):
            self.pair(e.left, e.right); o = BIN[type(e.op)]
            if o == "add": self.w(X(3, 3, 4, 266))
            elif o == "sub": self.w(X(3, 4, 3, 40))
            elif o == "mul": self.w(X(3, 3, 4, 235))
            elif o == "div": self.w(X(3, 3, 4, 491))
            elif o == "mod": self.w(X(0, 3, 4, 491)); self.w(X(0, 0, 4, 235)); self.w(X(3, 0, 3, 40))
            else: self.w(X(3, 3, 4, {"and": 28, "or": 444, "xor": 316, "slw": 24, "srw": 536}[o]))
        elif isinstance(e, ast.UnaryOp) and isinstance(e.op, ast.USub): self.expr(e.operand); self.w(X(3, 3, 0, 104))
        elif isinstance(e, ast.UnaryOp) and isinstance(e.op, ast.Invert): self.expr(e.operand); self.w(X(3, 3, 3, 124))
        elif isinstance(e, (ast.Compare, ast.BoolOp)) or isinstance(e, ast.UnaryOp):
            f, x = self.label(), self.label()
            self.jump(e, f, False); self.li(3, 1); self.b(x); self.put(f); self.li(3, 0); self.put(x)
        elif isinstance(e, ast.Call): self.call(e)
        else: raise SyntaxError("line %d: %s" % (e.lineno, ast.dump(e)))

    def jump(self, e, l, when):
        """Jump to l when the truth of e is `when`."""
        if isinstance(e, ast.UnaryOp) and isinstance(e.op, ast.Not): self.jump(e.operand, l, not when)
        elif isinstance(e, ast.BoolOp):
            if isinstance(e.op, ast.Or) == when:
                for v in e.values: self.jump(v, l, when)
            else:
                skip = self.label()
                for v in e.values[:-1]: self.jump(v, skip, not when)
                self.jump(e.values[-1], l, when); self.put(skip)
        elif isinstance(e, ast.Compare):
            assert len(e.ops) == 1
            self.pair(e.left, e.comparators[0]); self.w(X(0, 3, 4, 0))
            o = type(e.ops[0]); self.bc(CMP[o if when else NOT[o]], l)
        else:
            self.expr(e); self.w(D(11, 0, 3, 0)); self.bc(CMP[ast.NotEq if when else ast.Eq], l)

    def args(self, a, regs):
        t = []
        for x in a: self.expr(x); t.append(self.push())
        for s, r in reversed(list(zip(t, regs))): self.pop(s, r)
        assert len(a) == len(regs)

    def call(self, e):
        n, a = e.func.id, e.args
        if n in ("ld8", "ld16", "ld32"): self.expr(a[0]); self.w(D({"ld8": 34, "ld16": 40, "ld32": 32}[n], 3, 3, 0))
        elif n in ("st8", "st16", "st32"): self.pair(a[0], a[1]); self.w(D({"st8": 38, "st16": 44, "st32": 36}[n], 4, 3, 0))
        elif n == "addr": self.w(("addr", 3, a[0].id)); self.w(None)
        elif n == "call": self.args(a, [12] + list(range(3, 2 + len(a)))); self.w(0x7D8903A6); self.w(0x4E800421)
        elif n == "fcall":
            nf = self.const(a[2]); fl, rest = a[3:3 + nf], a[3 + nf:]
            self.args([a[0], a[1]] + rest + fl, [12, 3] + list(range(4, 4 + len(rest))) + list(range(4 + len(rest), 4 + len(rest) + nf)))
            self.w(D(15, 0, 0, 0x4330)); self.w(D(36, 0, 1, 8)); self.w(D(36, 0, 1, 0x10))
            self.w(D(15, 0, 0, 0x8000)); self.w(D(36, 0, 1, 0x14)); self.w(D(50, 0, 1, 0x10))
            for i in range(nf):
                r = 4 + len(rest) + i
                self.w(D(27, r, r, 0x8000)); self.w(D(36, r, 1, 0xC)); self.w(D(50, 1 + i, 1, 8))
                self.w(59 << 26 | (1 + i) << 21 | (1 + i) << 16 | 0 << 11 | 20 << 1)      # fsubs
            self.w(0x7D8903A6); self.w(0x4E800421)
        else: self.args(a, list(range(3, 3 + len(a)))); self.u.need(n, len(a)); self.w(("bl", n))

    def stmt(self, s):
        self.line = s.lineno
        if isinstance(s, ast.Assign):
            self.expr(s.value); self.w(D(36, 3, 1, self.slots[s.targets[0].id]))
        elif isinstance(s, ast.AugAssign):
            self.expr(ast.BinOp(ast.Name(s.target.id, ast.Load()), s.op, s.value)); self.w(D(36, 3, 1, self.slots[s.target.id]))
        elif isinstance(s, ast.If):
            f, x = self.label(), self.label(); self.jump(s.test, f, False)
            for t in s.body: self.stmt(t)
            if s.orelse: self.b(x)
            self.put(f)
            for t in s.orelse: self.stmt(t)
            self.put(x)
        elif isinstance(s, ast.While):
            top, out = self.label(), self.label(); self.put(top); self.jump(s.test, out, False); self.loops.append((top, out))
            for t in s.body: self.stmt(t)
            self.loops.pop(); self.b(top); self.put(out)
        elif isinstance(s, ast.Break): self.b(self.loops[-1][1])
        elif isinstance(s, ast.Continue): self.b(self.loops[-1][0])
        elif isinstance(s, ast.Return):
            if s.value: self.expr(s.value)
            self.b(self.end)
        elif isinstance(s, ast.Expr):
            if isinstance(s.value, ast.Call): self.call(s.value)
        elif not isinstance(s, ast.Pass): raise SyntaxError("line %d: %s" % (s.lineno, ast.dump(s)))


class Unit(object):
    """source text + constants + tables {name: bytes or [int or 'text', ...] (words)} -> bytes at `base`"""
    def __init__(self, source, base, consts, tables, extern):
        self.consts, self.base, self.strs, self.used = consts, base, {}, []
        self.data = dict(tables); self.extern = extern
        mod = ast.parse(source); fns = [n for n in mod.body if isinstance(n, ast.FunctionDef)]
        self.arity = dict((f.name, len(f.args.args)) for f in fns)
        self.syms = dict.fromkeys(list(self.arity) + list(tables))
        out = [(f.name, Fn(self, f)) for f in fns]
        for n, c in self.used: assert n in extern or self.arity.get(n) == c, "call of %s with %d" % (n, c)
        for t in tables.values():
            if isinstance(t, list): [self.string(x) for x in t if isinstance(x, str)]
        at = base
        for n, f in out: self.syms[n] = at; at += 4 * len(f.code)
        for n, v in self.data.items(): self.syms[n] = at; at += (len(v) * (4 if isinstance(v, list) else 1) + 3) & ~3
        for t, n in self.strs.items(): self.syms[n] = at; at += len(t.encode("latin1")) + 1
        img = bytearray()
        for n, f in out:
            for i, c in enumerate(f.code):
                pc = self.syms[n] + 4 * i
                if isinstance(c, tuple):
                    if c[0] == "b": c = 0x48000000 | 4 * (f.labels[c[1]] - i) & 0x3FFFFFC
                    elif c[0] == "bc": c = 16 << 26 | c[1][0] << 21 | c[1][1] << 16 | 4 * (f.labels[c[2]] - i) & 0xFFFC
                    elif c[0] == "bl": c = 0x48000001 | (self.at(c[1]) - pc) & 0x3FFFFFC
                    else:
                        a = self.at(c[2]); f.code[i + 1] = 24 << 26 | c[1] << 21 | c[1] << 16 | a & 0xFFFF; c = D(15, c[1], 0, a >> 16)
                img += struct.pack(">I", c)
        for v in self.data.values():
            v = b"".join(struct.pack(">I", self.syms[self.strs[x]] if isinstance(x, str) else x & 0xFFFFFFFF) for x in v) if isinstance(v, list) else bytes(v)
            img += v + bytes(-len(v) & 3)
        for t in self.strs: img += t.encode("latin1") + b"\0"
        self.image = bytes(img) + bytes(-len(img) & 31)

    def string(self, t):
        if t not in self.strs: n = "$%d" % len(self.strs); self.strs[t] = n; self.syms[n] = None
        return self.strs[t]

    def need(self, n, c): self.used.append((n, c))
    def at(self, n): return self.syms[n] if self.syms.get(n) is not None else self.extern[n]


class Machine(object):
    """Runs compiled code. Memory is one bytearray from 0x80000000; game routines are Python functions by address."""
    def __init__(self, size=0x1000000): self.m = bytearray(size); self.game = {}; self.steps = 0; self.f = [0.0] * 32
    def r(self, a, n): return int.from_bytes(self.m[a - 0x80000000:a - 0x80000000 + n], "big")
    def wr(self, a, n, v): assert 0x80000000 <= a < 0x80000000 + len(self.m), hex(a); self.m[a - 0x80000000:a - 0x80000000 + n] = (v & (1 << 8 * n) - 1).to_bytes(n, "big")
    def text(self, a): e = self.m.index(0, a - 0x80000000); return self.m[a - 0x80000000:e].decode("latin1")

    def run(self, pc, *args):
        g = [0xDEAD0000 + i for i in range(32)]; g[1] = 0x80F00000; g[3:3 + len(args)] = [a & 0xFFFFFFFF for a in args]
        lr = 0xFFFFFFFC; ctr = 0; cr = 0; M = 0xFFFFFFFF; S = lambda v: v - (1 << 32) if v >> 31 else v
        while pc != 0xFFFFFFFC:
            self.steps += 1; i = self.r(pc, 4); op = i >> 26; t, a, b = i >> 21 & 31, i >> 16 & 31, i >> 11 & 31
            imm = i & 0xFFFF; s = imm - 65536 if imm >> 15 else imm; n = pc + 4
            if op in (14, 15): g[t] = ((g[a] if a else 0) + (s << 16 if op == 15 else s)) & M
            elif op in (32, 34, 40): g[t] = self.r(g[a] + s & M, {32: 4, 34: 1, 40: 2}[op])
            elif op in (36, 38, 44): self.wr(g[a] + s & M, {36: 4, 38: 1, 44: 2}[op], g[t])
            elif op == 37: self.wr(g[a] + s & M, 4, g[t]); g[a] = g[a] + s & M
            elif op == 24: g[a] = g[t] | imm
            elif op == 27: g[a] = g[t] ^ imm << 16
            elif op == 11: v = S(g[a]); cr = 0 if v < s else 1 if v > s else 2
            elif op == 50: self.f[t] = struct.unpack(">d", self.m[g[a] + s - 0x80000000:][:8])[0]
            elif op == 59: self.f[t] = self.f[a] - self.f[b]
            elif op == 18:
                d = i & 0x3FFFFFC; d -= (d >> 25) << 26; n = pc + d & M
                if i & 1: lr = pc + 4
            elif op == 16:
                if (cr == (i >> 16 & 31)) == (t == 12): n = pc + ((i & 0xFFFC) ^ 0x8000) - 0x8000 & M
            elif i == 0x4E800020: n = lr
            elif i == 0x4E800421: lr = pc + 4; n = ctr
            elif op == 31:
                x = i >> 1 & 0x3FF
                if x == 339: g[t] = lr
                elif x == 467:
                    if a == 9 and b == 0: ctr = g[t]
                    else: lr = g[t]
                elif x == 0: v, y = S(g[a]), S(g[b]); cr = 0 if v < y else 1 if v > y else 2
                elif x == 266: g[t] = g[a] + g[b] & M
                elif x == 40: g[t] = g[b] - g[a] & M
                elif x == 104: g[t] = -g[a] & M
                elif x == 235: g[t] = g[a] * g[b] & M
                elif x == 491: p, q = S(g[a]), S(g[b]); g[t] = int(p / q) & M
                elif x in (28, 444, 316, 124, 24, 536):
                    p, q = g[t], g[b]
                    g[a] = {28: p & q, 444: p | q, 316: p ^ q, 124: ~(p | q), 24: p << q if q < 32 else 0, 536: p >> q}[x] & M
                else: raise ValueError("%08X at %08X" % (i, pc))
            else: raise ValueError("%08X at %08X" % (i, pc))
            if n in self.game:
                g[3] = (self.game[n](*[g[k] for k in range(3, 11)]) or 0) & M
                for k in (0, 4, 5, 6, 7, 8, 9, 10, 11, 12): g[k] = 0xBAD00000 + k
                self.f[:14] = [float("nan")] * 14; ctr = 0; cr = 0; n = lr
            pc = n
        return g[3]
