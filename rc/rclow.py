#!/usr/bin/env python3
"""rclow: stage C of the reverse compiler: machine code back to a list the optimizer could have ended with.

    lift(addr, opts) -> F       F: the format of rcil0.capture, printed by rcil2c.Printer

What the passes behind the optimizer did to the list, and how it is undone here:
  Lower                  an operator became a machine operation; its first operand is copied into the result register
                         -> one statement per instruction, copies put through
  LoProcessFormalParams  incoming registers are copied into the parameters' registers -> copies put through
  NColor                 variables and temporaries got registers and frame slots, one register serves many of them
                         -> webs: definitions joined by the uses they reach
  LoFinalLower           prologue, epilogue, saved registers -> dead once registers are webs
  Schedule               order inside a block by the dependence graph -> a value with one reader goes back to it
  flow opts              returns joined behind one epilogue -> a return at the end of every way there

  rclow.py show ADDR [key=value ..]        statements, text, comparison with the game
  rclow.py cmp ADDR.. [asm=1]              the lifted text beside the text of the compiler's own list
  rclow.py rt SAMPLE.. [key=value ..]      every function of the samples; results in runs/low/<tag>.jsonl
"""
import rcpath  # noqa: E402
import collections
import json
import os
import re
import struct
import sys
import time
from pathlib import Path

from rcpath import ROOT  # noqa: E402
import rckeep  # noqa: E402
import rcfn  # noqa: E402
from rcfn import ARG_G, ARG_X, CC, SAVED, VOLATILE, Unsupported  # noqa: E402
import rcszo  # noqa: E402
import rcvar  # noqa: E402

REL = {"e": (1, 0), "ne": (2, 0), "l": (3, 1), "g": (4, 1), "le": (5, 1), "ge": (6, 1),
       "b": (3, 2), "a": (4, 2), "be": (5, 2), "ae": (6, 2)}
INV = {1: 2, 2: 1, 3: 6, 6: 3, 4: 5, 5: 4}
NCC = {a: b for p in ("e ne", "l ge", "le g", "b ae", "be a", "s ns", "p np", "o no") for a, b in (p.split(), p.split()[::-1])}
SWAP = {1: 1, 2: 2, 3: 4, 4: 3, 5: 6, 6: 5}
ADD, SUB, MUL, SHL, AND, OR, XOR, DIV, REM, SHR, NEG, NOT = (0x52c, 0x52d, 0x52e, 0x530, 0x531, 0x532, 0x533, 0x534,
                                                            0x535, 0x537, 0x516, 0x515)
LOG = {1: 0, 2: 1, 4: 2, 8: 3}


def sx(v, n):
    """signed value of the low n bytes"""
    v &= (1 << 8 * n) - 1
    return v - (1 << 8 * n) if v >> (8 * n - 1) else v


class N:
    """expression node.  op: r read (x: location, later web) / c integer / f float / ga address of data / fn address of
    code / sa address in the frame / m memory / ea address sum (both: a = [base, index], x = (log2 scale, disp, address,
    frame offset)) / cv conversion / b binary / u unary (x: IL operator) / fl flags / cc condition on flags / cmp
    comparison (x: relation) / bool 1:0 / sel choice / call / in intrinsic"""
    __slots__ = ("op", "a", "T", "x", "d")

    def __init__(self, op, a=(), T=(0, 4), x=None):
        self.op, self.a, self.T, self.x, self.d = op, list(a), T, x, None

    def set(self, o):
        self.op, self.a, self.T, self.x, self.d = o.op, o.a, o.T, o.x, o.d

    def copy(self):
        n = N(self.op, [c.copy() if c is not None else None for c in self.a], self.T, self.x)
        n.d = self.d
        return n

    def walk(self):
        yield self
        for c in self.a:
            if c is not None:
                yield from c.walk()

    def __repr__(self):
        a = ", ".join(map(repr, self.a))
        t = "%s%d" % ({0: "", 1: "s", 2: "u", 5: "f", 12: "x", 6: "B", 9: "cc"}.get(self.T[0], "?"), self.T[1])
        if self.op == "r":
            return "%s:%s" % ("w%d" % self.x if isinstance(self.x, int) else self.x, t)
        if self.op == "c":
            return "#%d" % self.x
        if self.op in ("m", "ea"):
            s, d, va, so = self.x
            p = ["%x" % va] if va else []
            p += ["fr%+d" % so] if so is not None else []
            p += [repr(self.a[0])] if self.a[0] else []
            p += ["%r*%d" % (self.a[1], 1 << s)] if self.a[1] else []
            return "%s[%s%+d]:%s" % ("&" if self.op == "ea" else "", " + ".join(p), d, t)
        if self.op == "call":
            return "%s(%s):%s" % (("%x" % self.x["t"]) if self.x["t"] else "*", a, t)
        x = ("%x" % self.x) if isinstance(self.x, int) else str(self.x) if self.x is not None else ""
        return "%s%s(%s):%s" % (self.op, "." + x if x else "", a, t)


def bare(n):
    """an expression as text without the signedness its readers gave it"""
    return re.sub(r":[su](\d)", r":\1", repr(n))


def alike(a, b):
    """the same value, whatever signedness their readers gave the parts: it counts only where it decides the value"""
    if bare(a) != bare(b):
        return False
    for p, q in zip(a.walk(), b.walk()):
        if p.op == "cv" and p.a[0].T[0] != q.a[0].T[0] or p.op in ("cmp", "sel", "in") and repr(p) != repr(q) or \
                p.op == "b" and p.x in (SHR, DIV, REM) and p.T[0] != q.T[0]:
            return False
    return True


VCL = (12, 13, 14)                                            # classes of the vector types
LOADU = {12: "_mm_loadu_ps", 13: "_mm_loadu_pd", 14: "_mm_loadu_si128"}
STOREU = {12: "_mm_storeu_ps", 13: "_mm_storeu_pd", 14: "_mm_storeu_si128"}


class Any(tuple):
    """type of a 16-byte access without a known alignment (movups): only the _mm_loadu_* / _mm_storeu_* intrinsics make it"""
SSOP = {ADD: "_mm_add_ss", SUB: "_mm_sub_ss", MUL: "_mm_mul_ss", DIV: "_mm_div_ss"}
SSIN = {"sqrtf": "_mm_sqrt_ss", "maxss": "_mm_max_ss", "minss": "_mm_min_ss"}
VT = {"__m128": (12, 16), "__m128d": (13, 16), "__m128i": (14, 16), "int": (1, 4), "unsigned int": (2, 4), "__int64": (1, 8)}


def C(v, n):
    return N("c", (), (0, n), sx(v, n))


def B(op, a, b, n, cls=0):
    return N("b", [a, b], (cls, n), op)


def cv(T, a):
    return simp(N("cv", [a], T))


def magic(d, n, signed):
    """(multiplier, shift, whether the dividend is added) of a division by d (MsGetSignedMagic, MsGetUnsignedMagic)"""
    full = 1 << n
    if signed:
        a = abs(d)
        t = (full >> 1) + (d < 0)
        lim, p = t - 1 - t % a, n - 1
    else:
        a = d
        lim, p = full - 1 - (full - d) % d, n - 1
    while True:
        p += 1
        q = 1 << p
        if q > lim * (a - q % a) if signed else q >= lim * (a - 1 - (q - 1) % a) and p >= n and (q + a - q % a) // a * a - q <= q >> n:
            break
    m = (q + a - q % a) // a
    if signed:
        m = sx(-m if d < 0 else m, n // 8)
        return m, p - n, (m < 0) != (d < 0)
    return m & full - 1, p - n, m >= full


def divisor(m, s, add, n, signed):
    """the constant whose division gives this multiplier and shift, or None"""
    full = 1 << n
    k = (m + full if add else m) if not signed else (m + full if add and m < 0 else m - full if add else m)
    if not k:
        return None
    e = round((1 << n + s) / abs(k)) if n + s < 900 else 0
    e = ((1 << n + s) + abs(k) // 2) // abs(k)
    for a in (e, e - 1, e + 1):
        d = -a if k < 0 else a
        if a > 1 and a & a - 1 and magic(d, n, signed) == (sx(m, n // 8) if signed else m, s, add):
            return d
    return None


class Def:
    __slots__ = ("loc", "size", "st", "id", "entry")
    _n = 0

    def __init__(self, loc, size, st, entry=None):
        self.loc, self.size, self.st, self.entry = loc, size, st, entry
        Def._n += 1
        self.id = Def._n


class St:
    """statement: def (d: Def, later web) / store (d: m node) / eff / br (x: target block) / ret / sw"""
    __slots__ = ("kind", "d", "e", "k", "x", "alt")

    def __init__(self, kind, d, e, k, x=None):
        self.kind, self.d, self.e, self.k, self.x, self.alt = kind, d, e, k, x, None

    def trees(self):
        t = [self.e] if self.e is not None else []
        return t + [self.d] if self.kind == "store" else t

    def nodes(self):
        for t in self.trees():
            yield from t.walk()

    def __repr__(self):
        d = "w%s" % self.d if isinstance(self.d, int) else self.d.loc if isinstance(self.d, Def) else self.d
        return "%3d %s %s%r%s" % (self.k, self.kind, "%s = " % (d,) if d is not None else "", self.e,
                                  " -> B%s" % self.x if self.kind == "br" else "")


class Blk:
    __slots__ = ("id", "S", "succ", "pred", "term", "next")

    def __init__(self, i):
        self.id, self.S, self.succ, self.pred, self.term, self.next = i, [], [], [], None, None


def scaled(n):
    """(x, c) with n = x * c"""
    if n.op == "b" and n.a[1].op == "c" and n.T[0] != 5:
        if n.x == MUL:
            return n.a[0], n.a[1].x
        if n.x == SHL and n.a[1].x < 31 and not (n.a[0].op == "b" and n.a[0].x in (AND, OR, XOR, SHR)):
            return n.a[0], 1 << n.a[1].x
    return n, 1


def product(x, c, n):
    return x if c == 1 else B(MUL, x, C(c, n), n)


def masked(n):
    """(x, m) with n = x & m"""
    if n.op == "b" and n.x == AND and n.a[1].op == "c":
        return n.a[0], n.a[1].x
    if n.op == "cv" and n.T[0] in (0, 1, 2) and n.a[0].T[0] == 2 and n.a[0].T[1] < n.T[1]:
        y, z = n.a[0], n.a[0].T[1]
        while y.op == "cv" and y.a[0].T[0] in (0, 1, 2) and y.a[0].T[1] >= y.T[1]:
            y = y.a[0]
        return y, (1 << 8 * z) - 1
    return None, 0


def merged(n, l, r):
    """((A ^ B) & m) ^ B = (A & m) | (B & ~m): Mul2Shift writes the mix of two values this way"""
    for p, b in ((l, r), (r, l)):
        q, m = masked(p)
        if q is None or q.op != "b" or q.x != XOR or q.T[1] < n.T[1]:
            continue
        for a, c in (q.a, q.a[::-1]):
            if alike(c, b) and not any(o.op in ("call", "in") for o in b.walk()):
                z = n.T[1]
                return B(OR, B(AND, a, C(m, z), z), B(AND, b.copy(), C(~m, z), z), z)
    return None


def lowest(n):
    """the float a vector is made of when its other places are zero"""
    if n.op == "in" and n.x == "_mm_load_ss":
        q = n.a[0]
        return N("m", q.a, (5, 4), q.x) if q.op == "ea" else N("m", [q, None], (5, 4), (0, 0, None, None))
    if n.op == "in" and n.x == "_mm_set_ss":
        return n.a[0]
    if n.op == "in" and n.x == "_mm_setzero_ps":
        return N("f", (), (5, 4), 0.0)
    return None


def packed(n):
    """intrinsics that belong together: one float written and read again, four floats put into a vector"""
    a = n.a
    if n.x == "sat" and a[0].op == "c" and a[1].op != "c":
        return N("in", [a[1], a[0], a[2]], n.T, n.x)
    if n.x == "_mm_set_ss" and a[0].op == "in" and a[0].x == "_mm_cvtss_f32":
        return a[0].a[0]
    if n.x == "_mm_cvtss_f32" and a[0].op == "in" and a[0].x == "_mm_set_ss":
        return a[0].a[0]
    if n.x == "_mm_unpacklo_ps" and all(x.op == "in" and x.x == "_mm_unpacklo_ps" for x in a):
        L = [lowest(x) for q in a for x in q.a]
        if None not in L:
            return N("in", [L[3], L[1], L[2], L[0]], n.T, "_mm_set_ps")
    return n


def simp(n):
    """one node, its operands being simple already.  Products and quotients: Mul2Shift, LoDivOrRemByPow2 undone"""
    a = n.a
    if n.op == "in":
        return packed(n)
    if n.op == "cv":
        x = a[0]
        if x.T[0] == 0 and x.op in ("r", "m", "b", "u", "sel", "cv", "call") and n.T[0] in (1, 2) and n.T[1] > x.T[1]:
            x.T = (n.T[0], x.T[1])                            # the extension shows the signedness of the value
        if n.T[0] == 5 and x.op == "cv" and x.T == (2, 8) and x.a[0].T[1] == 4 and x.a[0].T[0] != 5:
            x.a[0].T = (2, 4)                                 # unsigned int -> float goes through 64 bits
            return N("cv", [x.a[0]], n.T)
        if x.op == "cv" and x.T == (1, 8) and x.a[0].T[0] == 5 and n.T[1] == 4 and n.T[0] != 5:
            return N("cv", [x.a[0]], (2, 4))
        if x.op == "c" and n.T[0] != 5 and n.T[1] == 2 and x.T[1] == 4 and 0x8000 <= x.x <= 0xffff:
            return N("c", (), (2, 2), x.x)                    # `mov r32, 0xffff`: an unsigned one; a signed one fills the upper half
        if x.op == "c" and n.T[0] != 5 and x.T[0] != 5:
            v = x.x if x.T[0] != 2 else x.x & ((1 << 8 * x.T[1]) - 1)
            return N("c", (), n.T, sx(v, n.T[1]))
        if n.T[0] in (0, 1, 2) and x.T[0] in (0, 1, 2):
            if x.op == "cv" and a[0].a[0].T[0] in (0, 1, 2) and n.T[1] <= x.T[1]:       # a part of a widened value
                y = x.a[0]
                if n.T[1] == y.T[1]:
                    return y
                return simp(N("cv", [y], n.T if n.T[1] < y.T[1] else (x.T[0], n.T[1])))
            if n.T[1] == x.T[1]:
                return x
            if x.op == "bool" or x.op == "sel" and (n.T[1] < x.T[1] or x.a[1].op == x.a[2].op == "c"):
                y = N(x.op, x.a, (x.T[0], n.T[1]), x.x)
                if x.op == "sel":
                    y.a = [x.a[0]] + [simp(N("cv", [z], n.T)) for z in x.a[1:]]
                return y
    elif n.op == "b":
        l, r = a
        if l.op == "c" and r.op == "c" and n.x in (ADD, SUB, AND, OR, XOR) and n.T[0] != 5:
            v = {ADD: l.x + r.x, SUB: l.x - r.x, AND: l.x & r.x, OR: l.x | r.x, XOR: l.x ^ r.x}[n.x]
            return N("c", (), n.T, sx(v, n.T[1]))
        if n.x == ADD and r.op == "c" and l.op == "b" and l.x == ADD and l.a[1].op == "c" and n.T[0] != 5:
            return simp(N("b", [l.a[0], C(l.a[1].x + r.x, n.T[1])], n.T, ADD))
        if n.x == ADD and r.op == "c" and r.x == 0:
            return l
        if n.x == ADD and l.op in ("ga", "sa") and r.op == "c":
            return N(l.op, (), l.T, l.x + r.x)
        if n.x == ADD and "tlsblk" in (l.op, r.op):
            return address(N("ea", [l, r], (0, 8), (0, 0, None, None)))
        if n.x in (ADD, SUB) and l.op == "in" and l.x.startswith("_InterlockedExchangeAdd") and r.op == "c" and \
                r.x in (1, -1) and l.a[1].op == "c" and l.a[1].x == (r.x if n.x == ADD else -r.x):
            return N("in", l.a[:1], l.T, "_Interlocked" + ("In" if l.a[1].x == 1 else "De") + "crement" + l.x[23:])
        if n.T[0] != 5 and n.x in (ADD, SUB, MUL, SHL) and n.T[1] >= 4:
            m = products(n, l, r)
            if m is not None:
                return m
        if n.x == OR and n.T[1] == 8:                         # rdtsc: the upper half (edx) put above the lower one again
            for p, q in ((l, r), (r, l)):
                if p.op == "r" and q.op == "b" and q.x == SHL and q.a[1].op == "c" and q.a[1].x == 32 and q.a[0].op == "b" and \
                        q.a[0].x == SHR and q.a[0].a[1].op == "c" and q.a[0].a[1].x == 32 and q.a[0].a[0].op == "r" and q.a[0].a[0].x == p.x:
                    return p
        if n.x == XOR and n.T[0] != 5 and n.T[1] >= 4:
            m = merged(n, l, r)
            if m is not None:
                return m
        if n.x == SHR and n.T[0] == 1 and r.op == "c" and l.op == "b" and r.x > 0:
            x = l.a[0]
            if l.x == ADD and l.a[1].op == "b" and l.a[1].x == AND and l.a[1].a[1].op == "c" and \
                    l.a[1].a[1].x == (1 << r.x) - 1 and issign(l.a[1].a[0], x) or \
                    l.x == SUB and r.x == 1 and issign(l.a[1], x):
                return B(DIV, x, C(1 << r.x, n.T[1]), n.T[1], 1)
    elif n.op in ("m", "ea"):
        n = address(n)
    elif n.op == "cc" and a[0].op == "fl":
        return condition(n.x, a[0])
    return n


def issign(n, x):
    """n is the sign of x in every bit"""
    return n.op == "b" and n.x == SHR and n.T[0] == 1 and n.a[1].op == "c" and n.a[1].x == 8 * n.T[1] - 1 and \
        alike(n.a[0], x)


def products(n, l, r):
    z = n.T[1]
    if n.x in (ADD, SUB) and l.op != "c" and r.op != "c":
        (x, p), (y, q) = scaled(l), scaled(r)
        c = p + q if n.x == ADD else p - q
        if alike(x, y) and c and not any(o.op in ("call", "in") for o in x.walk()):
            return product(x, c, z)
    elif n.x == SHL and r.op == "c" and scaled(n)[1] > 1 or n.x == MUL and r.op == "c":
        c = 1 << r.x if n.x == SHL else r.x
        x, p = scaled(l)
        if p != 1 or n.x == SHL:
            return product(x, sx(p * c, z), z)
    return None


_TLS = {}


def tls():
    """(first, last) address of the thread-local section, address of _tls_index"""
    if not _TLS:
        import rcpe
        im = rcpe.image()
        q = next((x for x in im.secs if x[0].startswith(".tls")), None)
        pe = struct.unpack_from("<I", im.b, 0x3c)[0]
        d = struct.unpack_from("<I", im.b, pe + 24 + 112 + 9 * 8)[0]
        a, e, ix = struct.unpack("<3Q", im.read(im.base + d, 24)) if d else (0, 0, 0)
        _TLS.update(lo=im.base + q[1] if q else a, hi=im.base + q[1] + q[2] if q else e, ix=ix)
    return _TLS


_IAT = None


def iat(va):
    """is va a slot of the import table?"""
    global _IAT
    if _IAT is None:
        import rcpe
        if rcpe.EXT is not None:
            _IAT = rcpe.EXT.iat
            return _IAT[0] <= (va or 0) < _IAT[1]
        b = rcpe.image().b
        pe = struct.unpack_from("<I", b, 0x3c)[0]
        a, n = struct.unpack_from("<II", b, pe + 24 + 112 + 8 * 12)
        _IAT = 0x140000000 + a, 0x140000000 + a + n
    return _IAT[0] <= (va or 0) < _IAT[1]


def address(n):
    """base and index parts of an address put into the sum: [t] with t = x + c is [x + c]"""
    s, d, va, so = n.x
    b, i = n.a
    for _ in range(8):
        if b is not None and b.op == "b" and b.x == ADD and b.a[1].op == "c":
            d, b = d + b.a[1].x, b.a[0]
        elif b is not None and b.op == "ea" and (i is None or b.a[1] is None) and not (va or so is not None):
            if b.a[1] is not None:
                s, i = b.x[0], b.a[1]
            d, va, so, b = d + b.x[1], b.x[2], b.x[3], b.a[0]
        elif b is not None and b.op == "ga" and not va and so is None:
            va, b = b.x, None
        elif b is not None and b.op == "sa" and not va and so is None:
            so, b = b.x, None
        elif b is not None and b.op == "tlsarr" and i is not None and s == 3 and not d and n.op == "m" and \
                (i.op == "tlsidx" or i.op == "cv" and i.a[0].op == "tlsidx"):
            return N("tlsblk", (), (0, 8))
        elif b is not None and b.op == "tlsblk" and not va and so is None:
            va, b = tls()["lo"], None
        elif i is not None and i.op == "tlsblk" and s == 0:
            b, i = i, b
        elif b is not None and b.op == "c":
            d, b = d + b.x, None
        elif i is not None and i.op == "c":
            d, i = d + (i.x << s), None
        elif i is not None and i.op in ("ga", "sa", "ea") and s == 0 and b is not None:
            b, i = i, b
        elif i is not None and b is None and s == 0:
            b, i = i, None
        else:
            break
    if va and d:
        va, d = va + d, 0
    if so is not None and d:
        so, d = so + d, 0
    if n.op == "ea" and b is None and i is None:
        if va:
            return N("ga", (), n.T, va)
        if so is not None:
            return N("sa", (), n.T, so)
        return N("c", (), n.T, d)
    if n.op == "ea" and i is None and not va and so is None:
        return b if not d else N("b", [b, N("c", (), n.T, d)], n.T, ADD)
    if i is not None and i.op == "b" and scaled(i)[1] > 1:
        x, p = scaled(i)
        i, s = product(x, p << s, 8), 0
    if n.op == "ea" and i is not None and not va and so is None:
        x, p = scaled(i)
        y, q = scaled(b) if b is not None else (x, 0)
        if alike(x, y) and p << s > 1 and not any(o.op in ("call", "in") for o in x.walk()):
            x = product(x, (p << s) + q, 8)                   # a multiplication by 3, 5, 9 or a power of two
            return x if not d else N("b", [x, N("c", (), n.T, d)], n.T, ADD)
    m = N(n.op, [b, i], n.T, (s, d, va, so))
    return m


def condition(cc, fl):
    k, a = fl.x, fl.a
    n = fl.T[1]
    if k == "res":                                            # flags of a result: compared with 0
        z = N("c", (), (0, n), 0)
        r = {"e": 1, "ne": 2, "s": 3, "ns": 6, "l": 3, "ge": 6, "le": 5, "g": 4}.get(cc)
        v = a[0]
        if r in (1, 2) and v.op == "b" and v.x == AND and v.a[1].op == "c" and v.a[1].x > 0 and v.a[0].op == "cv" and \
                v.a[0].a[0].T[0] != 5 and v.a[0].a[0].T[1] > n:       # a test of few bits is done on the low part
            x = v.a[0].a[0]
            n = x.T[1]
            return N("cmp", [B(AND, x, C(v.a[1].x, n), n), C(0, n)], (0, n), r)
        if r is not None:
            return N("cmp", [a[0], z], (0 if r < 3 else 1, n), r)
        if cc in ("a", "be"):
            return N("cmp", [a[0], z], (2, n), 2 if cc == "a" else 1)
    if k == "cmp":
        if cc in ("e", "ne") and a[0].op == "in" and a[0].x.startswith("_InterlockedExchangeAdd") and \
                a[1].op == "c" and a[1].x == 1 and a[0].a[1].op == "c" and a[0].a[1].x == -1:
            return N("cmp", [N("in", a[0].a[:1], a[0].T, "_InterlockedDecrement" + a[0].x[23:]), C(0, n)], (0, n), REL[cc][0])
        if cc in REL:
            r, c = REL[cc]
            return N("cmp", a, (c or fl.T[0], n), r)
        if cc in ("s", "ns"):
            z = N("c", (), (0, n), 0)
            v = a[0] if a[1].op == "c" and a[1].x == 0 else B(SUB, a[0], a[1], n)
            return N("cmp", [v, z], (1, n), 3 if cc == "s" else 6)
    if k == "f" and cc in ("a", "ae", "b", "be", "e", "ne"):
        return N("cmp", a, fl.T, {"a": 4, "ae": 6, "b": 3, "be": 5, "e": 1, "ne": 2}[cc])
    if k == "bt" and cc in ("b", "ae"):                       # carry = the bit
        return N("cmp", [a[0], N("c", (), (0, n), 0)], (0, n), 2 if cc == "b" else 1)
    raise Unsupported("condition %s on %s" % (cc, k))


class Lift(rcszo.Rules):
    def __init__(self, addr, opts=None, dec=None):
        import rcdec
        self.opts = dict({k: "0" for k in OFF}, **(opts or {}))
        self.tailed, self.sides, self.wonly, self.backs, self.late = False, 0, set(), 0, False
        self.twob = set()                                    # variables whose second reader went after SizeOpt
        self.loops1, self.u2c = None, set()                   # u2c: stores of a 2-byte constant the source has unsigned
        self.va = int(addr, 16)
        self.addr = addr
        self.dec = dec or rcdec.Dec(addr, {"join": 1})
        self.fn = self.dec.fn
        if self.fn.eh and "esc" not in self.opts:             # an object the cleanup code destroys has an address
            import rceh
            A = {o for o in rceh.cells(self.va)[1] if o < 0}
            if A:
                self.opts["esc"] = sorted(A)
        self.ins = self.fn.ins
        self.notes = []
        self.unordered()
        self.B0 = {b.idx: b for b in self.fn.blocks}
        self._vf, self.ranks, self.passon, self.keeps = None, 0, 0, 0
        self.blk = {k: b.idx for b in self.fn.blocks for k in range(b.start, b.end)}
        self.frames()
        self.flagged, self.taken, self.unf = self.flagstore(), set(), set()
        self.udt, self.udtw, self.udtax, self.vanish = None, set(), (), 0
        self.ways()
        self.signature()
        self.stack()
        self.build()
        self.edges(self.opts.get("edge", ""))
        self.webs()
        if self.need > len(self.params):                      # a later argument is set: the one before it is handed on
            return self.__init__(addr, dict(self.opts, np=self.need), self.dec)
        self.unread()
        self.pcopy()
        self.scan()
        self.promos = self.promoted(self.opts.get("rep", ""))
        self.settle()
        if self.opts.get("sw") != "0":
            self.chains()
        self.parts = self.sets = self.plains = self.priors = self.volst = 0
        self.left = set()
        if self.opts.get("part") != "0":
            self.partial()
        self.rounds()
        if self.opts.get("tail", "1") == "1":
            self.tails()
        self.exits()
        self.late = True
        self.settle()
        self.noprefetch()
        if self.opts.get("exit") == "tail":
            self.join("tail")
        R = [s for i in self.order for s in self.B[i].S if s.kind == "ret" and s.e is not None]
        self.copies |= any(n > 1 for n in collections.Counter(self.leave(s) for s in R).values()) or self.sole(R)
        self.divs()
        self.vains = self.vain(self.opts.get("vain", ""))
        self.known = self.unthread({"1": True, "0": False}.get(self.opts.get("thr", ""), "kept"))
        if self.opts.get("set") != "0":
            self.bitsets()
        if self.opts.get("prior") != "0":
            self.prior()
        self.zeros = 0
        if self.opts.get("zero") != "0":
            self.zerofirst()
        self.carries = 0
        if self.opts.get("carry") != "0":
            self.carry()
        self.scan()
        self.reread()
        self.field()
        self.indvar()
        self.natural()
        self.lonely()
        self.overwritten()
        self.unmerge()
        self.szo()
        E = {n.x for i in self.order for s in self.B[i].S for n in s.nodes() if n.op == "sa" and self.atobj(n.x) is None}
        if E - set(self.opts.get("esc", ())):                 # an address that lives on in a variable: an object after all
            return self.__init__(addr, dict(self.opts, esc=sorted(E | set(self.opts.get("esc", ())))), self.dec)
        if self.opts.get("plain") != "0":
            self.vanish = self.vanished()
            self.plain()
        self.hcopy()
        self.squeezed()
        self.types()
        self.hold()
        self.widened()
        self.cleared()
        self.compared()
        self.truth4()

    # ---- the frame
    def lone(self):
        """is a home cell in front of the saved registers skipped?  True / False, None when no register is saved there.  A
        local in the first cell that can be had (small ones come first in ColorStackElements): nothing lies in front of it"""
        S, U = set(), set()
        for k, x in enumerate(self.ins):
            for i, o in enumerate(x.ops):
                if o.k == "m" and o.base == "rsp" and self.fn.rsp.get(k) is not None:
                    e = self.fn.rsp[k] + o.disp
                    if 0 < e < 40:
                        U.add(e // 8 * 8)
                        if i == 0 and x.mn == "mov" and k < 40 and x.ops[1].k == "r" and x.ops[1].reg in KEPT and x.ops[1].w == 64:
                            S.add(e)
        if not S:
            V = [o for o in set(self.objs) | self.slots if 8 <= o < 0x28 and o not in self.homed and o not in self.saves]
            return False if V and min(V) // 8 <= len(self.params) + 1 and self.opts.get("lone") != "0" else None
        return any(c < max(S) and c not in U for c in (8, 16, 24, 32))

    @property
    def speed(self):
        """is the function built for speed?  The bit MscProcessPragstat 10189b30 takes from the function's options (/Ot, /Os)"""
        import rcbench
        return not any(f in ("/O1", "/Os") for q in rcbench.flag_sets_of(self.addr, []) for f in q)

    def stays(self):
        """a call directly in front of the epilogue that is no jump although nothing in sight forbids it.  LoCheckCallRetToJmp
        1016cfe0 leaves the call when the callee could reach an object of this function, and a small struct passed to this
        function by value counts as one, whether it is used or not.  Returns the number of the parameter that is one (behind
        the last: one more, which nobody reads), None when there is no such call"""
        if self.objs or self.fn.eh or self.opts.get("byval") == "0" or piece(self.addr) or any(x.mn == "jmp" and k in self.args for k, x in enumerate(self.ins)):
            return None
        hit, goal = False, {x.ops[0].val for x in self.ins if x.mn[0] == "j" and x.ops and x.ops[0].k == "i"}
        for k, x in enumerate(self.ins):
            if x.mn != "ret":
                continue
            j, late, shared = k - 1, x.addr in goal, False
            while j >= 0 and (self.ins[j].mn == "pop" or self.ins[j].mn == "add" and self.ins[j].ops[0].k == "r" and
                              self.ins[j].ops[0].reg == "rsp" or self.ins[j].mn in ("mov", "movaps", "lea") and
                              self.ins[j].ops[0].k == "r" and self.ins[j].ops[0].reg in EPI and self.ins[j].ops[1].k == "m" and
                              (self.ins[j].ops[1].base in ("rsp", "r11"))):
                if self.ins[j].addr in goal:
                    if self.ins[j].mn == "pop":
                        late = True
                    else:
                        shared = True
                j -= 1
            if late or j < 0 or self.ins[j].mn != "call" or j not in self.args:
                continue                                      # a way that joins behind the marker of the epilogue: never a jump
            if shared or self.ins[j + 1].addr in goal:        # LoFinalTryCallRetToJmp 1016cba0 copies an exit that several ways
                T = self.ins[j + 1:k + 1]                     # share when it is shorter than 8 bytes (/Os: never)
                n = sum(y.size for y in T)
                if not any(y.mn == "pop" for y in T) and T[0].mn == "add" and T[0].ops[1].val == (max(0x20, 8 * len(self.args[j])) + 15 & ~15) + 8:
                    n -= 4                                    # the frame is the argument area alone: it goes away
                if n >= 8 or not self.speed:
                    continue
            n = len(self.args[j])
            if n > 4:                                         # the same places of the caller's own area are no obstacle
                c = next((q for i in self.order for t in self.B[i].S for q in t.nodes() if q.op == "call" and q.x.get("k") == j), None)
                A = c.a[len(c.a) - n:] if c is not None and len(c.a) >= n else []
                if len(self.pweb) < n or not A or any(self.strip(A[i]) != self.pweb[i] or self.pweb[i] in self.dfn for i in range(4, n)):
                    return None
            hit = True
        if not hit:
            return None
        if self.opts.get("byval", "")[:1] == "p":
            return int(self.opts["byval"][1:])
        G = [i for i, (loc, _t) in enumerate(self.params[:4]) if loc in ARG_G]
        back = {self.soff(o, k) for k, x in enumerate(self.ins) for i, o in enumerate(x.ops)
                if o.k == "m" and i and self.fr.get(k) is not None}
        for i in G:
            if 8 + 8 * i in self.homed and 8 + 8 * i in back:
                return i
        used = {q.x for i in self.order for t in self.B[i].S for q in t.nodes() if q.op == "r"}
        for i in G:
            if i < len(self.pweb) and self.pweb[i] not in used:
                return i
        return len(self.params)

    @staticmethod
    def strip(n):
        while n.op == "cv":
            n = n.a[0]
        return n.x if n.op == "r" else None

    def flagstore(self):
        """`mov dword [cell], 0` in front of the first call, the cell never touched again: the last argument of a call, or
        the flag the front end keeps for an object the function returns by value (its cleanup when the function is left by
        an exception)"""
        seen, out = {}, []
        for k, x in enumerate(self.ins):
            for i, o in enumerate(x.ops):
                if o.k == "m" and self.fr.get(k) is not None:
                    e = self.soff(o, k)
                    if e is not None:
                        seen.setdefault(e, []).append(k)
        for k, x in enumerate(self.ins):
            if x.mn == "call" or x.mn[0] == "j":
                break
            if x.mn == "mov" and x.ops[0].k == "m" and x.ops[0].w == 32 and x.ops[1].k == "i" and x.ops[1].val == 0:
                e = self.soff(x.ops[0], k)
                if e is not None and e < 0 and seen[e] == [k]:
                    out.append(k)
        return set(out)

    def soff(self, o, k):
        """offset of a memory operand from the entry stack pointer, None when it is no frame address"""
        if o.base == "rsp":
            return self.fn.rsp[k] + o.disp if self.fn.rsp.get(k) is not None else None
        f = self.fr[k].get(o.base)
        return f + o.disp if f is not None else None

    def written(self, x):
        mn = x.mn.split()[-1] if x.rep else x.mn
        if mn in ("cmp", "test", "push", "jmp", "ret", "bt") or mn.startswith(("comis", "ucomis")) or \
                mn[0] == "j" and mn[1:] in CC:
            return []
        if mn == "call":
            return VOLATILE
        out = [x.ops[0].reg] if x.ops and x.ops[0].k == "r" else []
        if mn in ("cdq", "cqo"):
            out = ["rdx"]
        elif mn in ("cdqe", "cwde"):
            out = ["rax"]
        elif mn in ("mul", "div", "idiv") or mn == "imul" and len(x.ops) == 1:
            out = ["rax", "rdx"]
        elif mn in ("xchg", "xadd") and x.ops[1].k == "r":
            out.append(x.ops[1].reg)
        elif mn == "cmpxchg":
            out.append("rax")
        elif x.rep:
            out = ["rcx", "rdi", "rsi", "rax"]
        return out

    def frames(self):
        """registers that hold a stack address (offset from the entry stack pointer) before each instruction"""
        first = self.fn.blocks[0].idx
        IN, work, self.fr = {first: {}}, [first], {}
        while work:
            i = work.pop()
            st = dict(IN[i])
            b = self.B0[i]
            for k in range(b.start, b.end):
                self.fr[k] = dict(st)
                x, o = self.ins[k], self.ins[k].ops
                new = None
                if x.mn == "mov" and o[0].k == o[1].k == "r" and o[0].w == 64:
                    new = self.fn.rsp.get(k) if o[1].reg == "rsp" else st.get(o[1].reg)
                elif x.mn == "lea" and o[0].w == 64 and not o[1].index and o[1].base not in (None, "rip"):
                    new = self.soff(o[1], k)
                elif x.mn in ("add", "sub") and o[0].k == "r" and o[1].k == "i" and o[0].reg in st:
                    new = st[o[0].reg] + (o[1].val if x.mn == "add" else -o[1].val)
                for r in self.written(x):
                    st.pop(r, None)
                if new is not None and o[0].reg != "rsp":
                    st[o[0].reg] = new
            for s in b.succ:
                m = dict(st) if s not in IN else {r: v for r, v in IN[s].items() if st.get(r) == v}
                if m != IN.get(s):
                    IN[s] = m
                    work.append(s)

    def ways(self):
        """registers written on some way before a block"""
        made = {b.idx: set().union(*[self.written(self.ins[k]) for k in range(b.start, b.end)]) if b.end > b.start else set()
                for b in self.fn.blocks}
        had = {b.idx: set() for b in self.fn.blocks}
        ch = True
        while ch:
            ch = False
            for b in self.fn.blocks:
                v = set().union(*[had[p] | made[p] for p in b.pred if p in had]) if b.pred else set()
                if v - had[b.idx]:
                    had[b.idx] |= v
                    ch = True
        self.had = had

    def most(self):
        """how many parameters there can be.  A local shares the home cell of a parameter only when that one is read as a
        plain operand on every way (MdmFlagUnsafeForStackPackParams): a local in the home cell of a register that the
        function's own code never reads shows that there is no such parameter"""
        own, cells, saves = set(), set(), set()
        for k, x in enumerate(self.ins):
            mn = x.mn
            zero = len(x.ops) > 1 and x.ops[0].k == "r" and (
                mn in ("xor", "sub", "sbb", "xorps", "xorpd", "pxor") and x.ops[1].k == "r" and x.ops[0].reg == x.ops[1].reg
                or mn == "or" and x.ops[1].k == "i" and x.ops[1].val == -1)
            for i, o in enumerate(x.ops):
                if o.k == "m":
                    R = [o.base, o.index]
                    e = self.soff(o, k) if self.fr.get(k) is not None else None
                    if e is not None and 8 <= e < 40:
                        cells.add(e // 8 - 1)
                        q = x.ops[1 - i] if len(x.ops) == 2 else None
                        if mn == "mov" and i == 0 and q.k == "r" and q.reg in SAVED and self.fresh(k, q.reg):
                            saves.add(e // 8 - 1)
                elif o.k == "r" and not zero and not (i == 0 and mn in ("mov", "lea", "pop", "movzx", "movsx", "movsxd", "movss",
                                                                      "movsd", "movaps", "movups", "movd", "movq") or mn.startswith("set")):
                    R = [o.reg]
                else:
                    R = []
                own |= {r for r in R if r in ARG_G + ARG_X and self.fresh(k, r)}
        if self.fn.eh:                                        # what only the cleanup code reads
            import rceh
            cells |= {e // 8 - 1 for q in rceh.cells(self.va)[:2] for e in q if 8 <= e < 40}
        n = [i for i in range(4) if ARG_G[i] in own or ARG_X[i] in own]
        free = [i for i in sorted(cells - saves) if i not in n]
        return min(free) if free and not (n and n[-1] > min(free)) else None

    def signature(self):
        """locations and types of the parameters and of every call's arguments"""
        def T(pt, val=None):
            if pt and pt[0] == "i" and pt[1]:
                return (1 if pt[2] else 2, pt[1] // 8)
            if pt and pt[0] == "p":
                return (1, 8)
            if pt and pt[0] == "f":
                return (5, pt[1] // 8)
            if val is None:
                return None
            return (5 if val.t == "f" else 12 if val.t == "v" else 0, val.w // 8)

        self.params = []                                      # (location, type or None)
        for i, (kind, pt, _nm) in enumerate(self.dec.params):
            loc = ("s", 0x28 + 8 * (i - 4)) if i >= 4 else ARG_X[i] if kind == "x" else ARG_G[i]
            self.params.append((loc, T(pt)))
        top = self.most()
        if top is not None and "params" not in self.dec.sk:
            self.params = self.params[:top]
        self.added = range(len(self.params), min(int(self.opts.get("np") or 0), 4))
        self.params += [(ARG_G[i], (1, 8)) for i in self.added]
        self.args, self.loose, self.sigs = {}, set(), {}
        for c in self.dec.calls:
            L = []
            self.sigs[c.ins] = c.x.get("sig")
            if not c.x.get("sig") or c.x["sig"]["src"] == "live-":
                self.loose.add(c.ins)
            rsp = c.x["rsp"]
            G = list(c.x["args"])
            while top is not None and len(G) > top and len(G) <= 4 and G[-1][0].op == "init" and \
                    G[-1][0].x in (ARG_G[len(G) - 1], ARG_X[len(G) - 1]):
                G.pop()                                       # nothing of the caller's is there
            for i, (val, kind, pt) in enumerate(G):
                t = T(pt, val)
                if i >= 4:
                    if rsp is None:
                        raise Unsupported("stack argument of a tail call")
                    w = c.x["sw"].get(i)
                    L.append((("s", rsp + 0x20 + 8 * (i - 4)), (t[0], w // 8) if w else t))
                else:
                    if kind == "x" and t[0] != 5:             # vectors are handed over by address: a register holds a float
                        t = (5, 4)
                    if kind != "x" and T(pt) is None and t != (0, 8) and self.opts.get("arg8") != "0" and self.moved8(c.ins, ARG_G[i]):
                        t = (0, 8)                            # the value went through memory in a narrower type (a union)
                    L.append((ARG_X[i] if kind == "x" else ARG_G[i], t))
            for i in range(c.x.get("nsig", 0), min(len(L), 4)):
                if L[i][0] == ARG_G[i] and self.tlsleft(c.ins, ARG_G[i]):
                    del L[i:]
                    break
            while self.on("swaps") and c.x.get("nsig", 0) < len(L) <= 4 and L[-1][0] == ARG_G[len(L) - 1] and self.swapped(c.ins, len(L) - 1):
                L.pop()
            self.args[c.ins] = L
        if self.opts.get("out") != "0":
            self.outgoing()
        rt = self.dec.ret_ty
        self.ret = None if rt is None else (5, rt[1] // 8) if rt[0] == "f" else (12, 16) if rt[0] == "v" else \
            (1, 8) if rt[0] == "p" else (0 if rt[2] is None else 1 if rt[2] else 2, rt[1] // 8)
        if self.dec.ret_zeroed and self.opts.get("wide") != "0":
            self.ret = (0, 4)                                 # a byte set in a register zeroed for it: the result is wider
        self.retbytes = self.ret in ((0, 0), (0, 4), (1, 4), (2, 4)) and self.retbyte()
        if self.retbytes and self.opts.get("rb") != "0":
            self.ret = (2, 1)
        if self.ret is not None and self.ret[0] in (0, 1, 2) and self.ret[1] != 1 and self.on("ret1") and self.retlow():
            self.ret = (2, 1)
        if self.ret in ((0, 4), (1, 4), (2, 4)) and any(
                x.text == "mov eax, eax" and self.ins[self.last(k)].mn == "ret" for k, x in enumerate(self.ins)):
            self.ret = (2, 8)                                 # a 4-byte value extended for its reader: the result has 8 bytes

    def tlsleft(self, k, r):
        """was register r last set for the address of a thread-local variable (`mov ecx,[_tls_index]; mov rax,gs:[58h]; mov edx,offset;
        mov rax,[rax+rcx*8]; .. [rdx+rax]`)?  The compiler made that value for itself: it is no argument of the call k"""
        lo = self.B0[self.blk[k]].start
        d = self.lastwrite(r, k, lo)
        x = self.ins[d] if d is not None else None
        if x is None or x.mn != "mov" or x.ops[0].k != "r":
            return False

        o = x.ops[1]
        if o.k == "m":
            return bool(o.seg) or o.base == "rip" and o.target == tls()["ix"]
        if o.k != "i" or x.ops[0].w != 32 or not 0 < o.val < tls()["hi"] - tls()["lo"]:
            return False
        for q, y, blocks in self.tlsregs(lo, k):
            if q > d and any(o.k == "m" and {o.base, o.index} & blocks and r in (o.base, o.index) for o in y.ops) or \
                    q > d and y.mn == "add" and y.ops[1].k == "r" and y.ops[1].reg == r and y.ops[0].k == "r" and y.ops[0].reg in blocks:
                return True
        return False

    def tlsregs(self, lo, hi):
        """(instruction, its number, registers that hold the thread's own block in front of it) of a stretch of one block"""
        blocks, arrays = set(), set()
        for q in range(lo, hi):
            y = self.ins[q]
            yield q, y, blocks
            o = y.ops[1] if y.mn == "mov" and len(y.ops) > 1 and y.ops[0].k == "r" else None
            new = o is not None and o.k == "m" and o.index and o.scale == 8 and not o.disp and o.base in arrays
            gone = set(self.written(y))
            blocks, arrays = blocks - gone, arrays - gone
            if new:
                blocks.add(y.ops[0].reg)
            elif o is not None and o.k == "m" and o.seg:
                arrays.add(y.ops[0].reg)

    def moved8(self, k, r):
        """is the argument register r of the call k filled by an 8-byte move?  LoLoadArgIntoReg 10147ae0 (read) moves an argument into
        as much of its register as the argument has bytes, so the parameter has 8 whatever was stored in the place before"""
        d = self.lastwrite(r, k, self.B0[self.blk[k]].start)
        x = self.ins[d] if d is not None else None
        return x is not None and x.mn == "mov" and x.ops[0].k == "r" and x.ops[0].w == 64 and x.ops[1].k in ("m", "r")

    def retbyte(self):
        """every return hands over `movzx eax, r8`.  LoReturn 1018d940 moves the value into the part of rax that the type of the
        result has, and a byte copy between registers is written as movzx: `return v` of a byte variable.  A result of 4 bytes
        would be a conversion of the variable, the same instruction.  A constant on one of the ways to the return decides for the
        4 bytes: FgEarlyTailDup 1016b3f0 copies the short return of a byte to that way, where the constant is written instead"""
        n = 0
        for b in self.fn.blocks:
            if b.end <= b.start or self.ins[b.end - 1].mn != "ret":
                continue
            todo, seen = [(b, b.end - 1)], set()
            while todo:
                q, e = todo.pop()
                k = next((k for k in range(e - 1, q.start - 1, -1) if "rax" in self.written(self.ins[k])), None)
                if k is None:
                    if not q.pred:
                        return False
                    for i in q.pred:
                        if i not in seen:
                            seen.add(i)
                            todo.append((self.B0[i], self.B0[i].end))
                    continue
                x = self.ins[k]
                if x.mn != "movzx" or x.ops[1].k != "r" or x.ops[1].w != 8 or x.ops[0].w != 32 or x.ops[1].reg == "rax":
                    return False
                r = x.ops[1].reg
                if not any(r in self.written(self.ins[j]) for j in range(q.start, k)) and \
                        any(self.byteway(i, q.idx, r, set()) is not None for i in q.pred):
                    return False
                n += 1
        return n > 0

    def byteway(self, p, q, r, seen):
        """the constant that the low byte of register r holds on the way from block p to block q (None: not known; set in
        front of the way, or tested by the branch)"""
        if (p, q) in seen:
            return None
        seen.add((p, q))
        b = self.B0[p]
        E = self.ins[b.start:b.end]
        if b.term == "jcc" and len(E) > 1 and b.succ[0] != b.succ[-1] and {"je": b.succ[0], "jne": b.succ[-1]}.get(E[-1].mn) == q:
            t = E[-2]
            if t.mn in ("test", "cmp") and t.ops[0].k == "r" and t.ops[0].reg == r and t.ops[0].w == 8:
                if t.mn == "test" and t.ops[1].k == "r" and t.ops[1].reg == r:
                    return 0
                if t.mn == "cmp" and t.ops[1].k == "i":
                    return t.ops[1].val & 255
        for x in reversed(E):
            if r in self.written(x):
                if x.mn == "xor" and x.ops[1].k == "r" and x.ops[1].reg == x.ops[0].reg:
                    return 0
                return x.ops[1].val & 255 if x.mn == "mov" and x.ops[1].k == "i" else None
        V = {self.byteway(i, p, r, seen) for i in b.pred if (i, p) not in seen}
        return V.pop() if len(V) == 1 else None

    def last(self, k):
        """the instruction behind k and the parts of the epilogue that follow it"""
        k += 1
        while k < len(self.ins) - 1 and (self.ins[k].mn in ("pop", "add") or self.ins[k].mn.startswith("mov") and self.ins[k].ops[0].k == "r" and
                                         self.ins[k].ops[0].reg in EPI and self.ins[k].ops[1].k == "m" and self.ins[k].ops[1].base in ("rsp", "r11")):
            k += 1
        return k

    def outgoing(self):
        """fifth and later arguments a callee's own code does not show: the area for them lies below every other object of
        the frame, and optimized code stores nothing in vain.  So a store below all places that are read or whose address is
        taken, made on every way to a call behind the last call before it, is an argument of that call; the registers in
        front of it are arguments as well.  In a function with exception states nothing is scheduled (Schedule 100bf7e0): there the
        arguments are set right in front of the call, and a store with another store behind it is the flag of a built result"""
        top, W = 0, {}                                        # lowest place read or pointed to; instruction -> (place, type)
        for b in self.fn.blocks:
            for k in range(b.start, b.end):
                x = self.ins[k]
                for i, o in enumerate(x.ops):
                    if o.k != "m":
                        continue
                    off = self.soff(o, k)
                    if off is None or off >= 0:
                        continue
                    if i or o.index or x.lock or x.mn == "lea" or not x.mn.startswith("mov"):
                        top = min(top, off)
                    elif not (self.fn.eh and x.ops[1].k == "i" and x.ops[1].val in (-2, (1 << 64) - 2)):
                        W[k] = off, (5, o.w // 8) if x.mn in ("movss", "movsd") else (0, o.w // 8)

        def last(k, hit):
            """what the last instructions `hit` accepts are on the ways to k, back to the call before; None: a way without one"""
            out, todo, seen = [], [(self.blk[k], k - 1)], set()
            while todo:
                bi, j = todo.pop()
                b = self.B0[bi]
                while j >= b.start:
                    if self.ins[j].mn == "call":
                        return None
                    h = hit(j)
                    if h is not None:
                        out.append(h)
                        break
                    if self.fn.eh and j not in W and self.ins[j].mn.startswith("mov") and self.ins[j].ops[0].k == "m":
                        return None
                    j -= 1
                else:
                    if not b.pred:
                        return None
                    for q in b.pred:
                        if q not in seen:
                            seen.add(q)
                            todo.append((q, self.B0[q].end - 1))
            return out
        for k, L in self.args.items():
            r = self.fn.rsp.get(k)
            if r is None or self.ins[k].mn != "call" or not W:
                continue
            C_ = []
            while True:
                off = r + 0x20 + 8 * len(C_)
                h = last(k, lambda j: W[j][1] if j in W and W[j][0] == off else None) if off + 8 <= top else None
                if not h:
                    break
                C_.append((("s", off), max(h, key=lambda t: t[1])))
            if len(C_) <= max(0, len(L) - 4):
                continue
            for i in range(len(L), 4):
                def made(j, i=i):
                    w = self.written(self.ins[j])
                    if ARG_X[i] in w and ARG_G[i] not in w:
                        return ARG_X[i], (5, 8 if self.ins[j].mn[-2:] == "sd" else 4)
                    if ARG_G[i] in w:
                        o = self.ins[j].ops[0]
                        return ARG_G[i], (0, 8 if o.k != "r" or o.w == 64 else 4)
                    return None
                h = last(k, made)
                if h is None and self.fresh(k, ARG_G[i]):
                    while len(self.params) <= i:              # a parameter that is only handed on
                        self.params.append((ARG_G[len(self.params)], (1, 8)))
                L.append(h[0] if h and len({q[0] for q in h}) == 1 else (ARG_G[i], (0, 8)))
            del L[4:]
            L += C_
            self.outs = getattr(self, "outs", 0) + 1

    def stack(self):
        """frame memory: objects whose address is taken, and slots (spilled values, saved registers)"""
        esc, acc, saves, dirty, points, got = set(self.opts.get("esc", ())), {}, set(), set(), {}, set()
        wide = {}                                             # frame offset -> (widths written, widths read)
        self.homed = {8 + 8 * i for i in range(4, len(self.params))}
        for b in self.fn.blocks:                              # the address of the thread's block put away: a cell of the compiler
            for k, x, T in self.tlsregs(b.start, b.end):
                if x.mn == "mov" and x.ops[0].k == "m" and x.ops[1].k == "r" and x.ops[1].reg in T and self.soff(x.ops[0], k) is not None:
                    self.fn.wall.add(self.soff(x.ops[0], k))
        self.pushed = set()
        stacked = {loc[1]: set() for loc, t in self.params if isinstance(loc, tuple) and t is None}
        for b in self.fn.blocks:
            dirty = set(self.had[b.idx])
            for k in range(b.start, b.end):
                x, fr = self.ins[k], self.fr[k]
                mn = x.mn
                for i, o in enumerate(x.ops):
                    if o.k == "m":
                        off = self.soff(o, k)
                        if off in stacked and mn != "lea":
                            stacked[off].add({"ss": (5, 4), "sd": (5, 8)}.get(mn[-2:]) if i else None)
                        if off is not None and mn != "lea":
                            if o.index or x.lock or mn in ("xadd", "cmpxchg", "xchg"):
                                esc.add(off)
                            else:
                                acc.setdefault(off, set()).add(o.w // 8)
                                r = i > 0 or not mn.startswith(("mov", "set"))
                                wide.setdefault(off, (set(), set()))[r].add(o.w // 8)
                                if r:
                                    got.add(off)
                        elif off is not None and o.index:
                            esc.add(off)
                        if o.index in fr:
                            esc.add(fr[o.index])
                    elif o.k == "r" and o.reg in fr and not (i == 0 and mn in ("mov", "lea", "pop", "movzx", "movsxd")):
                        if mn in ("add", "sub") and x.ops[1].k == "i" or mn == "mov" and x.ops[0].k == "r":
                            continue
                        esc.add(fr[o.reg])
                if mn in ("call", "jmp") and k in self.args:
                    pt = (self.sigs.get(k) or {}).get("pt") or []
                    for n, (loc, _t) in enumerate(self.args[k]):
                        if loc in fr:
                            esc.add(fr[loc])
                            if n < len(pt) and pt[n]:
                                points.setdefault(fr[loc], []).append(pt[n])
                if mn in ("push", "mov", "movaps", "movups"):  # entry values of callee-saved registers
                    r = x.ops[-1]
                    if r.k == "r" and r.reg in SAVED and r.reg not in dirty:
                        o = self.fn.rsp[k] - 8 if mn == "push" else self.soff(x.ops[0], k) if x.ops[0].k == "m" else None
                        if o is not None:
                            saves.add(o)
                            if mn == "push":
                                self.pushed.add(o)
                if b.idx == self.fn.blocks[0].idx and mn.startswith("mov") and x.ops[0].k == "m" and x.ops[1].k == "r":
                    o = self.soff(x.ops[0], k)
                    if self.fn.rsp[k] == 0 and any(loc == x.ops[1].reg and loc not in dirty and o == 8 + 8 * i
                                                   for i, (loc, _t) in enumerate(self.params)):
                        # in front of the prologue; a store behind it belongs to a local that shares the cell
                        self.homed.add(o)
                dirty.update(self.written(x))
        for i, (loc, t) in enumerate(self.params):            # a parameter on the stack only float instructions read
            if isinstance(loc, tuple) and t is None and len(stacked[loc[1]]) == 1 and None not in stacked[loc[1]]:
                self.params[i] = (loc, next(iter(stacked[loc[1]])))
        self.objs = {}                                        # frame offset -> size
        E = sorted(esc)
        low = min([o for o in self.pushed] + [0])             # the local area is a multiple of 16 bytes, padding above it
        low -= (low + 8) % 16
        for n, e in enumerate(E):
            if e >= 8:
                self.objs[e] = 8
                continue
            top = min([x for x in E[n + 1:n + 2]] + [s for s in saves | self.fn.wall if s > e] + [low if e < low else 0])
            self.objs[e] = top - e
        self.said = {}
        if "types" not in self.opts:                          # what the callees' prototypes say about them
            for e, P in points.items():
                (z, cls), w = max(P), self.objs[e]
                z = max([z] + [a + max(acc[a]) - e for a in acc if e + z <= a < e + w and a not in got])
                if z < w and (cls or w <= 8 or not any(e + z <= a < e + w for a in acc)):
                    self.objs[e] = self.said[e] = z     # what is written behind it and never read is part of it
        for e in self.objs:                                   # only its address is used and a cell of the compiler follows, which
            if e not in self.said and self.objs[e] <= 8 and not any(e <= a < e + self.objs[e] for a in acc) and \
                    (self.fn.copies if e >= 8 else e + self.objs[e] in self.fn.wall):
                self.objs[e] = 1                              # is no smaller: StackPack gives out the area by ascending size,
                #                                               and the home cells of parameters too
        if self.opts.get("asc") != "0":                       # the same without such a cell: ColorStackElements gives the home cells
            known = {a: max(x + max(acc[x]) - a for x in acc if a <= x < a + 8) for a in self.objs     # out in the order of size, so
                     if a >= 8 and any(a <= x < a + 8 for x in acc)}                                   # an object below a small one
            for e in self.objs:                                                                        # is no larger than that
                if e >= 8 and e not in self.said and self.objs[e] == 8 and not any(e <= a < e + 8 for a in acc) and \
                        any(a > e and n < 8 for a, n in known.items()):
                    self.objs[e] = 1
        size = self.opts.get("objsize") or {}
        for e, n in size.items():
            if int(e) in self.objs:
                self.objs[int(e)] = n
        self.acc = acc
        self.odds = {}
        odd = sorted(o for o, (w, r) in wide.items() if o not in saves and (o < 0 or w and o < 0x28) and r and
                     (not w or len(w) > 1 or max(r) > min(w)) and self.inobj(o) is None)
        while odd:                                            # set in parts and read whole: a struct that is copied
            o = e = odd.pop(0)
            e += max(acc[o])
            while odd and odd[0] <= -(-e // 8) * 8:
                e = max(e, odd[0] + max(acc[odd.pop(0)]))
            self.objs[o] = e - o
            self.odds[o] = e - o
        L = sorted((o, max(acc[o])) for o in acc if self.inobj(o) is None)
        while L:                                              # overlapping accesses: one object
            a, n = L.pop(0)
            e = a + n
            m = 1
            while L and L[0][0] < e:
                e = max(e, sum(L.pop(0)))
                m += 1
            if m > 1:
                self.objs[a] = e - a if a < 0 else 8
        self.slots = {o for o in acc if self.inobj(o) is None}
        self.saves = saves
        self.fits, self.under = 0, 0
        if self.fn.eh or self.opts.get("fit") == "old" or not self.partition(self.opts.get("fit") or "0"):
            self.members(len(self.params))
        # a local gets the home cell of a parameter only when that one is read as a plain operand on every way
        # (MdmFlagUnsafeForStackPackParams 10072750), else the first cell behind the homes of all parameters: a local
        # further up shows parameters nobody reads
        # (or something small lay in front of it that lives in a register now)
        n = len(self.params)
        free = [o // 8 - 1 for o in set(self.objs) | self.slots if 8 + 8 * n <= o < 0x28 and o not in saves and o not in self.homed]
        self.np = ["", str(min(free))] if free and min(free) > n else []
        if self.np and self.opts.get("npf") != "0" and not any(x.lock and x.mn != "inc" or x.mn == "xchg" for x in self.ins):
            self.np.reverse()                                 # nothing else in sight that could lie in front of it

    def partition(self, how):
        """the local area cut into objects StackPack lays out the way they lie in the game (rcframe): the order of the offsets
        is an order of sizes and reference counts, and no object leaves a hole behind it"""
        import rcframe
        floor, area, C = rcframe.cells(self)
        if len(C) < 2:
            return False
        key = (self.va, floor, area)
        if key not in FITS:
            FITS[key] = rcframe.fit(area, C, {e - floor: z for e, z in self.said.items() if e < 0}, best=5)
        F = FITS[key]
        if not F:
            return False
        self.fits = len(F)
        for e in [e for e in self.objs if floor <= e < 0]:
            del self.objs[e]
            self.said.pop(e, None)
        for i, n, s, z, _a in F[min(int(how), len(F) - 1)][1]:
            if n > 1 or C[i].esc or C[i].mix or z != C[i].w or s != C[i].off:
                self.objs[floor + s] = z
        self.slots = {o for o in self.acc if self.inobj(o) is None}
        return True

    def members(self, n):
        """a struct stays in memory when the address of one member is taken: the cells in front of an object may be
        members of it.  A cell of 8 bytes gets one of the four home cells while one is free (ColorStackElements), so a
        small object in the local area is the end of a larger one"""
        call = [self.fn.rsp[k] + 0x20 for k in self.args if self.ins[k].mn == "call" and self.fn.rsp.get(k) is not None]
        floor = max(call + [loc[1] + 8 for L in self.args.values() for loc, _t in L if isinstance(loc, tuple)] + [-self.fn.frame])
        self.under, how = 0, self.opts.get("under", "")
        S = {o for o in self.slots if floor <= o < 0 and o not in self.saves}
        home = sum(1 for o in set(self.objs) | self.slots if 8 <= o < 0x28 and o not in self.homed and o not in self.saves)
        for e in sorted(self.objs):
            if e >= 0:
                continue
            at = [e, e]                                       # cells side by side; with gaps
            for g in (0, 1):
                while True:
                    c = max((o for o in S if o < at[g] and (g or at[g] <= o + 8)), default=None)
                    if c is None or any(c < x < at[g] for x in self.objs):
                        break
                    at[g] = c
            self.under = max(self.under, 2 if at[1] != at[0] else 1 if at[0] != e else 0)
            at, sure = at[how == "2"], False
            if at - floor in range(1, 65) and e + self.objs[e] - at <= 8 and home < 4 - n and \
                    not any(floor <= x < at for x in set(self.acc) | set(self.objs)):
                at, sure = floor, self.opts.get("small") != "0"
                self.under = max(self.under, 1)
            if at != e and (how or sure):
                self.objs[at] = self.objs.pop(e) + e - at
                self.said.pop(e, None)
                self.slots -= {o for o in self.slots if at <= o < e}
                S -= {o for o in S if at <= o < e}

    def inobj(self, off):
        return next((e for e, n in self.objs.items() if e <= off < e + n), None)

    def atobj(self, off):
        """the object an address belongs to: the end of an array (a loop's bound) is no place of its own when a saved register or
        the return address lies there"""
        e = self.inobj(off)
        if e is None and off <= 0 and (off == 0 or off in self.saves or off in self.fn.wall):
            e = next((e for e, n in self.objs.items() if e < off == e + n), None)
        return e

    # ---- one statement per effect of an instruction
    def rd(self, loc, n, cls=0):
        return N("r", (), (cls, n), loc)

    def mem(self, o, T, k):
        if o.seg:
            if o.base or o.index or o.disp != 0x58:
                raise Unsupported("segment access")
            return N("tlsarr", (), (0, 8))
        if o.base == "rip":
            if o.target == tls()["ix"]:
                return N("tlsidx", (), (0, 4))
            return N("m", [None, None], T, (0, 0, o.target, None))
        ix = self.rd(o.index, 8) if o.index else None
        off = self.soff(o, k)
        if off is not None:
            if ix is None and off in self.slots:
                return N("r", (), T, ("s", off))
            return N("m", [None, ix], T, (LOG[o.scale], 0, None, off))
        d = o.disp + self.bias.get((k, o.base), 0)
        return N("m", [self.rd(o.base, 8) if o.base else None, ix], T, (LOG[o.scale], d, None, None))

    def val(self, o, k, T=None):
        n = T[1] if T else o.w // 8
        if o.k == "i":
            return C(o.val, n)
        if o.k == "r":
            if o.hi:
                return N("cv", [B(SHR, self.rd(o.reg, 4), C(8, 4), 4, 2)], (2, 1))
            return self.rd(o.reg, n, T[0] if T else 0)
        return self.mem(o, T or (0, n), k)

    def wr(self, loc, n, e, k):
        s = St("def", None, e, k)
        s.d = Def(loc, n, s)
        self.S.append(s)
        return s

    def addrof(self, o, k):
        m = self.mem(o, (0, 8), k)
        if m.op != "m":
            raise Unsupported("address of a slot")
        return address(N("ea", m.a, (0, 8), m.x))

    def put(self, o, n, e, k, T=None):
        if o.k == "r":
            if o.hi:
                raise Unsupported("write of a high byte register")
            return self.wr(o.reg, n, e, k)
        m = self.mem(o, T or (0, n), k)
        if m.op == "r":
            return self.wr(m.x, n, e, k)
        self.S.append(St("store", m, e, k))

    SETS = {"add", "sub", "and", "or", "xor", "shl", "shr", "sar", "rol", "ror", "imul", "mul", "div", "idiv", "inc", "dec",
            "neg", "cmp", "test", "bt", "bts", "btr", "btc", "xadd", "cmpxchg", "sbb", "adc", "call", "comiss", "comisd",
            "ucomiss", "ucomisd", "sal", "ptest"}

    def cc(self, x):
        mn = x.mn
        if mn in ("sbb", "adc"):
            return "b"
        for p in ("cmov", "set", "j"):
            if mn.startswith(p) and mn[len(p):] in CC:
                return CC[mn[len(p):]]
        return None

    def readers(self, k):
        """conditions that read the flags instruction k leaves"""
        out, todo, seen = set(), [(self.blk[k], k + 1)], set()
        while todo:
            bi, j = todo.pop()
            b = self.B0[bi]
            while j < b.end:
                c = self.cc(self.ins[j])
                if c:
                    out.add(c)
                if self.ins[j].mn in self.SETS:
                    break
                j += 1
            else:
                for s in b.succ:
                    if s not in seen:
                        seen.add(s)
                        todo.append((s, self.B0[s].start))
        return out

    def flags(self, kind, a, T, k):
        self.wr("fl", 1, N("fl", a, T, kind), k)

    def cond(self, cc):
        return N("cc", [self.rd("fl", 1)], (9, 0), cc)

    def fromtwo(self, b):
        """number of instructions at the head of a block that read flags set by different instructions on the ways to it"""
        n = 0
        for k in range(b.start, b.end) if len(b.pred) > 1 else ():
            if self.cc(self.ins[k]):
                n = k + 1 - b.start
            if self.ins[k].mn in self.SETS:
                break
        R, seen, todo = set(), set(), list(b.pred) if n else []
        while todo:
            i = todo.pop()
            if i not in seen:
                seen.add(i)
                q = self.B0[i]
                k = next((k for k in range(q.end - 1, q.start - 1, -1) if self.ins[k].mn in self.SETS), None)
                if k is None:
                    todo += q.pred
                else:
                    R.add(k)
        return n if len(R) > 1 else 0

    def spread(self, lead):
        """equal ends of several ways that became one piece of code (FgTryCommonTailMerge): what stands behind the
        comparisons goes back to each of them"""
        for i, K in lead.items():
            b, b0 = self.B[i], self.B0[i]
            whole = len(K) == b0.end - b0.start
            for p in list(b.pred):
                P = self.B[p]
                if len(P.succ) > 1:                           # the way gets a block of its own
                    Q = Blk(self.nid)
                    self.nid += 1
                    Q.succ, Q.pred, Q.term, Q.next = [i], [p], "jmp", i
                    self.B[Q.id] = Q
                    self.order.insert(self.order.index(p) + 1, Q.id)
                    P.succ = [Q.id if x == i else x for x in P.succ]
                    s = P.S[-1]
                    if s.kind == "br" and s.x == i:
                        s.x = Q.id
                    elif s.kind == "sw":
                        s.x = [Q.id if x == i else x for x in s.x[0]], Q.id if s.x[1] == i else s.x[1]
                    if P.next == i:
                        P.next = Q.id
                    b.pred = [Q.id if x == p else x for x in b.pred]
                    P = Q
                self.S = P.S
                for k in K:
                    self.step(self.ins[k], k, b0)
                if whole:
                    P.succ, P.term, P.next = list(b.succ), b.term, b.next
                    for s in set(b.succ):
                        self.B[s].pred.append(P.id)
            if whole:
                for s in set(b.succ):
                    self.B[s].pred = [x for x in self.B[s].pred if x != i]
                del self.B[i]
                self.order.remove(i)

    def unordered(self):
        """`ucomiss; jp X; jne X` and `ucomiss; jp F; je Y; F:` are one test for equality (an unordered pair is unequal): the block takes over
        the second jump, the first one is left out"""
        by = {b.idx: b for b in self.fn.blocks}
        for b in list(self.fn.blocks):
            if b.end == b.start or b.term != "jcc" or len(b.succ) != 2 or self.ins[b.end - 1].mn != "jp":
                continue
            q = by.get(b.succ[1])
            if q is None or q.end - q.start != 1 or list(q.pred) != [b.idx] or q.start != b.end or len(q.succ) != 2 or \
                    (self.ins[q.start].mn, b.succ[0]) not in (("jne", q.succ[0]), ("je", q.succ[1])):
                continue
            self.fn.sw_ins.add(b.end - 1)
            b.end, b.succ = q.end, list(q.succ)
            for t in {*q.succ}:
                by[t].pred = list(dict.fromkeys(b.idx if i == q.idx else i for i in by[t].pred))
            self.fn.blocks.remove(q)

    def build(self):
        self.B, self.order = {}, []
        lead = {}
        self.bias, self.deps, self.arms, self.fork = {}, 0, 0, None
        self.nid = max(b.idx for b in self.fn.blocks) + 1
        end = {}
        guards = {f["guard"] for f in self.fn.switches.values() if f["guard"] is not None}
        marks = self.states() if self.fn.eh else {}
        rceh_flag = os.environ.get("RCOBJ_result") != "0"      # FUN_e801: the object returned by value is complete (rcobj)
        cross, self.crossings = self.crossed(), []
        sunk = self.sunk(cross)
        front = {i: K for K, *T in sunk.values() for i in T}
        self.sinks = sum(len(K) for K, *T in sunk.values())
        for b in self.fn.blocks:
            q = Blk(b.idx)
            q.succ, q.pred, q.term = list(b.succ), list(b.pred), b.term
            self.B[b.idx] = q
            self.order.append(b.idx)
            self.S = q.S
            n = self.fromtwo(b)
            if n:
                lead[b.idx] = list(range(b.start, b.start + n))
            K = [k for k in range(b.start + n, b.end) if k not in self.fn.sw_ins and
                 k not in self.fn.chkstk and k not in guards]
            for k in front.get(b.idx, ()):                    # what both arms had at their head
                self.step(self.ins[k], k, b)
            if b.idx in sunk:
                K = [k for k in K if k not in sunk[b.idx][0]]
            over = cross.get(b.idx)
            if over and over[0] in K and K[-1] == b.end - 1:
                K.remove(over[0])
            else:
                over = None
            for k in self.moved(K) if self.fn.eh is None else K:
                if k in marks:
                    self.S.append(St("eff", None, N("call", [], (0, 8), {"t": 0xe001 + marks[k], "k": -1, "ts": [], "more": 0}), k))
                if self.fn.eh and k in self.fn.eh.get("pin", ()):      # FUN_eaXX(p): the address of an object for the cleanup code
                    n, reg = self.fn.eh["pin"][k]
                    self.S.append(St("eff", None, N("call", [self.rd(reg, 8)], (0, 8), {"t": 0xea00 + n, "k": -1, "ts": [(1, 8)], "more": 0}), k))
                if self.fn.eh and k in self.fn.eh.get("flag", ()) and rceh_flag:
                    self.S.append(St("eff", None, N("call", [], (0, 8), {"t": 0xe801, "k": -1, "ts": [], "more": 0}), k))
                if self.ins[k].mn.startswith("cmov") and self.ins[k].mn != "cmovo":
                    self.arms += 1
                    if self.opts.get("cond") != "sel" and not self.nested(k):
                        q = self.arm(q, k)
                        self.S = q.S
                        continue
                if over and k == b.end - 1:
                    self.uncross(q, k, over[0], over[1], b)
                    continue
                self.step(self.ins[k], k, b)
            end[b.idx] = q.id
            if over:
                pass
            elif b.term in ("fall", "jcc") and b.succ:
                q.next = b.succ[-1]
            elif b.term == "jmp":
                q.next = b.succ[0]
        for i, m, J, F, first in self.crossings:
            self.B[J].pred = [m if p == i else p for p in self.B[J].pred]
            self.order.insert(self.order.index(F) + (not first), m)
            if not first:
                self.B[F].term = "jmp"
        if self.arms:                                         # a block cut at its conditional moves ends as its last part
            for i in set(end):
                b = self.B[i]
                b.pred = [end.get(p, p) for p in b.pred]
        self.spread(lead)

    def crossed(self):
        """{block: (index of the assignment in front of the jump, it is the first arm)}: FgCrossJumpRemove 100b58e0 turns
        `jcc L1; r = X; jmp L2; L1: r = Y; L2:` into `r = X; jncc L2; r = Y; L2:`.  The first arm goes in front of the
        branch when it neither reads memory nor writes the flags; else the second one does under the same conditions, when
        only one of the two touches memory.  Neither may write what the other reads; floats and vectors are left alone"""
        how, out = self.opts.get("cross", ""), {}
        self.crossbacks = 0
        if how == "0":
            return out
        for b in self.fn.blocks:
            if b.term != "jcc" or len(b.succ) != 2 or b.succ[0] == b.succ[-1]:
                continue
            j, J, q = b.end - 1, b.succ[0], self.B0.get(b.succ[-1])
            if q is None or q.succ != [J] or q.end - q.start != 1 or self.ins[j].mn in ("jp", "jnp") or b.idx in (J, q.idx):
                continue
            y = self.ins[q.start]
            if not y.ops or y.ops[0].k != "r" or len(y.ops) < 2 or y.lock or y.rep or self.written(y) != [y.ops[0].reg]:
                continue
            r, w = y.ops[0].reg, y.ops[0].w
            if r.startswith("xmm") or r == "rsp" or self.touches(y, r):
                continue
            h = next((k for k in range(j - 1, b.start - 1, -1) if r in self.written(self.ins[k])), None)
            f = next((k for k in range(j - 1, b.start - 1, -1) if self.ins[k].mn in self.SETS), None)
            if h is None or f is None:
                continue
            x = self.ins[h]
            if x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd", "movabs") or x.ops[0].k != "r" or x.ops[0].w != w:
                continue
            R = {o.reg for o in x.ops[1:] if o.k == "r"} | {v for o in x.ops[1:] if o.k == "m" for v in (o.base, o.index) if v}
            Z = self.ins[h + 1:j]
            if any(self.touches(z, r) or R & set(self.written(z)) or z.mn == "call" for z in Z):
                continue
            mem = x.ops[1].k == "m" and x.mn != "lea"
            if mem and any(z.ops and z.ops[0].k == "m" and z.mn not in ("cmp", "test") for z in Z):
                continue
            first = not mem
            if mem and (y.mn not in self.SETS or any(o.k == "m" for o in y.ops) and y.mn != "lea" or q.pred != [b.idx]):
                continue
            if h < f:                                         # `r = X; if (C) r = Y;` leaves X here too, and never behind it
                if how == "back":
                    continue
                self.crossbacks += 1
            if self.fn.eh and h != j - 1:                     # never scheduled: it stands right in front of the jump
                continue
            out[b.idx] = (h, first)
        return out

    HEADS = {"mov", "lea", "movzx", "movsx", "movsxd", "movabs", "xor", "add", "sub", "and", "or", "imul", "shl", "shr", "sar", "neg", "not", "inc", "dec",
             "movaps", "movapd", "movss", "movsd", "movd", "movq", "movups", "movupd", "xorps", "xorpd", "movdqa", "movdqu", "cvtss2sd", "cvtsd2ss", "cvtsi2ss",
             "cvtsi2sd", "cvttss2si", "cvtdq2ps", "addss", "subss", "mulss", "divss", "shufps", "unpcklps"}

    def sunk(self, cross):
        """{block: ([instruction ..], arm, arm)}: FgTryHeadMerge 100b4540 moves what both arms of a branch begin with (equal
        instructions, FgMdInstrsMatch 100b53a0, in any order the dependences allow) in front of the compare, or between compare
        and jump when they interfere with the compare (FgTupInterferesWithCCSetter 1016c070) and leave the flags alone.  The
        target has one way in and nothing falls into it (FgOnePathToLabel).  Here: values the block computes and does not use,
        that nothing behind them in the block touches, and that both arms need.  By default only the certain case (it stands behind
        the compare and overwrites what that reads); in front of the compare `v = E; if (C)` gives the same code: 3,000 functions,
        87 texts change, exact with the value left in front 17, moved into the arms 13 (axis 1)"""
        how, out = self.opts.get("sink", ""), {}
        if how == "0" or self.fn.eh and how != "1":
            return out
        for b in self.fn.blocks:
            if b.term != "jcc" or len(b.succ) != 2 or b.succ[0] == b.succ[-1] or b.idx in cross:
                continue
            A, T = self.B0.get(b.succ[-1]), self.B0.get(b.succ[0])
            if A is None or T is None or A.pred != [b.idx] or T.pred != [b.idx]:
                continue
            j, take, Z, store = b.end - 1, [], [self.ins[b.end - 1]], False
            f = next((k for k in range(j - 1, b.start - 1, -1) if self.ins[k].mn in self.SETS or self.ins[k].mn in ("cmp", "test", "bt") or
                      "comis" in self.ins[k].mn), None)
            if f is None:
                continue
            for k in range(j - 1, b.start - 1, -1):
                x = self.ins[k]
                if x.mn == "call" or x.lock or x.rep:
                    break
                W = self.written(x)
                r = W[0] if len(W) == 1 else None
                copy = x.mn in ("mov", "movaps") and len(x.ops) == 2 and x.ops[1].k == "r"      # the allocator's own, or an argument: written out anyway
                ok = k != f and not copy and r is not None and r not in ("rsp", "rbp") and x.mn in self.HEADS and x.ops[0].k == "r" and x.ops[0].w >= 32
                if ok:
                    R = {o.reg for o in x.ops[1:] if o.k == "r"} | {v for o in x.ops for v in ((o.base, o.index) if o.k == "m" else ()) if v}
                    if self.touches(x, r):
                        R.add(r)
                    load = any(o.k == "m" for o in x.ops[1:]) and x.mn != "lea"
                    ok = not (load and store) and "rsp" not in R and \
                        not any(self.touches(z, r) or r in self.written(z) or R & set(self.written(z)) for z in Z) and \
                        self.needs(A.idx, r) and self.needs(T.idx, r)
                if ok:                                        # certain: it overwrites what the compare in front of it reads
                    sure = k > f and self.touches(self.ins[f], r)
                    ok = sure or how == "1"
                if ok:
                    take.append(k)
                else:
                    Z.append(x)
                    store = store or bool(x.ops) and x.ops[0].k == "m" and x.mn not in ("cmp", "test", "bt", "push") and "comis" not in x.mn
            if take:
                out[b.idx] = (take[::-1], A.idx, T.idx)
        return out

    def needs(self, i, r, seen=None):
        """the value in register r is read behind the beginning of block i before it is written; a call reads its argument registers"""
        seen = set() if seen is None else seen
        if i in seen:
            return False
        seen.add(i)
        b = self.B0[i]
        for k in range(b.start, b.end):
            x = self.ins[k]
            if self.touches(x, r):
                return True
            if x.mn == "call" or x.mn == "jmp" and not b.succ:
                return r in ("rcx", "rdx", "r8", "r9", "xmm0", "xmm1", "xmm2", "xmm3")
            if r in self.written(x):
                return False
            if x.mn == "ret":
                return r in ("rax", "xmm0") and self.ret is not None
        return any(self.needs(n, r, seen) for n in b.succ if n in self.B0)

    def touches(self, x, r):
        """instruction x reads register r (or a part of it)"""
        for i, o in enumerate(x.ops):
            if o.k == "m" and r in (o.base, o.index):
                return True
            if o.k == "r" and o.reg == r and (i or x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd", "movabs", "pop")) and \
                    not (x.mn == "xor" and x.ops[1].k == "r" and x.ops[0].reg == x.ops[1].reg):
                return True
        return x.mn in ("mul", "div", "idiv", "cdq", "cqo", "cdqe", "cwde") and r in ("rax", "rdx") or bool(x.rep) and r in ("rax", "rcx", "rsi", "rdi")

    def uncross(self, q, j, h, first, b):
        """the jump j at the end of block q over one assignment, the other assignment h in front of it: if / else again"""
        c, J, F = self.cc(self.ins[j]), b.succ[0], b.succ[-1]
        M = Blk(self.nid)
        self.nid += 1
        q.S.append(St("br", None, self.cond(NCC[c] if first else c), j, F if first else M.id))
        q.succ, q.term, q.next = ([F, M.id], "jcc", M.id) if first else ([M.id, F], "jcc", F)
        M.succ, M.pred, M.term, M.next = [J], [q.id], "jmp" if first else "fall", J
        self.B[M.id] = M
        self.S = M.S
        self.step(self.ins[h], h, b)
        self.crossings.append((b.idx, M.id, J, F, first))

    def states(self):
        """{instruction: exception state that begins in front of it}, from the compiler's table of places; written as a call
        of the pseudo function FUN_e001 + state (rceh turns these marks into objects)"""
        T = sorted(x for x in self.fn.eh["ip"] if self.va <= x[0] < self.va + self.fn.size)

        def at(k):
            s = -1
            for a, v in T:
                if a > self.ins[k].addr:
                    break
                s = v
            return s
        out = {}
        for b in self.fn.blocks:
            K = [k for k in range(b.start, b.end) if k not in self.fn.sw_ins]
            if not K:
                continue
            now = at(K[0])
            P = {at(self.B0[p].end - 1) for p in b.pred} or {-1}
            if P != {now}:
                out[K[0]] = now
            for k in K[1:]:
                if at(k) != now:
                    now = out[k] = at(k)
        return out

    def nested(self, k):
        """`xor r,r; cmp ..; cmovcc r,s; test r,r; jcc`: with an `if` around the assignment the way that keeps the zero would
        have been led past the test (GoptConstantFoldCompareBlk 101119f0), so the source had `cc ? s : 0`"""
        x = self.ins[k]
        r, b = x.ops[0].reg, self.B0[self.blk[k]]
        if self.opts.get("csel") == "0" or k + 2 >= b.end:
            return False
        y, z = self.ins[k + 1], self.ins[k + 2]
        if y.mn != "test" or any(o.k != "r" or o.reg != r for o in y.ops) or z.mn not in ("je", "jne"):
            return False
        for j in range(k - 1, b.start - 1, -1):
            y = self.ins[j]
            if y.mn == "call":
                return False
            if y.ops and y.ops[0].k == "r" and y.ops[0].reg == r and y.mn not in ("cmp", "test"):
                return y.mn == "xor" and y.ops[1].k == "r" and y.ops[1].reg == r
        return False

    def arm(self, q, k):
        """cmovcc d, s was `if (cc) d = s;`: the block q ends here -> the block behind the assignment.
        SsaSearchCmovs / Lower turn a branch around plain assignments into conditional moves."""
        x = self.ins[k]
        c = self.cc(x)
        o = x.ops
        n = o[0].w // 8
        last = self.fork
        if last and last[0] is q and not q.S:
            _q, h, M, E, cc = last
            if c == cc:
                self.S = M.S
                self.wr(o[0].reg, n, self.val(o[1], k), k)
                return q
            if c == NCC[cc]:
                if E is None:
                    E = Blk(self.nid)
                    self.nid += 1
                    E.succ, E.pred, E.term, E.next = [q.id], [h.id], "fall", q.id
                    self.B[E.id] = E
                    self.order.insert(self.order.index(q.id), E.id)
                    h.S[-1].x = E.id
                    h.succ[0] = E.id
                    M.term = "jmp"
                    q.pred = [M.id, E.id]
                    self.fork = (q, h, M, E, cc)
                self.S = E.S
                self.wr(o[0].reg, n, self.val(o[1], k), k)
                return q
        s = self.val(o[1], k)
        if o[1].k == "m" and s.op == "m":                     # the load stands in front of the branch
            self.wr(("t", k), n, s, k)
            s = self.rd(("t", k), n)
        M, J = Blk(self.nid), Blk(self.nid + 1)
        self.nid += 2
        J.succ, J.term, J.next = q.succ, q.term, q.next
        q.S.append(St("br", None, self.cond(NCC[c]), k, J.id))
        q.succ, q.term, q.next = [J.id, M.id], "jcc", M.id
        M.succ, M.pred, M.term, M.next = [J.id], [q.id], "fall", J.id
        J.pred = [q.id, M.id]
        for b in (M, J):
            self.B[b.id] = b
            self.order.append(b.id)
        self.S = M.S
        self.wr(o[0].reg, n, s, k)
        self.fork = (J, q, M, None, c)
        return J

    def update(self, k):
        """(register, constant) when instruction k adds a constant to a pointer and nothing reads its flags"""
        x = self.ins[k]
        o = x.ops
        if x.lock or not o or o[0].k != "r" or o[0].w != 64 or o[0].reg == "rsp" or o[0].reg in self.fr[k]:
            return None
        r = o[0].reg
        if x.mn == "lea":
            return (r, o[1].disp) if o[1].base == r and not o[1].index and o[1].disp else None
        c = o[1].val if x.mn in ("add", "sub") and o[1].k == "i" else 1 if x.mn in ("inc", "dec") else 0
        if not c or self.readers(k):
            return None
        return r, -c if x.mn in ("sub", "dec") else c

    def based(self, k, r):
        """displacements of the memory accesses of instruction k with base r; None when k must stay on its side"""
        x = self.ins[k]
        if x.rep or x.lock or x.mn in ("call", "ret") or x.mn[0] == "j" or r in self.written(x) or \
                x.mn in ("mul", "div", "idiv", "imul", "cdq", "cqo", "cdqe", "cwde") and r in ("rax", "rdx"):
            return None
        out = []
        for o in x.ops:
            if o.k == "r" and o.reg == r or o.k == "m" and (o.index == r or x.mn == "lea" and o.base == r):
                return None
            if o.k == "m" and o.base == r:
                out.append(o.disp + self.bias.get((k, r), 0))
        return out

    def moved(self, K):
        """instructions of a block in the order before the scheduler took memory accesses across a change of their
        base register: the displacement was corrected by the constant (SchmdDepIsBreakable, SchmdBreakDep), so an
        access that lies outside the element on this side and inside it on the other side comes from there"""
        if self.opts.get("dep") == "0":
            return K
        seen = set()
        p = 0
        while p < len(K):
            u = None if K[p] in seen else self.update(K[p])
            if u is None:
                p += 1
                continue
            r, c = u
            seen.add(K[p])

            def ok(d):
                return 0 <= d < abs(c)
            for way in (-1, 1):
                at, j = None, p + way
                while 0 <= j < len(K):
                    D = self.based(K[j], r)
                    if D is None or any(ok(d) for d in D):
                        break
                    if D and all(ok(d + way * c) for d in D):
                        at = j
                    j += way
                if at is not None:
                    for j in range(min(at, p + way), max(at, p + way) + 1):
                        if self.based(K[j], r):
                            self.bias[(K[j], r)] = self.bias.get((K[j], r), 0) + way * c
                    K.insert(at, K.pop(p))
                    self.deps += 1
                    break
            else:
                p += 1
        return K

    def step(self, x, k, b):
        mn, o = x.mn, x.ops
        if x.lock or mn in ("xadd", "cmpxchg") or mn == "xchg" and o[0].k == "m":
            return self.locked(x, k)
        if x.rep:
            return self.filled(x, k)
        f = getattr(self, "i_" + mn, None) or self.TABLE.get(mn)
        if f is None:
            c = self.cc(x)
            if c is None:
                if self.vecop(x, k):
                    return
                raise Unsupported(mn)
            if mn[0] == "j":
                self.S.append(St("br", None, self.cond(c), k, b.succ[0]))
            elif mn.startswith("set"):
                self.put(o[0], 1, N("bool", [self.cond(c)], (2, 1)), k)
            elif mn == "cmovo" and o[0].w == 64:              # -1 when the product does not fit
                self.wr(o[0].reg, 8, self.rd("sat", 8), k)
            else:
                n = o[0].w // 8
                self.wr(o[0].reg, n, N("sel", [self.cond(c), self.val(o[1], k), self.rd(o[0].reg, n)], (0, n)), k)
            return
        f(self, x, k) if not hasattr(f, "__self__") else f(x, k)

    # integer
    def i_nop(self, x, k):
        pass

    i_int3 = i_ud2 = i_nop

    def i_mov(self, x, k):
        d, s = x.ops
        if d.k == "r" and d.reg == "rsp":
            return
        n = d.w // 8
        if d.k == "r" and self.isframe(d, k + 1) and s.k == "r":
            return self.wr(d.reg, n, N("sa", (), (1, 8), self.fn.rsp[k] if s.reg == "rsp" else self.fr[k][s.reg]), k)
        if d.k == "m" and n == 2 and self.inreg(s, k):
            self.u2c.add(k)
        self.put(d, n, self.val(s, k, (0, n)), k)

    i_movabs = i_mov

    def isframe(self, o, k):
        return k in self.fr and self.blk.get(k) == self.blk.get(k - 1) and o.reg in self.fr[k]

    def i_movzx(self, x, k):
        d, s = x.ops
        n = d.w // 8
        self.wr(d.reg, n, cv((2, n), self.val(s, k, (2, s.w // 8))), k)

    def i_movsx(self, x, k):
        d, s = x.ops
        n = d.w // 8
        self.wr(d.reg, n, cv((1, n), self.val(s, k, (1, s.w // 8))), k)

    i_movsxd = i_movsx

    def i_cdqe(self, x, k):
        self.wr("rax", 8, cv((1, 8), self.rd("rax", 4, 1)), k)

    def i_cwde(self, x, k):
        self.wr("rax", 4, cv((1, 4), self.rd("rax", 2, 1)), k)

    def i_cdq(self, x, k):
        self.wr("rdx", 4, B(SHR, self.rd("rax", 4, 1), C(31, 4), 4, 1), k)

    def i_cqo(self, x, k):
        self.wr("rdx", 8, B(SHR, self.rd("rax", 8, 1), C(63, 4), 8, 1), k)

    def i_lea(self, x, k):
        d, s = x.ops
        n = d.w // 8
        if d.reg == "rsp":
            return
        off = self.soff(s, k)
        if s.base == "rip":
            t = s.target
            return self.wr(d.reg, 8, N("fn" if self.iscode(t) else "ga", (), (1, 8), t), k)
        if off is not None and not s.index:
            return self.wr(d.reg, 8, N("sa", (), (1, 8), off), k)
        m = self.mem(s, (1, 8), k)
        if n == 8:
            return self.wr(d.reg, 8, address(N("ea", m.a, (0, 8), m.x)), k)
        t = None                                              # a 32-bit sum
        for p, sh in ((m.a[0], 0), (m.a[1], m.x[0])):
            if p is not None:
                p = N("r", (), (0, n), p.x)
                p = B(SHL, p, C(sh, 4), n) if sh else p
                t = p if t is None else B(ADD, t, p, n)
        if m.x[1]:
            t = B(ADD, t, C(m.x[1], n), n)
        self.wr(d.reg, n, t, k)

    def iscode(self, va):
        im = self.fn.im
        return any(x[0] == ".text" and x[1] <= va - im.base < x[1] + x[2] for x in im.secs)

    def arith(self, x, k, op, b=None):
        d = x.ops[0]
        n = d.w // 8
        if d.k == "r" and d.reg == "rsp":
            return
        if op in (XOR, SUB) and b is None and x.ops[1].k == "r" and d.k == "r" and d.reg == x.ops[1].reg:
            return self.wr(d.reg, n, C(0, n), k)
        if d.k == "r" and d.reg in self.fr[k] and self.isframe(d, k + 1) and op in (ADD, SUB):
            return self.wr(d.reg, n, N("sa", (), (1, 8), self.fr[k + 1][d.reg]), k)
        a, b = self.val(d, k), b or self.val(x.ops[1], k, (0, n))
        if op == OR and b.op == "c" and b.x == -1 and d.k == "r":
            return self.wr(d.reg, n, C(-1, n), k)
        need = self.readers(k)
        full = need - {"e", "ne", "s", "ns"}
        if full and op in (ADD, SUB):
            if op == ADD and (b.op != "c" or full & {"b", "ae", "a", "be"}):
                raise Unsupported("carry of an addition")
            self.flags("cmp", [a.copy(), b.copy() if op == SUB else C(-b.x, n)], (0, n), k)
            need = set()
        e = B(op, a, b, n, 2 if op == ADD and b.op == "c" and n == 4 and b.x < -0x8000000 or n == 2 and
              len(x.ops) > 1 and self.inreg(x.ops[1], k) else 0)
        if need and d.k == "m":
            self.wr(("t", k), n, e, k)
            e = self.rd(("t", k), n)
            self.put(d, n, e, k)
            return self.flags("res", [self.rd(("t", k), n)], (0, n), k)
        self.put(d, n, e, k)
        if need:
            self.flags("res", [self.rd(d.reg, n)], (0, n), k)

    def inreg(self, o, k):
        """a 2-byte constant in a register (a 2-byte immediate is never written) with the upper half clear and bit 15 set:
        the constant of an unsigned operation; a signed one has the upper half set, or is a short immediate"""
        if o.k != "r":
            return False
        b = next(b for b in self.fn.blocks if b.start <= k < b.end)
        for j in range(k - 1, b.start - 1, -1):
            if o.reg in self.written(self.ins[j]):
                y = self.ins[j]
                return y.mn == "mov" and y.ops[1].k == "i" and y.ops[0].w == 32 and 0x8000 <= y.ops[1].val & 0xffffffff <= 0xffff
        return False

    def i_add(self, x, k):
        self.arith(x, k, ADD)

    def i_sub(self, x, k):
        self.arith(x, k, SUB)

    def i_and(self, x, k):
        self.arith(x, k, AND)

    def i_or(self, x, k):
        self.arith(x, k, OR)

    def i_xor(self, x, k):
        self.arith(x, k, XOR)

    def i_inc(self, x, k):
        self.arith(x, k, ADD, C(1, x.ops[0].w // 8))

    def i_dec(self, x, k):
        self.arith(x, k, SUB, C(1, x.ops[0].w // 8))

    def shift(self, x, k, op, cls):
        d = x.ops[0]
        n = d.w // 8
        c = x.ops[1] if len(x.ops) > 1 else None
        b = C(1, 4) if c is None else C(c.val, 4) if c.k == "i" else self.rd(c.reg, -4)      # the count: cl of an int
        need = self.readers(k)
        self.put(d, n, B(op, self.val(d, k, (cls, n)), b, n, cls), k)
        if need:
            if d.k != "r":
                raise Unsupported("flags of a shift in memory")
            self.flags("res", [self.rd(d.reg, n)], (0, n), k)

    def i_shl(self, x, k):
        self.shift(x, k, SHL, 0)

    i_sal = i_shl

    def i_shr(self, x, k):
        self.shift(x, k, SHR, 2)

    def i_sar(self, x, k):
        self.shift(x, k, SHR, 1)

    def i_neg(self, x, k):
        d = x.ops[0]
        n = d.w // 8
        need = self.readers(k)
        if "b" in need:                                       # neg x / sbb y,y: carry = x != 0
            self.flags("cmp", [C(0, n), self.val(d, k)], (2, n), k)
        self.put(d, n, N("u", [self.val(d, k)], (0, n), NEG), k)
        if need - {"b"}:
            self.flags("res", [self.rd(d.reg, n)], (0, n), k)

    def i_not(self, x, k):
        d = x.ops[0]
        self.put(d, d.w // 8, N("u", [self.val(d, k)], (0, d.w // 8), NOT), k)

    def i_imul(self, x, k):
        o = x.ops
        n = o[0].w // 8
        if len(o) == 1:
            return self.wide(x, k, 1)
        a, b = (self.val(o[0], k), self.val(o[1], k)) if len(o) == 2 else (self.val(o[1], k), C(o[2].val, n))
        self.wr(o[0].reg, n, B(MUL, a, b, n), k)

    def filled(self, x, k):
        """rep stos / rep movs"""
        mn = x.mn.split()[-1]
        n = {"b": 1, "w": 2, "d": 4, "q": 8}.get(mn[-1])
        if mn[:-1] not in ("stos", "movs") or not n:
            raise Unsupported(x.mn)
        d, c = self.rd("rdi", 8), self.rd("rcx", 8)
        v = self.rd("rax", n) if mn[0] == "s" else self.rd("rsi", 8)
        self.S.append(St("eff", None, N("in", [d, v, c], (8, 0), "__" + mn), k))
        self.wr("rcx", 8, C(0, 8), k)

    def i_rdtsc(self, x, k):
        self.wr("rax", 8, N("in", [], (2, 8), "__rdtsc"), k)
        self.wr("rdx", 8, B(SHR, self.rd("rax", 8, 2), C(32, 4), 8, 2), k)

    def i_rol(self, x, k):
        o, n = x.ops[0], x.ops[0].w // 8
        if n < 4 or len(x.ops) < 2:
            raise Unsupported(x.mn)
        c = C(x.ops[1].val, 4) if x.ops[1].k == "i" else self.rd("rcx", 1)
        e = N("in", [self.val(o, k, (2, n)), c if c.op == "c" else cv((1, 4), c)], (2, n), "_rot" + x.mn[2] + ("64" if n == 8 else ""))
        self.put(o, n, e, k)

    i_ror = i_rol

    def i_maxss(self, x, k):
        self.wr(x.ops[0].reg, 4, N("in", [self.rd(x.ops[0].reg, 4, 5), self.xval(x.ops[1], k, 4)], (5, 4), x.mn), k)

    i_minss = i_maxss

    def i_movmskps(self, x, k):
        """behind unpcklps x, x: the sign of one float (floor, ceil)"""
        q = x.ops[1].reg
        for j in range(k - 1, self.B0[self.blk[k]].start - 1, -1):
            y = self.ins[j]
            if y.ops and y.ops[0].k == "r" and y.ops[0].reg == q:
                if y.mn in ("unpcklps", "unpcklpd") and y.ops[1].k == "r" and y.ops[1].reg == q:
                    n = 4 if y.mn[-1] == "s" else 8
                    return self.wr(x.ops[0].reg, 4, N("in", [self.rd(q, n, 5)], (1, 4), "sign"), k)
                break
        if not self.vecop(x, k):
            raise Unsupported(x.mn)

    i_movmskpd = i_movmskps

    def rounds(self):
        """floor and ceil written out by the compiler: i = (int)x; if (i != 0x80000000 && (float)i != x)
        x = (float)(i - (x < 0)), ceil: i + !(x < 0)"""
        def sign(e, w):
            return e.op == "b" and e.x == AND and e.a[1].op == "c" and e.a[1].x == 1 and e.a[0].op == "in" and \
                e.a[0].x == "sign" and e.a[0].a[0].op == "r" and e.a[0].a[0].x == w

        def bare(e):
            while e.op in ("bits", "unbits") or e.op == "cv" and e.T[0] != 5 and e.a[0].T[0] != 5 and e.T[1] >= e.a[0].T[1]:
                e = e.a[0]
            return e

        for c in list(self.order):
            b = self.B.get(c)
            if b is None or not b.S or len(b.pred) != 1:
                continue
            s = b.S[-1]
            if s.kind != "def" or s.e.op != "cv" or s.e.T[0] != 5 or bare(s.e.a[0]).op != "b" or len(b.S) != 1:
                continue
            w, e = s.d, bare(s.e.a[0])
            i, q = bare(e.a[0]), bare(e.a[1])
            if e.x == SUB and sign(q, w):
                nm = "floor"
            elif e.x == ADD and q.op == "b" and q.x == XOR and q.a[1].op == "c" and q.a[1].x == 1 and sign(bare(q.a[0]), w):
                nm = "ceil"
            else:
                continue
            p1 = self.B[b.pred[0]]
            if i.op != "r" or len(p1.pred) != 1 or len(p1.S) != 1 or len(p1.succ) != 2:
                continue
            p0 = self.B[p1.pred[0]]
            J = [x for x in p1.succ if x != c]
            if len(p0.succ) != 2 or J != [x for x in p0.succ if x != p1.id] or b.succ != J:
                continue
            D = [t for t in p0.S if t.kind == "def" and t.d == i.x]
            if len(D) != 1 or D[0].e.op != "cv" or D[0].e.a[0].op != "r" or D[0].e.a[0].x != w or p0.S[-1].kind != "br":
                continue
            n = s.e.T[1]
            D[0].d, D[0].e = w, N("in", [D[0].e.a[0]], (5, n), nm + ("f" if n == 4 else ""))
            p0.S.pop()
            p0.succ, p0.term, p0.next = J, "jmp", J[0]
            j = self.B[J[0]]
            j.pred = [x for x in j.pred if x not in (c, p1.id)]
            for x in (c, p1.id):
                self.order.remove(x)
                del self.B[x]

    def i_mul(self, x, k):
        self.wide(x, k, 2)

    def wide(self, x, k, cls):
        """one-operand multiplication: low half and high half"""
        n = x.ops[0].w // 8
        a, b = self.rd("rax", n, cls), self.val(x.ops[0], k, (cls, n))
        if n < 4:
            return self.wr("rax", n, B(MUL, a, b, n), k)
        if cls == 2 and n == 8:                               # size of new T[n]
            self.wr("sat", 8, N("in", [a.copy(), b.copy(), C(0x52e, 4)], (2, 8), "sat"), k)
        self.wr(("t", k), n, N("in", [a.copy(), b.copy()], (cls, n), "mulhi"), k)
        self.wr("rax", n, B(MUL, a, b, n), k)
        self.wr("rdx", n, self.rd(("t", k), n, cls), k)

    def division(self, x, k, cls):
        n = x.ops[0].w // 8
        if n < 4:
            raise Unsupported(x.mn + " byte")
        a, b = self.rd("rax", n, cls), self.val(x.ops[0], k, (cls, n))
        self.wr(("t", k), n, B(DIV, a, b, n, cls), k)
        self.wr("rdx", n, B(REM, a.copy(), b.copy(), n, cls), k)
        self.wr("rax", n, self.rd(("t", k), n, cls), k)

    def i_idiv(self, x, k):
        self.division(x, k, 1)

    def i_div(self, x, k):
        self.division(x, k, 2)

    def i_cmp(self, x, k):
        n = max(x.ops[0].w, 8) // 8
        if n == 2 and x.ops[1].k == "i" and not -128 <= x.ops[1].val <= 127 and self.on("imm16"):
            # a constant of a 2-byte compare is loaded into a register first (SmdWidenImmediate 10146a90); one that stands in the
            # instruction was the constant of a 4-byte compare, made narrow by SzoResizeCmp 10142bc0: (x & 65535) == K
            import copy
            o = copy.copy(x.ops[0])
            o.w = 32
            return self.flags("cmp", [B(AND, self.val(o, k), C(65535, 4), 4), C(x.ops[1].val & 65535, 4)], (0, 4), k)
        u = n == 2 and self.on("word") and self.inreg(x.ops[1], k)    # SmdWidenImmediate: the constant of an unsigned compare
        self.flags("cmp", [self.val(x.ops[0], k), self.val(x.ops[1], k, (0, n))], (2 if u else 0, n), k)

    def i_test(self, x, k):
        a, b = x.ops
        n = a.w // 8
        if a.k == b.k == "r" and a.reg == b.reg:
            return self.flags("res", [self.val(a, k)], (0, n), k)
        self.flags("res", [B(AND, self.val(a, k), self.val(b, k, (0, n)), n)], (0, n), k)

    def i_bt(self, x, k):
        a, b = x.ops
        n = a.w // 8
        if a.k != "r":
            raise Unsupported("bt in memory")
        if b.k == "i":
            v = 1 << (b.val & (8 * n - 1))
            c = 2 if n == 4 and v >> 31 else 0
            return self.flags("bt", [B(AND, self.val(a, k, (c, n)), N("c", (), (c, n), sx(v, n)), n, c)], (c, n), k)
        self.flags("bt", [B(AND, B(SHR, self.val(a, k, (2, n)), self.rd(b.reg, -4), n, 2), C(1, n), n)], (0, n), k)

    def bits(self, x, k, op):
        d, s = x.ops
        n = d.w // 8
        if s.k != "i" or self.readers(k):
            raise Unsupported(x.mn)
        v = 1 << (s.val & (8 * n - 1))
        # bit 31: the constant of a signed operation fits an immediate (or / test r, 0x80000000), the one of an unsigned
        # operation is 0x0000000080000000 and does not, which leaves the single-bit instruction
        c = 2 if n == 4 and v >> 31 and op != AND else 0
        self.put(d, n, B(op, self.val(d, k, (c, n)), N("c", (), (c, n), sx(v if op != AND else ~v, n)), n, c), k)

    def i_bts(self, x, k):
        self.bits(x, k, OR)

    def i_btr(self, x, k):
        self.bits(x, k, AND)

    def i_btc(self, x, k):
        self.bits(x, k, XOR)

    def i_sbb(self, x, k):
        d, s = x.ops
        n = d.w // 8
        if d.k != "r" or s.k != "r" or d.reg != s.reg:
            raise Unsupported("sbb")
        self.wr(d.reg, n, N("sel", [self.cond("b"), C(-1, n), C(0, n)], (0, n)), k)

    def i_push(self, x, k):
        o = x.ops[0]
        self.wr(("s", self.fn.rsp[k] - 8), 8, self.rd(o.reg, 8) if o.k == "r" else self.val(o, k, (0, 8)), k)

    def i_pop(self, x, k):
        r = self.fn.rsp.get(k)
        if r is not None:
            self.wr(x.ops[0].reg, 8, self.rd(("s", r), 8), k)

    def i_xchg(self, x, k):
        a, b = x.ops
        if a.reg == b.reg:
            return
        raise Unsupported("xchg")

    def locked(self, x, k):
        mn, o = x.mn, x.ops
        n = o[0].w // 8
        p = self.addrof(o[0], k)
        suf = {4: "", 8: "64", 2: "16", 1: "8"}[n]
        need = self.readers(k)

        def op(nm, *a):
            return N("in", [p] + list(a), (1, n), "_Interlocked" + nm + suf)
        if mn in ("xadd", "xchg") and o[1].k == "r":
            if need and mn == "xadd":
                raise Unsupported("flags of lock xadd")
            return self.wr(o[1].reg, n, op("ExchangeAdd" if mn == "xadd" else "Exchange", self.rd(o[1].reg, n)), k)
        if mn == "cmpxchg":
            self.wr(("t", k), n, self.rd("rax", n), k)
            self.wr("rax", n, op("CompareExchange", self.rd(o[1].reg, n), self.rd(("t", k), n)), k)
            if need:
                self.flags("cmp", [self.rd("rax", n), self.rd(("t", k), n)], (0, n), k)
            return
        if mn in ("inc", "dec"):
            e = op("Increment" if mn == "inc" else "Decrement")
            if not need:
                return self.S.append(St("eff", None, e, k))
            self.wr(("t", k), n, e, k)
            return self.flags("res", [self.rd(("t", k), n)], (0, n), k)
        nm = {"add": "ExchangeAdd", "or": "Or", "and": "And", "xor": "Xor"}.get(mn)
        if nm is None or need:
            raise Unsupported("lock " + mn)
        self.S.append(St("eff", None, op(nm, self.val(o[1], k, (0, n))), k))

    def hint(self, x, k, nm, *a):
        p = [self.addrof(x.ops[0], k)] if x.ops else []
        self.S.append(St("eff", None, N("in", p + list(a), (8, 0), nm), k))

    def i_mfence(self, x, k):
        self.hint(x, k, "_mm_mfence")

    def i_pause(self, x, k):
        self.hint(x, k, "_mm_pause")

    def i_prefetchnta(self, x, k):
        self.hint(x, k, "_mm_prefetch", C(0, 4))

    def i_prefetcht0(self, x, k):
        self.hint(x, k, "_mm_prefetch", C(1, 4))

    def i_prefetcht1(self, x, k):
        self.hint(x, k, "_mm_prefetch", C(2, 4))

    def i_prefetcht2(self, x, k):
        self.hint(x, k, "_mm_prefetch", C(3, 4))

    def i_prefetchw(self, x, k):
        self.hint(x, k, "_m_prefetchw")

    # control
    def i_jmp(self, x, k):
        t = self.B0[self.blk[k]].term
        if t == "jmp":
            return
        if t == "switch":
            f = self.fn.switches[k]
            T = [self.blk[j] for j in f["targets"]]
            d = None if f["default"] is None else self.blk[f["default"]]
            self.S.append(St("sw", None, self.rd(f["reg"], 4), k, (T, d)))
            return
        self.i_call(x, k, tail=True)

    def given(self, k):
        """cells of the outgoing area that are written on every way to the call k, behind the last call before it"""
        out, r = [], self.fn.rsp.get(k)
        if r is None:
            return out
        while True:
            off = r + 0x20 + 8 * len(out)
            if off >= 0 or off not in self.slots:
                return out
            todo, seen = [(self.blk[k], k - 1)], set()
            while todo:
                bi, j = todo.pop()
                b = self.B0[bi]
                while j >= b.start:
                    x = self.ins[j]
                    if x.mn == "call":
                        return out
                    if x.ops and x.ops[0].k == "m" and x.mn.startswith("mov") and self.soff(x.ops[0], j) == off:
                        if j in self.flagged and self.opts.get("hid") == "1":
                            return out
                        self.taken.add(j)
                        break
                    j -= 1
                else:
                    if not b.pred:
                        return out
                    for q in b.pred:
                        if q not in seen:
                            seen.add(q)
                            todo.append((q, self.B0[q].end - 1))
            out.append(self.rd(("s", off), max(self.acc[off])))

    def i_call(self, x, k, tail=False):
        o = x.ops[0]
        if k not in self.args:
            raise Unsupported("call without a record")
        t = o.val & (1 << 64) - 1 if o.k == "i" else None
        a = [] if t is not None else [self.val(o, k, (1, 8))]
        L = self.args[k]
        a += [self.rd(loc, ty[1], ty[0]) for loc, ty in L]
        m = [self.rd(ARG_G[i], 8) for i in range(len(L), 4)] if k in self.loose else []
        if k in self.loose and len(L) <= 4 and not tail:
            m += self.given(k)
        c = N("call", a + m, (0, 8), {"t": t, "k": k, "ts": [ty for _l, ty in L], "more": len(m)})
        tg = self.tagged(k, L)
        if tg:
            c.x["tags"] = tg
        if (self.sigs.get(k) or {}).get("var"):
            c.x["var"] = len(self.sigs[k]["args"])
        for i, (loc, ty) in enumerate(L[:4] if "var" not in c.x else ()):    # `movq r9, xmm3`: an argument behind the `...`
            if loc in ("xmm%d" % i, ARG_G[i]) and self.twice_(k, i):
                c.x["var"] = i
                break
        s = self.wr("rax", 8, c, k)
        s.alt = Def("xmm0", 16, s)
        if tail:
            self.i_ret(x, k)

    def twice_(self, k, i):
        """a double argument in xmm<i> is passed in the integer register of its place too: the callee takes `...`"""
        while k > 0:
            k -= 1
            y = self.ins[k]
            if y.mn == "call" or y.mn[0] == "j" or y.mn == "ret":
                return False
            if y.ops and y.ops[0].k == "r" and y.ops[0].reg == ARG_G[i]:
                return y.mn == "movq" and y.ops[1].k == "r" and y.ops[1].reg == "xmm%d" % i
        return False

    def i_ret(self, x, k):
        r = self.ret
        e = None if r is None else self.rd("xmm0", r[1], r[0]) if r[0] in (5, 12) else self.rd("rax", r[1], r[0])
        if self.dec.own_ret == ("?",) and (r is None or r[0] not in (5, 12)):
            e = N("pair", [e or self.rd("rax", 8), self.rd("xmm0", 4, 5)], (0, 0), r is not None)
        self.S.append(St("ret", None, e, k))

    # scalar floating point
    def xval(self, o, k, n):
        return self.rd(o.reg, n, 5) if o.k == "r" else self.fload(o, k, n)

    def fload(self, o, k, n):
        """a float operand in memory; from read-only data it is a literal"""
        if o.base == "rip" and self.dec.sem.in_rdata(o.target):
            raw = self.fn.im.read(o.target, n)
            v = struct.unpack("<f" if n == 4 else "<d", raw)[0]
            if v == v and abs(v) != float("inf"):
                return N("f", (), (5, n), v)
        return self.mem(o, (5, n), k)

    def fmove(self, x, k, n):
        d, s = x.ops
        if d.k == "r":
            self.wr(d.reg, n, self.xval(s, k, n), k)
        else:
            self.put(d, n, self.rd(s.reg, n, 5), k, (5, n))

    def i_movss(self, x, k):
        self.fmove(x, k, 4)

    def i_movsd(self, x, k):
        self.fmove(x, k, 8)

    def i_movaps(self, x, k):
        d, s = x.ops
        c = 14 if x.mn[3] == "d" else 13 if x.mn[-1] == "d" else 12
        T = Any((c, 16)) if "u" in (x.mn[3], x.mn[-1]) else (c, 16)
        if d.k == s.k == "r":
            return self.wr(d.reg, 16, self.rd(s.reg, 16), k)
        if d.k == "r":
            return self.wr(d.reg, 16, self.mem(s, T, k), k)
        self.put(d, 16, self.rd(s.reg, 16), k, T)

    i_movups = i_movapd = i_movupd = i_movdqa = i_movdqu = i_movaps

    def fbin(self, x, k, op, n):
        d, s = x.ops
        self.wr(d.reg, n, B(op, self.rd(d.reg, n, 5), self.xval(s, k, n), n, 5), k)

    def fcmp(self, x, k, n):
        a, b = x.ops
        self.flags("f", [self.rd(a.reg, n, 5), self.xval(b, k, n)], (5, n), k)

    def i_xorps(self, x, k):
        d, s = x.ops
        if s.k == "r" and s.reg == d.reg:
            return self.wr(d.reg, 16, N("f", (), (5, 0), 0.0), k)
        self.wr(d.reg, 16, N("in", [self.rd(d.reg, 16), self.mask(s, k)], (12, 16), "xorps"), k)

    i_xorpd = i_pxor = i_xorps

    def mask(self, o, k):
        if o.k == "r":
            return self.rd(o.reg, 16)
        return self.mem(o, (12, 16), k)

    def vecop(self, x, k):
        """a packed instruction is one _mm_* intrinsic (rcvec asked the compiler which)"""
        O = x.ops
        imm = bool(O) and O[-1].k == "i"
        for d in vecops().get(x.mn, ()):
            if bool(d["imm"]) != imm or d["ret"] != "void" and d["ret"] not in VT:
                continue
            a = []
            for q, (t, j) in enumerate(zip(d["args"], d["order"])):
                if j is None or j >= len(O):
                    break
                o = O[j]
                if q in d["imm"]:
                    a.append(C(o.val & 255, 4))
                elif t.endswith("*"):
                    if o.k != "m":
                        break
                    a.append(self.addrof(o, k))
                elif t not in VT:
                    break
                elif VT[t][1] == 16:
                    a.append(self.rd(o.reg, 16, VT[t][0]) if o.k == "r" else self.mem(o, VT[t], k))
                elif o.k == "m" and o.w // 8 < 4:
                    a.append(cv(VT[t], self.mem(o, (2, o.w // 8), k)))
                else:
                    a.append(self.val(o, k, VT[t]))
            else:
                if d["ret"] == "void":
                    self.S.append(St("eff", None, N("in", a, (8, 0), d["name"]), k))
                else:
                    T = VT[d["ret"]]
                    self.wr(O[0].reg, T[1], N("in", a, T, d["name"]), k)
                return True
        return False

    def i_andps(self, x, k):
        d, s = x.ops
        self.wr(d.reg, 16, N("in", [self.rd(d.reg, 16), self.mask(s, k)], (12, 16), "andps"), k)

    i_andpd = i_andps

    def i_sqrtps(self, x, k):
        d, s = x.ops
        self.wr(d.reg, 16, N("in", [self.mask(s, k)], (12, 16), "sqrtps"), k)

    def bitops(self):
        """packed logic on one float: the sign flipped or cleared; packed square root of one float"""
        def defs(n, seen):
            if n.op != "r":
                return [n]
            out = []
            for d in n.d or []:
                if d.id in seen:
                    continue
                seen.add(d.id)
                if d.st is None:
                    out.append(N("f", (), self.params[d.entry][1] or (12, 16)) if d.entry != -1 else N("?"))
                elif d.st.e.op == "r" and d.st.e.T[1] == 16:
                    out += defs(d.st.e, seen)
                else:
                    out.append(d.st.e if d.st.d is d else N("f", (), (5, 0)))
            return out

        def width(b, neg):
            n = 0
            for e in b:
                if e.op == "f" and e.T[1] in (4, 8) and neg and e.x == 0 and str(e.x)[0] == "-":
                    m = e.T[1]
                elif e.op == "m" and e.x[2] and self.dec.sem.in_rdata(e.x[2]):
                    f, d = (0x80000000, 1 << 63) if neg else (0x7fffffff, (1 << 63) - 1)
                    v = self.fn.im.read(e.x[2], 16)
                    m = 4 if v == struct.pack("<4I", *[f] * 4) else 8 if v == struct.pack("<2Q", d, d) else 0
                else:
                    m = 0
                if not m or n and m != n:
                    return 0
                n = m
            return n

        for i in self.order:
            for s in self.B[i].S:
                e = s.e
                if s.kind != "def" or e.op != "in" or e.x not in ("xorps", "andps", "sqrtps"):
                    continue
                D = defs(e.a[0], set())
                packed = any(x.T[0] in VCL and x.op != "call" for x in D)
                if e.x == "sqrtps":
                    t = {x.T[1] for x in D if x.T[0] == 5 and x.T[1]}
                    if packed or t != {4}:
                        e.x = "_mm_sqrt_ps"
                    else:
                        e.a[0].T, e.T, e.x, s.d.size = (5, 4), (5, 4), "sqrtf", 4
                    continue
                n = 0 if packed else width(defs(e.a[1], set()), e.x == "xorps")
                if not n:
                    e.x = "_mm_xor_ps" if e.x == "xorps" else "_mm_and_ps"
                    continue
                r = e.a[0]
                r.T, s.d.size = (5, n), n
                if e.x == "xorps":
                    s.e = N("u", [r], (5, n), NEG)
                else:
                    x = r if n == 8 else N("cv", [r], (5, 8))
                    x = N("in", [x], (5, 8), "fabs")
                    s.e = x if n == 8 else N("cv", [x], (5, 4))

    def i_sqrtss(self, x, k):
        self.wr(x.ops[0].reg, 4, N("in", [self.xval(x.ops[1], k, 4)], (5, 4), "sqrtf"), k)

    def i_sqrtsd(self, x, k):
        self.wr(x.ops[0].reg, 8, N("in", [self.xval(x.ops[1], k, 8)], (5, 8), "sqrt"), k)

    def i_cvtsi2ss(self, x, k, n=4):
        d, s = x.ops
        self.wr(d.reg, n, N("cv", [self.val(s, k, (1, s.w // 8))], (5, n), "signed" if s.w == 32 else None), k)

    def i_cvtsi2sd(self, x, k):
        self.i_cvtsi2ss(x, k, 8)

    def i_cvttss2si(self, x, k, n=4):
        d, s = x.ops
        self.wr(d.reg, d.w // 8, cv((1, d.w // 8), self.xval(s, k, n)), k)

    def i_cvttsd2si(self, x, k):
        self.i_cvttss2si(x, k, 8)

    def i_cvtss2sd(self, x, k):
        d, s = x.ops
        self.wr(d.reg, 8, cv((5, 8), self.xval(s, k, 4)), k)

    i_cvtps2pd = i_cvtss2sd

    def i_cvtsd2ss(self, x, k):
        d, s = x.ops
        self.wr(d.reg, 4, cv((5, 4), self.xval(s, k, 8)), k)

    i_cvtpd2ps = i_cvtsd2ss

    def i_movd(self, x, k):
        d, s = x.ops
        n = (s if d.k == "r" and d.reg.startswith("xmm") else d).w // 8
        n = 8 if x.rexw else 4 if n == 16 else n
        if d.k == "r" and d.reg.startswith("xmm"):
            return self.wr(d.reg, n, N("bits", [self.val(s, k, (0, n))], (0, n)), k)
        self.put(d, n, N("bits", [self.rd(s.reg, n)], (0, n)), k)

    i_movq = i_movd

    def i_cvtdq2ps(self, x, k, n=4):
        d, s = x.ops
        self.wr(d.reg, n, N("cv", [N("unbits", [self.rd(s.reg, 4)], (1, 4))], (5, n), "signed"), k)

    def i_cvtdq2pd(self, x, k):
        self.i_cvtdq2ps(x, k, 8)

    def i_unpcklps(self, x, k):
        d, s = x.ops
        if d.k == s.k == "r" and d.reg == s.reg:              # float -> double: the pair is made for cvtps2pd
            return
        if not self.vecop(x, k):
            raise Unsupported(x.mn)

    i_unpcklpd = i_unpcklps

    TABLE = {}
    for _m, _o in (("add", ADD), ("sub", SUB), ("mul", MUL), ("div", DIV)):
        for _s, _z in (("ss", 4), ("sd", 8)):
            TABLE[_m + _s] = (lambda self, x, k, _o=_o, _z=_z: self.fbin(x, k, _o, _z))
    for _m in ("comis", "ucomis"):
        for _s, _z in (("s", 4), ("d", 8)):
            TABLE[_m + _s] = (lambda self, x, k, _z=_z: self.fcmp(x, k, _z))

    # ---- webs
    def edges(self, mode):
        """On the way out of a test where r == C holds, the compiler takes r for the constant C (assertions of
        GoptFindCopyValue), and `x = C;` there leaves no instruction when x gets the same register.  Inverse: where the
        assignment separates the tested value from the values read behind the join, it is written out.
        mode: "" only where a reader takes fewer bytes than the tested value has, "all" everywhere, "0" never"""
        self.edged = 0
        if mode == "0":
            return
        cand, more = {}, 0
        for i in self.order:                                  # block -> (register, bytes tested, constant, way out)
            b = self.B[i]
            t = b.S[-1] if b.S else None
            if t is None or t.kind != "br" or t.e.op != "cc" or t.e.x not in ("e", "ne") or t.x == b.next or len(set(b.succ)) != 2:
                continue
            f = next((k for k in range(len(b.S) - 2, -1, -1) if b.S[k].kind == "def" and b.S[k].d.loc == "fl"), None)
            if f is None or b.S[f].e.op != "fl" or b.S[f].e.x not in ("res", "cmp"):
                continue
            a = b.S[f].e.a
            if a[0].op != "r" or not isinstance(a[0].x, str) or len(a) > 1 and a[1].op != "c" or \
                    any(q.kind == "def" and (q.d.loc == a[0].x or q.e.op == "call") for q in b.S[f:]):
                continue
            out = t.x if t.e.x == "e" else b.next
            if out in self.B:
                cand[i] = (a[0].x, abs(b.S[f].e.T[1]), a[1].x if len(a) > 1 else 0, out)
        used = None
        while cand:
            V = {i: Def(c[0], c[1], None) for i, c in cand.items()}
            pre, up, reads, bad = {}, {}, {}, set()

            def find(x):
                while up.setdefault(x, x) != x:
                    up[x] = up[up[x]]
                    x = up[x]
                return x

            def run(b, st, rec):
                for s in b.S:
                    if rec:
                        for n in s.nodes():
                            if n.op == "r":
                                D = st.get(n.x)
                                for d in D or ():
                                    up[find(d.id)] = find(next(iter(D)).id)
                                    reads.setdefault(d.id, []).append(abs(n.T[1]) or 8)
                    if s.kind == "def":
                        if s.e.op == "call":
                            for r in VOLATILE:
                                st.pop(r, None)
                        st[s.d.loc] = frozenset([s.d])
                return st
            ent = {loc: frozenset([Def(loc, 8, None)]) for loc, _t in self.params}
            for r in SAVED:
                ent.setdefault(r, frozenset([Def(r, 8, None)]))
            IN, work = {self.order[0]: ent}, [self.order[0]]
            while work:
                i = work.pop()
                st = run(self.B[i], dict(IN[i]), False)
                for q in self.B[i].succ:
                    m = dict(st)
                    if i in cand and cand[i][3] == q:
                        pre[i] = st.get(cand[i][0], frozenset())
                        m[cand[i][0]] = frozenset([V[i]])
                    o = IN.get(q)
                    if o is not None:
                        m = {l: o[l] | m[l] for l in o if l in m}
                    if m != o:
                        IN[q] = m
                        if q not in work:
                            work.append(q)
            for i in self.order:
                if i in IN:
                    run(self.B[i], dict(IN[i]), True)
            for i, v in V.items():
                R = reads.get(v.id)
                if not R or not pre.get(i) or any(find(d.id) == find(v.id) for d in pre[i]):
                    bad.add(i)                                # nobody reads it, or it is still the tested variable
                elif max(R) > cand[i][1] and not (cand[i][1] == 4 and all(d.size <= 4 for d in pre[i])):
                    bad.add(i)                                # more is read than was tested
                elif mode != "all" and not (max(R) < 8 and any(d.size == 8 for d in pre[i]) and
                                            max(reads.get(d.id, [0])[0] for d in pre[i]) == 8):
                    bad.add(i)
                    more += 1
            if not bad:
                used = cand
                break
            for i in bad:
                del cand[i]
        for i, (loc, n, c, q) in (used or {}).items():
            b, t = self.B[i], self.B[q]
            w = St("def", None, N("c", (), (0, n), c), b.S[-1].k)
            w.d = Def(loc, n, w)
            if len(t.pred) == 1:
                t.S.insert(0, w)
                continue
            E = Blk(self.nid)
            self.nid += 1
            E.S, E.succ, E.pred, E.term, E.next = [w], [q], [i], "fall", q
            self.B[E.id] = E
            self.order.insert(self.order.index(i) + 1, E.id)
            t.pred = [E.id if p == i else p for p in t.pred]
            b.succ = [E.id if p == q else p for p in b.succ]
            if b.S[-1].x == q:
                b.S[-1].x = E.id
            if b.next == q:
                b.next = E.id
        self.edged = len(used or {}) + more                   # choices, taken or not

    def webs(self):
        """reaching definitions, joined through the reads they reach"""
        UND = Def("?", 0, None)
        ent = {}
        self.pdef = []
        for loc, T in self.params:
            d = Def(loc, 8, None, entry=len(self.pdef))
            ent[loc] = frozenset([d])
            self.pdef.append(d)
        for r in SAVED:
            ent.setdefault(r, frozenset([Def(r, 8, None, entry=-1)]))
        U = frozenset([UND])

        def run(b, st, rec):
            for s in b.S:
                if rec:
                    for n in s.nodes():
                        if n.op == "r":
                            n.d = st.get(n.x, U)
                if s.kind == "def":
                    if s.e.op == "call":
                        for r in VOLATILE:
                            st[r] = U
                        st["fl"] = U
                        st["xmm0"] = frozenset([s.alt])
                    if rec:
                        s.x = st.get(s.d.loc, U)              # what a partial write leaves standing
                    st[s.d.loc] = frozenset([s.d])
            return st

        first = self.order[0]
        IN = {first: ent}
        work = [first]
        while work:
            i = work.pop()
            st = run(self.B[i], dict(IN[i]), False)
            for s in self.B[i].succ:
                if s not in IN:
                    m = dict(st)
                else:
                    o = IN[s]
                    m = {l: o.get(l, U) | st.get(l, U) for l in set(o) | set(st)}
                if m != IN.get(s):
                    IN[s] = m
                    if s not in work:
                        work.append(s)
        for i in self.order:
            run(self.B[i], dict(IN.get(i, {})), True)
        # partial writes read back wider: the rest of the register was cleared before
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "r" and n.T[1] in (4, 8, -4):
                        for d in n.d:
                            if d.st is not None and d.size in (1, 2) and d.st.d is d and n.T[1] != -4:
                                d.st.e, d.size = cv((2, 4), d.st.e), 4
        self.bitops()
        self.arity(UND)
        self.leftover(UND)
        self.argbytes()
        up = {}

        def find(a):
            while up.setdefault(a, a) != a:
                up[a] = up[up[a]]
                a = up[a]
            return a

        self.D = {}
        for d in self.pdef:
            self.D[d.id] = d
        for i in self.order:
            for s in self.B[i].S:
                if s.kind == "def":
                    self.D[s.d.id] = s.d
                    if s.alt:
                        self.D[s.alt.id] = s.alt
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "r":
                        L = [d for d in n.d if d is not UND and d.entry != -1]
                        for d in L[1:]:
                            up[find(d.id)] = find(L[0].id)
                        n.d = L
        self.W = {}
        for i in self.D:
            self.W.setdefault(find(i), []).append(self.D[i])
        num = {w: k for k, w in enumerate(sorted(self.W))}
        self.W = {num[w]: L for w, L in self.W.items()}
        self.webof = {d.id: w for w, L in self.W.items() for d in L}
        self.pweb = [self.webof[d.id] for d in self.pdef]
        self.size, self.cls, self.xmm = {}, {}, {}
        self.vectors()
        self.widths()

    def vectors(self):
        """xmm registers that hold a whole vector: written or read by packed operations, or joined with such a register
        by a copy.  A scalar operation that writes one is the _ss intrinsic, a scalar read of one takes its lowest part"""
        self.vweb = V = {}
        xm = {w for w, L in self.W.items() if any(str(d.loc).startswith("xmm") for d in L)}
        if not xm:
            return
        ST = [s for i in self.order for s in self.B[i].S]
        web = lambda n: self.webof[n.d[0].id] if n.op == "r" and n.d else None
        own = {id(d) for w in xm for d in self.W[w]}
        DF = [(s, self.webof[s.d.id]) for s in ST if s.kind == "def" and id(s.d) in own]
        PK = [n for s in ST for n in s.nodes() if n.op == "in" and n.x.startswith("_mm_")]
        for w in xm:
            for d in self.W[w]:
                if d.entry is not None and d.entry != -1 and self.params[d.entry][1] and self.params[d.entry][1][0] in VCL:
                    V[w] = self.params[d.entry][1][0]
        for s, w in DF:
            if s.e.T[0] in VCL and s.e.op not in ("r", "call"):
                V.setdefault(w, s.e.T[0])
        same = [(web(s.e), w) for s, w in DF if s.e.op == "r" and s.e.T[1] == 16 and web(s.e) in xm]

        def close():
            ch = True
            while ch:
                ch = False
                for a, b in same + [(b, a) for a, b in same]:
                    if a in V and b not in V:
                        V[b], ch = V[a], True
                for s, w in DF:
                    e = s.e
                    if w in V and e.T == (5, 4) and (e.op == "b" and e.x in SSOP or e.op == "in" and e.x in SSIN) and \
                            web(e.a[0]) in xm and web(e.a[0]) not in V:
                        V[web(e.a[0])], ch = 12, True
                    if w not in V and e.op == "cv" and e.a[0].op == "unbits" and web(e.a[0].a[0]) in V:
                        V[w], ch = 12, True

        close()
        for n in PK:                                          # one float in all four places
            if n.x == "_mm_shuffle_ps" and n.a[2].op == "c" and n.a[2].x == 0 and web(n.a[0]) is not None \
                    and web(n.a[0]) == web(n.a[1]) and web(n.a[0]) not in V:
                n.a, n.x = n.a[:1], "_mm_set_ps1"
                n.a[0].T = (5, 4)
        fixed = {w for w in xm for d in self.W[w] if d.entry is not None and d.entry != -1 and
                 self.params[d.entry][1] and self.params[d.entry][1][0] == 5}
        for n in PK:
            for c in n.a:
                w = web(c)
                if w in xm and w not in V and c.T[1] == 16:
                    if w in fixed:
                        r = c.copy()
                        r.T = (5, 4)
                        c.set(N("in", [r], (12, 16), "_mm_set_ss"))
                    else:
                        V[w] = c.T[0] or 12
        for s in ST:
            if s.kind == "store" and s.d.T[0] in VCL and web(s.e) in xm:
                V.setdefault(web(s.e), s.d.T[0])
        close()

        def vec(a):
            if web(a) in V:
                a.T = (V[web(a)], 16)
                return a
            if a.op == "m" and a.T == (5, 4):
                return N("in", [address(N("ea", a.a, (0, 8), a.x))], (12, 16), "_mm_load_ss")
            return N("in", [a], (12, 16), "_mm_set_ss" if a.T[1] == 4 else "_mm_set_sd")

        for s, w in DF:
            e = s.e
            if w not in V or e.op == "call" or e.T[1] == 16:
                continue
            if e.op == "f" and e.T[1] == 0:
                s.e = N("in", [], (V[w], 16), {12: "_mm_setzero_ps", 13: "_mm_setzero_pd", 14: "_mm_setzero_si128"}[V[w]])
            elif e.op == "b" and e.T == (5, 4) and e.x in SSOP:
                s.e = N("in", [vec(a) for a in e.a], (12, 16), SSOP[e.x])
            elif e.op == "in" and e.x in SSIN:
                s.e = N("in", [vec(a) for a in e.a], (12, 16), SSIN[e.x])
            elif e.op == "bits":
                s.e = N("in", [cv((1, e.T[1]), e.a[0])], (14, 16), "_mm_cvtsi32_si128" if e.T[1] == 4 else "_mm_cvtsi64_si128")
            elif e.op == "cv" and e.a[0].op == "unbits" and web(e.a[0].a[0]) in V:      # (a plain int in the register: scalar)
                r = e.a[0].a[0]
                r.T = (14, 16)
                s.e = N("in", [r], (12, 16), "_mm_cvtepi32_ps")
            elif e.T[0] == 5:
                s.e = vec(e)
            else:
                raise Unsupported("vector register written by " + e.op)
            s.d.size = 16
        for s in ST:
            for n in list(s.nodes()):
                if n.op == "in" and n.x in ("maxss", "minss") and n.T == (5, 4):
                    n.a, n.x = [N("in", [vec(a) for a in n.a], (12, 16), SSIN[n.x])], "_mm_cvtss_f32"
        for s in ST:
            for n in list(s.nodes()):
                w = web(n)
                if w not in V or n.T[1] == 16:
                    continue
                r = N("r", (), (V[w], 16), n.x)
                r.d = n.d
                nm = {(5, 4): "_mm_cvtss_f32", (5, 8): "_mm_cvtsd_f64"}.get(n.T) or \
                    {4: "_mm_cvtsi128_si32", 8: "_mm_cvtsi128_si64"}.get(n.T[1])
                if nm is None:
                    raise Unsupported("vector register read as %s" % (n.T,))
                n.op, n.a, n.x, n.d = "in", [r], nm, None
                if n.T[0] != 5:
                    n.T = (1, n.T[1])

    @staticmethod
    def tests(e):
        """the flags of one register compared with a constant"""
        a = e.a
        return e.op == "fl" and (len(a) == 1 or a[1].op == "c") and \
            (a[0].op == "r" or a[0].op == "b" and a[0].x == AND and a[0].a[0].op == "r" and a[0].a[1].op == "c")

    @staticmethod
    def against(e):
        """the flags of two registers compared: one of them would have been read from memory by the compare itself"""
        return e.op == "fl" and len(e.a) == 2 and e.a[0].op == "r" and e.a[1].op == "r"

    def arity(self, UND):
        """arguments of calls whose prototype is unknown.  The compiler computes nothing in vain and compares memory
        directly, so a register made for nobody, or only tested after its load, is there because the call takes it"""
        C_, ex, rd = [], set(), {}
        if self.opts.get("undef") != "0" and os.environ.get("RCOBJ_undef") != "0":
            for i in self.order:
                for s in self.B[i].S:
                    for n in s.nodes():
                        if n.op == "call":
                            self.defined(n, UND)
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "call" and n.x.get("more"):
                        C_.append(n)
                        ex.update(id(x) for x in n.a[-n.x["more"]:])
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "r" and id(n) not in ex and not self.turns(s, n):
                        for d in n.d:
                            rd.setdefault(d.id, []).append(s)
        self.extra, self.need, self.first_ = {}, 0, {}
        for c in C_:
            m = c.x.pop("more")
            base = len(c.a) - m
            X = c.a[base:]
            sure = poss = 0
            hole = 0
            for j, n in enumerate(X):
                i = len(c.x["ts"]) + j
                if i < 4 and i >= len(self.params) and n.d == {UND} and self.fresh(c.x["k"], ARG_G[i]):
                    hole = i + 1                              # a parameter that is only handed on
                    continue
                if not n.d or any(d is UND or d.entry == -1 or d.entry is None and (d.st is None or d.st.e.op == "call")
                                  for d in n.d):
                    break
                poss = j + 1
                for d in n.d:
                    if d.entry is not None:
                        continue
                    q, e = rd.get(d.id, []), d.st.e
                    while e.op == "cv":
                        e = e.a[0]
                    if not q or e.op == "m" and len(q) == 1 and q[0].kind == "def" and self.tests(q[0].e):
                        sure = j + 1
                        self.need = max(self.need, hole)
                if any(d.entry in self.added and not rd.get(d.id) for d in n.d):
                    sure = j + 1
                n.T = (n.T[0], max(d.size for d in n.d)) if isinstance(n.x, tuple) else (0, 8 if max(d.size for d in n.d) > 4 else 4)
            k = c.x["k"]
            low = sure
            if self.opts.get("hand") != "0":
                for j in range(poss - 1, sure - 1, -1):       # NColor would have taken another register
                    i = len(c.x["ts"]) + j
                    if i < 4 and (self.passes(ARG_G[i], k) or self.sits(ARG_G[i], k)):
                        sure = j + 1
                        self.passon += 1
                        break
            take = min(poss, int(self.opts.get("a%d" % k, sure)))
            if poss:
                self.extra[k] = (low, poss)
                self.first_[k] = sure
            c.a = c.a[:base] + X[:take]
            c.x["ts"] = c.x["ts"] + [x.T for x in X[:take]]

    def turns(self, s, n):
        """does the read n only turn the loop of a strlen or wcslen (CgiStringLengthMain 10150660: inc, compare, jump)?
        CgiStringLength 101508d0 writes no loop for a result nobody takes, so such a read does not count as one"""
        if self.loops1 is None:
            I, self.loops1 = self.ins, {}
            for k in range(len(I) - 2):
                x, y, z = I[k:k + 3]
                if x.mn == "inc" and x.ops[0].k == "r" and y.mn == "cmp" and y.ops[0].k == "m" and y.ops[0].base and \
                        y.ops[0].index == x.ops[0].reg and y.ops[1].k == "i" and y.ops[1].val == 0 and \
                        z.mn == "jne" and z.ops[0].k == "i" and z.ops[0].val == x.addr:
                    self.loops1.update({k: k, k + 1: k, k + 2: k})
        k = self.loops1.get(s.k)
        return k is not None and any(d.st is not None and d.st.k == k for d in n.d)

    def defined(self, c, UND):
        """the last arguments of a known prototype that lie in registers another call has destroyed on one way to this call: the
        prototype has too many (in a loop the call itself destroys them)"""
        ts = c.x["ts"]
        base = len(c.a) - len(ts) - c.x.get("more", 0)
        if not ts or len(ts) > 4 or "var" in c.x or c.x.get("k", -1) < 0:
            return
        n = len(ts)
        while n and c.a[base + n - 1].op == "r" and UND in c.a[base + n - 1].d and \
                (len(c.a[base + n - 1].d) > 1 or not self.fresh(c.x["k"], ARG_G[n - 1])):
            n -= 1
        if n < len(ts):
            c.a = c.a[:base + n] + c.a[base + len(ts):] if not c.x.get("more") else c.a[:base + n]
            c.x["ts"], c.x["more"] = ts[:n], 0

    def fresh(self, k, r):
        """is the register r still what the caller left in it at the instruction k?"""
        b = self.B0[self.blk[k]]
        return r not in self.had[b.idx] and not any(r in self.written(self.ins[j]) for j in range(b.start, k))

    def handed(self):
        """registers the allocator went past although nothing seems to live in them: parameters that are handed on
        (NColor takes rax rcx rdx r8 r9 r10 r11 in this order)"""
        out = set()
        for k in self.loose:
            for i in range(len(self.params), 4):
                r = ARG_G[i]
                if not self.fresh(k, r):
                    break
                past = VOLATILE[VOLATILE.index(r) + 1:7]
                if any(q in past for j in range(self.B0[self.blk[k]].start, k) for q in self.written(self.ins[j])):
                    out.add(i + 1)
        return out

    def leftover(self, UND):
        """no return value when all that stands in rax at the returns was made for other readers"""
        how = self.opts.get("ret", "")
        R = [s for i in self.order for s in self.B[i].S if s.kind == "ret" and s.e is not None]
        self.maybe = self.sure = False
        if R and R[0].e.op == "pair":
            self.floats(R, UND)
            R = [s for s in R if s.e is not None]
        if how == "void":
            for s in R:
                s.e = None
            return
        if not R or how == "value" or self.dec.own_ret != ("?",):
            return
        use = {}
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "r" and not self.turns(s, n):
                        for d in n.d:
                            use.setdefault(d.id, set()).add(s.kind == "ret")

        made = {}
        for i in self.order:
            for s in self.B[i].S:
                if s.kind == "def" and s.d.id in use:
                    made.setdefault(s.k, set()).add(s.d.id)

        def own(n):
            """2: made for the returns alone; 1: a value nobody else reads that its instruction leaves in rax anyway"""
            q = 0
            mine = [d for d in n.d if d is not UND and d.entry != -1 and (d.entry is not None or use[d.id] == {True})]
            for d in mine:
                st = d.st
                if st is not None and st.alt is not None and st.alt is not d and st.alt.id in use:
                    continue                                  # the call's result is the float somebody reads
                q = max(q, 1 if st is not None and (self.effect(st.e) or len(made.get(st.k, ())) > 1 or
                                                    st.e.op == "r" and len(mine) < len(n.d)) else 2)
            return q                                          # (a copy whose readers took the original stays as well)
        q = max(own(s.e) for s in R)
        if q and self.opts.get("vret") != "0":
            # 3,529 functions with a debug record: a call's or exchange's result beside a way on which rax holds a value made
            # for others, or nothing, belongs to a function without a value (820 of 855); so does any with an undefined way
            blank = any(d is UND or d.entry == -1 for s in R for d in s.e.d)
            if blank or q == 1 and not all(use[d.id] == {True} for s in R for d in s.e.d):
                q = 0
        if q == 1 and self.opts.get("vcall") != "0" and any(
                d.st is not None and d.st.e.op == "in" and use[d.id] == {True} for s in R for d in s.e.d if d is not UND and d.entry is None):
            q = 0                                             # the old value that `lock cmpxchg` leaves in rax: 36 of 37
        if q < 2 and any(self.stepped(n) for n in [s.e for s in R]):
            q = 2
        self.sure = q == 2                                    # optimized code computes nothing in vain
        if q < 2 and self.opts.get("exv") != "0" and any(self.bare(s) for s in R):
            q, self.sure = 2, True                            # a bare epilogue right behind a `ret`: a constant stood there
        if q == 1 and self.opts.get("rknown") != "0" and any(self.tested(i, s.e) for i in self.order for s in self.B[i].S if s.kind == "ret" and s.e):
            q = 0                                             # `return v` where a test settled v would set the constant again
        elif not q and self.opts.get("keep") != "0" and self.skipsrax(R):
            self.keeps, q = 1, 1
        self.pastrax = 0
        if self.beyond():
            self.pastrax = 1
            if not q and self.opts.get("rpast") != "0" and not any(UND in s.e.d for s in R if s.e.op == "r"):
                q, self.sure = 2, True
        if not q:
            self.maybe = True
            for s in R:
                s.e = None

    def beyond(self):
        """NColor hands out rax first.  A short-lived value that lies in another scratch register although nothing reads rax any
        more on the way to the exits shows that rax was still taken: the function returns what lies there"""
        F, I = self.fn.blocks, self.ins
        far = {b.idx: 9 for b in F}                           # instructions since the last touch of rax, lowest over the ways in
        for _ in range(len(F) + 2):
            ch = False
            for b in F:
                n = min([far[p] for p in b.pred], default=9) if b.start else 9
                for k in range(b.start, b.end):
                    x = I[k]
                    n = 0 if x.mn == "call" or "rax" in self.reads(x) or "rax" in self.written(x) else min(n + 1, 9)
                if n < far[b.idx]:
                    far[b.idx], ch = n, True
            if not ch:
                break
        clean = {b.idx: True for b in F}                      # from the start of the block on nobody touches rax

        def quiet(x):
            return x.mn == "ret" or x.mn != "call" and "rax" not in self.reads(x) and "rax" not in self.written(x)
        for _ in range(len(F) + 2):
            ch = False
            for b in reversed(F):
                c = b.term != "tail" and all(quiet(I[k]) for k in range(b.start, b.end)) and all(clean[q] for q in b.succ)
                if c != clean[b.idx]:
                    clean[b.idx], ch = c, True
            if not ch:
                break
        fixed = ("shl", "shr", "sar", "rol", "ror", "mul", "imul", "div", "idiv", "cmpxchg", "cqo", "cdq")
        for b in F:
            if any(I[k].mn in fixed or I[k].rep for k in range(b.start, b.end)):
                continue
            n = min([far[p] for p in b.pred], default=0) if b.start else 0
            for k in range(b.start, b.end):
                x = I[k]
                n = 0 if x.mn == "call" or "rax" in self.reads(x) or "rax" in self.written(x) else n + 1
                if n < 1 or x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd") or x.ops[0].k != "r":
                    continue
                r = x.ops[0].reg
                if r in ("rcx", "rdx", "r8", "r9", "r10", "r11") and r not in self.reads(x) and \
                        b.term != "tail" and all(quiet(I[j]) for j in range(k, b.end)) and all(clean[q] for q in b.succ):
                    return True
        return False

    def stepped(self, n):
        """`mov rax,[M]; lea rcx,[rax+C]; mov [M],rcx; ret`: with no other reader of the old value the sum is `add [M],C`,
        and if not, it is made in rax itself; the lea into another register keeps the old value for `return p++`"""
        if n.op != "r" or len(n.d) != 1 or self.opts.get("inc") == "0":
            return False
        d = next(iter(n.d))
        if d.st is None or d.st.kind != "def" or d.st.e.op != "m":
            return False
        M = repr(d.st.e)
        for i in self.order:
            for s in self.B[i].S:
                if s.kind == "def" and s is not d.st and s.k is not None and self.ins[s.k].mn == "lea" and \
                        any(x.op == "r" and d in x.d for x in s.e.walk()):
                    for t in self.B[i].S:
                        if t.kind == "store" and repr(t.d) == M and t.e.op == "r" and s.d in t.e.d:
                            return True
        return False

    def tested(self, i, e):
        """is the value e that block i returns settled by a test `v == constant` on the only way to the block?  GoptConstantFold /
        GoptFindCopyValue put the constant in its place"""
        if e.op != "r":
            return False
        ids, seen = {d.id for d in e.d}, set()
        while i not in seen:
            seen.add(i)
            P = [p for p in self.order if i in self.goes(p)]
            if len(P) != 1:
                return False
            b = self.B[P[0]]
            s = b.S[-1] if b.S else None
            if s is not None and s.kind == "br" and s.e.op == "cc" and s.e.x in ("e", "ne") and s.x != b.next and \
                    i == (s.x if s.e.x == "e" else b.next) and len(s.e.a[0].d) == 1:
                f = next(iter(s.e.a[0].d)).st
                f = f.e if f is not None else None
                if f is not None and f.op == "fl" and f.a[0].op == "r" and {d.id for d in f.a[0].d} == ids and \
                        (len(f.a) == 1 or f.a[1].op == "c"):
                    return True
            i = P[0]
        return False

    def floats(self, R, UND):
        """optimized code computes nothing in vain: a value that is made in xmm0 for the returns alone is the result"""
        use = {}
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "r" and not self.turns(s, n):
                        for d in n.d:
                            use.setdefault(d.id, set()).add(s.kind == "ret")

        def made(n):
            return [d for d in n.d if d is not UND and d.entry is None and d.st is not None and d.st.e.op != "call" and
                    use[d.id] == {True}]
        X = [d for s in R for d in made(s.e.a[1])]
        fl = X and not any(made(s.e.a[0]) for s in R) and self.opts.get("ret", "") in ("", "float") or \
            self.opts.get("ret") == "float"
        n = max([d.st.e.T[1] for d in X if d.st.e.T[0] == 5] or [4]) if fl else 0
        for s in R:
            known = s.e.x
            s.e = s.e.a[1] if fl else s.e.a[0] if known or self.opts.get("ret") == "value" else None
            if fl:
                s.e.T = (5, n)
        if fl:
            self.ret = (5, n)

    def unread(self):
        """a load nobody reads is there because the field is volatile, and so are the other reads of that field"""
        self.scan()
        self.vols, self.vtest = set(), 0
        self.framevol()
        L = []
        for i in self.order:
            S = self.B[i].S
            for p, s in enumerate(S):
                m = s.e
                if s.kind != "def" or m is None:
                    continue
                U = self.use.get(s.d, [])
                if m.op == "b" and m.x in (AND, SHR) and m.T[1] == 4 and len(U) == 1 and len(self.dfn[s.d]) == 1 and \
                        s.d not in self.pweb and U[0][0] == i and U[0][2].kind == "def" and self.on("twob"):
                    g = U[0][2].e
                    if g.op == "fl" and g.x == "cmp" and g.T[1] == 4 and g.a[0] is U[0][3] and g.a[1].op == "c" and \
                            0 <= g.a[1].x < 128 and self.bitsof(m) < 8:
                        self.twob.add(s.d)                    # (the same for a mask: the compare would have been narrowed)
                    continue
                while m.op == "cv":
                    m = m.a[0]
                if m.op != "m":
                    continue
                L.append((s, m))
                if len(U) == 1 and len(self.dfn[s.d]) == 1 and U[0][0] == i and U[0][2].kind == "def" and \
                        (self.tests(U[0][2].e) or self.against(U[0][2].e) and self.opts.get("vt") != "1") and \
                        len(self.use.get(U[0][2].d, ())) == 1 and m.T[0] != 5 and self.opts.get("vt") != "0":
                    q = next((j for j in range(p + 1, len(S)) if S[j] is U[0][2]), None)
                    if q is not None and not any(x.kind != "def" or self.effect(x.e) for x in S[p + 1:q]):
                        g = U[0][2].e
                        if s.e.op == "cv" and s.e.T[1] == g.T[1] == 4 and m.T[1] < 4 and self.on("twob") and \
                                (len(g.a) == 1 or g.a[1].op == "c"):
                            # compared in 4 bytes: SzoResizeCmp 10142bc0 would have made it narrow, and a volatile read as well.
                            # The value had a second reader when SizeOpt ran, which went later: a variable of 4 bytes
                            self.twob.add(s.d)
                            continue
                        self.vtest += 1                       # it would have been compared in memory
                        self.vols.add((m.x, m.T[1]))
                    continue
                if U or self.fn.sw_ins:
                    continue
                r = self.ins[s.k].ops[0].reg if self.ins[s.k].ops[0].k == "r" else None
                q = next((q for q in S[p + 1:] if q.e is not None and self.effect(q.e)), None)
                if r in ARG_G + ARG_X and q is not None and q.e.op == "call":
                    self.notes.append("load into %s before a call nobody reads" % r)
                    continue
                self.vols.add((m.x, m.T[1]))
        for s, m in L:
            if (m.x, m.T[1]) in self.vols and m.a[0] is not None and m.a[1] is None or \
                    (m.x, m.T[1]) in self.vols and m.a[0] is None:
                m.set(N("vol", [m.copy()], m.T))

    def framevol(self):
        """a store into the frame nobody reads: a volatile local (seen in home slots of parameters; elsewhere it may
        be an argument of a call whose prototype is incomplete)"""
        for i in self.order:
            for s in self.B[i].S:
                if s.kind != "def" or self.use.get(s.d) or self.effect(s.e):
                    continue
                loc = next((d.loc for d in self.W.get(s.d, ()) if d.st is s), None)
                if not isinstance(loc, tuple) or loc[0] != "s" or not isinstance(loc[1], int) or loc[1] < 8 or \
                        loc[1] in self.homed or self.inobj(loc[1]) is not None:
                    continue
                n = self.ins[s.k].ops[0].w // 8
                self.objs[loc[1]], self.acc[loc[1]] = n, {n}
                s.kind, s.d = "store", N("m", [None, None], (0, n), (0, 0, None, loc[1]))
                if s.e.T[1] != n:
                    s.e = cv((s.e.T[0], n), s.e)
                self.wonly.add(loc[1])
        self.scan()

    def demand(self):
        """{web: bytes of it that its readers use}.  A conditional move has no 1-byte form: a 1-byte variable is widened for
        it (movzx r, r) and the result is 4 bytes, of which only the low one is read again"""
        dem = dict.fromkeys(self.W, 0)
        ch = [True]

        def walk(n, D):
            if n is None:
                return
            if n.op == "r":
                if n.d:
                    w = self.webof[n.d[0].id]
                    if len(self.W[w]) > 1 and self.on("cshare") and self.constheld(n) is not None:
                        return                                # a register that holds the constant already (GrgRewriteImmedAsReg 10188c00)
                    m = min(abs(n.T[1]) or 8, D)
                    if m > dem[w]:
                        dem[w], ch[0] = m, True
                return
            m = min(D, n.T[1] or 8)
            if n.op == "cv" and n.T[0] != 5 and n.a[0].T[0] != 5 or n.op == "u" and n.T[0] != 5 or \
                    n.op == "b" and n.T[0] != 5 and n.x in (ADD, SUB, AND, OR, XOR, MUL):
                for c in n.a:
                    walk(c, m)
            elif n.op == "b" and n.x == SHL and n.T[0] != 5:
                walk(n.a[0], m)
                walk(n.a[1], 8)
            elif n.op == "sel":
                walk(n.a[0], 16)
                walk(n.a[1], m)
                walk(n.a[2], m)
            else:
                for c in n.a:
                    walk(c, 16)
        for _ in range(12):
            if not ch[0]:
                break
            ch[0] = False
            for i in self.order:
                for s in self.B[i].S:
                    one = s.kind == "def" and s.d is not None and s.alt is None
                    for t in s.trees():
                        walk(t, min(s.d.size, dem[self.webof[s.d.id]]) if one and t is s.e else 16)
        return dem

    @staticmethod
    def copies1(d, n):
        """movzx r32, r8 is how a 1-byte (2-byte) variable is copied: nothing reads more than its n bytes, no conversion
        (a constant would be made in the byte register: xor al, al)"""
        if d.st is None or d.st.d is not d:
            return False
        e = d.st.e
        return e.op == "cv" and e.T[0] == 2 and e.a[0].T[0] in (0, 1, 2) and 0 < e.a[0].T[1] <= n

    @staticmethod
    def mixed(L, U):
        """a variable of 4 bytes and its sign extension in one register: `movsxd r10, eax` defines both (the conversion's result
        holds the variable in its low half, so the copy of the variable is dropped), other definitions write r10d alone.  Every 8-byte
        read must see only extensions; an 8-byte variable would have been written in full by all definitions"""
        big = [d for d in L if d.size == 8]
        if not big or any(d.st is None or d.st.d is not d for d in L):
            return False
        for d in big:
            e = d.st.e
            if e.op != "cv" or e.T[1] != 8 or e.T[0] != 1 or e.a[0].T[1] != 4 or e.a[0].T[0] == 5:
                return False
        I = {id(d) for d in big}
        return all(n.T[1] in (4, 8, -4, 1, 2) and (n.T[1] != 8 or n.d and all(id(d) in I for d in n.d)) for n in U)

    @staticmethod
    def constheld(n):
        """the constant that every definition reaching this read puts into the register, None = something else can be in it"""
        v = {d.st.e.x if d.st is not None and d.st.d is d and d.st.e.op == "c" else None for d in n.d or [None] if d is not None} or {None}
        return v.pop() if len(v) == 1 else None

    @staticmethod
    def moved1(d, n):
        """`cmovcc r32, s32` writes 4 bytes for a variable of 1 byte as well (there is no 1-byte form): the source register holds a
        constant or a value of n bytes, so nothing speaks for 4"""
        e = d.st.e if d.st is not None and d.st.d is d else None
        return e is not None and e.op == "r" and bool(e.d) and e.T[1] == 4 and all(
            x.st is not None and x.st.d is x and (x.st.e.op == "c" or x.size <= n or
                                                  x.st.e.op == "cv" and x.st.e.T[0] == 2 and 0 < x.st.e.a[0].T[1] <= n) for x in e.d)

    def widths(self):
        """one size per web; reads of another size become conversions"""
        self.bytes1 = self.mixs = 0
        dem = self.demand()
        uses = {w: [] for w in self.W}
        wide = set()                                           # registers compared in 8 bytes with a constant
        for i in self.order if self.on("cmp8") else ():
            for s in self.B[i].S:
                if s.kind == "def" and s.e is not None and s.e.op == "fl" and s.e.T[1] == 8 and s.e.T[0] != 5:
                    a = s.e.a
                    for k, n in enumerate(a):
                        o = a[1 - k] if len(a) == 2 else None
                        if n.op == "r" and n.d and (o is None or o.op == "c" or o.op == "r" and o.d and self.constheld(o) is not None):
                            wide.add(id(n))
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op == "r":
                        if n.d:
                            uses[self.webof[n.d[0].id]].append(n)
                        else:
                            n.op, n.x, n.T = "c", 0, (0, max(n.T[1], 4))       # never written: any value will do
        xm = {w for w, L in self.W.items() if any(str(d.loc).startswith("xmm") for d in L)}
        # floating point: the kind comes from the operation that makes the value, through register copies
        kind = {}
        for w, L in self.W.items():
            for d in L:
                if d.entry is not None and self.params[d.entry][1] and self.params[d.entry][1][0] == 5:
                    kind[w] = self.params[d.entry][1]
        kind.update({w: (c, 16) for w, c in self.vweb.items()})
        into = {}                                              # web -> webs that take it over whole
        for i in self.order:
            for s in self.B[i].S:
                if s.kind == "def" and s.e.op == "r" and s.e.T[1] == 16 and s.e.d and str(s.d.loc).startswith("xmm"):
                    into.setdefault(self.webof[s.e.d[0].id], []).append(self.webof[s.d.id])
        for _ in range(8):
            ch = False
            for w, L in self.W.items():
                if w in kind or any(d.loc == "fl" for d in L):
                    continue
                for d in L:
                    e = d.st.e if d.st else None
                    if e is None or d.st.alt is d:
                        continue
                    t = kind.get(self.webof[e.d[0].id]) if e.op == "r" and e.T[1] == 16 else \
                        e.T if e.T[0] == 5 and e.T[1] else e.T if e.op == "m" and e.T[0] == 12 else None
                    if t:
                        kind[w], ch = t, True
                        break
                else:
                    t = next((n.T for n in uses[w] if n.T[0] == 5 and n.T[1]), None) if w in xm else None
                    if t is None and w in xm:
                        t = next((kind[v] for v in into.get(w, ()) if v in kind), None)
                    if w in xm and all(d.st and d.st.e.op == "bits" for d in L):
                        t = (1, max(d.size for d in L))       # an integer on its way to a conversion
                    if t:
                        kind[w], ch = t, True
            if not ch:
                break
        self.kind = kind
        long = any(s.kind == "ret" and s.e is not None and s.e.op == "r" and s.e.T[1] == 0 and
                   any(d.size == 8 and d.st is not None and d.st.d is d and d.st.e.op != "call" for d in s.e.d)
                   for i in self.order for s in self.B[i].S)  # a call's value returned beside it is as long: no extension
        for w, L in self.W.items():
            U = uses[w]
            if any(d.loc == "fl" for d in L):
                self.size[w], self.cls[w] = 1, 0
                for n in U:
                    n.x = w
                continue
            if w in kind or w in xm:
                t = kind.get(w, (12, 16))
                self.size[w], self.cls[w] = t[1], t[0]
                for d in L:
                    if d.st and d.st.d is d and d.st.e.op == "f" and d.st.e.T[1] == 0:
                        d.st.e.T = t if t[0] == 5 else (5, 4)
                for n in U:
                    n.x = w
                    if n.T[1] == 16 or n.T == t:
                        n.T = t
                    elif n.T[1] == t[1]:
                        n.T = t                               # integer view of a float (movd): see bits
                    else:
                        raise Unsupported("float register read as %s, holds %s" % (n.T, t))
                continue
            df = [d.size for d in L if d.st is not None and d.st.d is d and d.st.e.op != "call"]
            if df and all(d.st.e.op in ("c", "call") for d in L if d.st is not None) and any(n.T[1] == 8 for n in U):
                df = [8]                                      # a constant that clears the upper half as well
            if df and dem[w] in (1, 2) and dem[w] < max(df) and all(d.entry is None for d in L) and \
                    (min(df) <= dem[w] or self.opts.get("byte") != "0" and all(self.copies1(d, dem[w]) for d in L) or
                     self.on("cmov1") and any(self.copies1(d, dem[w]) for d in L) and all(self.copies1(d, dem[w]) or self.moved1(d, dem[w]) for d in L)):
                self.bytes1 += min(df) > dem[w]
                df = [dem[w]]
                for n in U if self.on("cshare") else ():
                    if n.T[1] > dem[w] and self.constheld(n) is not None:
                        n.op, n.x, n.T, n.d = "c", self.constheld(n), (n.T[0], n.T[1]), None
                U = [n for n in U if n.op == "r"]
            if df and dem[w] == 4 and min(df) == 8 and len(U) > 1 and self.on("dem4") and \
                    all(d.st is not None and d.st.d is d and d.st.e.op == "b" and d.st.e.x in (SHR, SUB, ADD, MUL, DIV, AND) and
                        d.st.e.T[0] != 5 for d in L):
                self.mixs += 1
                df = [4]                                      # (u4)((p - q) >> 3): made in 8 bytes, every reader takes the low 4
            pt = [self.params[d.entry][1] for d in L if d.entry is not None]
            un = [n.T[1] for n in U if n.T[1] > 0]
            if pt and pt[0]:
                n0 = max([pt[0][1]] + df)
            elif df:
                n0 = max(df)
            else:
                n0 = max(un) if un else 8 if long and any(n.T[1] == 0 for n in U) else 4
            if any(d.st is not None and d.st.e.op == "call" and d.st.d is d for d in L) and df:
                n0 = max(df)
            if n0 == 4 and df and not pt and any(id(n) in wide for n in U):
                # `cmp r64, imm` / `test r64, r64` of a value made in 4 bytes: a conversion at the compare would have been dropped
                # (the compare has 4 bytes then), so the variable itself has 8
                n0 = 8
                self.mixs += 1
            if n0 == 8 and not pt and min(df or [8]) == 4 and self.on("mixw") and self.mixed(L, U):
                n0 = 4
                self.mixs += 1
                for d in L:
                    if d.st is not None and d.st.d is d and d.size == 8:
                        d.st.e, d.size = d.st.e.a[0], 4
                for n in U:
                    if n.T[1] == 8:
                        r = N("r", (), (1, 4), w)
                        r.d = n.d
                        n.op, n.a, n.x, n.d, n.T = "cv", [r], None, None, (1, 8)
                U = [n for n in U if n.op == "r"]
            self.size[w], self.cls[w] = n0, 0
            for d in L:
                if d.st is None or d.st.d is not d:
                    continue
                e = d.st.e
                if e.op == "c":
                    v = e.x if e.T[1] >= n0 else e.x & ((1 << 8 * e.T[1]) - 1)
                    d.st.e = N("c", (), (0, n0), sx(v, n0))
                elif e.op == "call":
                    e.T = (e.T[0], n0)
                elif d.size < n0:
                    d.st.e = cv((2, n0), e)
                elif d.size > n0:
                    d.st.e = N("cv", [e], (0, n0))
            for n in U:
                n.x = w
                m = n.T[1]
                if m == -4:                                   # shift count
                    m = min(4, n0)
                    n.T = (n.T[0], m)
                elif m == 0:
                    n.T = (n.T[0], n0)
                    continue
                if m != n0:
                    r = N("r", (), (n.T[0], n0), w)
                    r.d = n.d
                    n.op, n.a, n.x, n.d = "cv", [r], None, None
                    if m > n0:
                        n.T = (2, m)
        R = [s for i in self.order for s in self.B[i].S if s.kind == "ret" and s.e is not None and s.e.op == "r"]
        if self.dec.own_ret == ("?",) and len(R) > 1 and all(s.e.T[0] not in (5, 12, 13, 14) for s in R):
            n0 = max(self.size[s.e.x] for s in R)
            for s in R:                                       # one return type: a narrower value stands in a clean register
                w = s.e.x
                D = self.W.get(w, ())
                if self.size[w] < n0 and self.opts.get("cret") != "0" and any(d.st is not None and d.st.e.op == "call" for d in D) and \
                        all(d.st is not None and d.st.d is d and d.st.e.op in ("call", "c") for d in D) and \
                        all(any(n is t.e for t in R) for n in uses[w]):
                    for d in D:                               # a narrower call would need an extension of its own behind it
                        e = d.st.e
                        if e.op == "c":
                            d.st.e = N("c", (), (0, n0), sx(e.x & ((1 << 8 * self.size[w]) - 1), n0))
                        else:
                            e.T = (e.T[0], n0)
                    self.size[w] = n0
                    for n in uses[w]:
                        n.T = (n.T[0], n0)
                if self.size[w] < n0:
                    s.e = N("cv", [s.e], (2, n0))
        for i in self.order:
            for s in self.B[i].S:
                if s.kind == "def":
                    s.d, s.x = self.webof[s.d.id], None
                    if s.alt:
                        s.alt = self.webof[s.alt.id]
                for t in s.trees():
                    self.tidy(t)
            self.B[i].S = [s for s in self.B[i].S if not (s.kind == "def" and s.alt is None and s.e.op == "r" and s.e.x == s.d
                                                          and s.e.T[1] == self.size[s.d])]
        for i in self.order:
            for s in self.B[i].S:                             # a call's value: integer or floating point
                if s.kind == "def" and s.e.op == "call" and s.alt is not None:
                    if uses[s.alt] and not uses[s.d]:
                        s.d = s.alt
                        s.e.T = (self.cls[s.d], self.size[s.d])
                    s.alt = None
        self.defs_of = {}

    @staticmethod
    def tidy(t):
        for c in t.a:
            if c is not None:
                Lift.tidy(c)
        n = simp(t)
        if n is not t:
            t.set(n)

    # ---- copies, constants, values with one reader
    def scan(self):
        self.use, self.dfn = {}, {}
        for i in self.order:
            for p, s in enumerate(self.B[i].S):
                if s.kind == "def":
                    self.dfn.setdefault(s.d, []).append((i, p, s))
                for n in s.nodes():
                    if n.op == "r":
                        self.use.setdefault(n.x, []).append((i, p, s, n))

    @staticmethod
    def effect(e):
        return any(n.op in ("call", "vol") or n.op == "in" and n.x.startswith(SIDE) for n in e.walk())

    def dead(self):
        """statements nothing depends on"""
        live, todo = set(), []
        for i in self.order:
            for s in self.B[i].S:
                if s.kind != "def" or self.effect(s.e):
                    todo.append(s)
        seen = set(map(id, todo))
        while todo:
            s = todo.pop()
            for n in s.nodes():
                if n.op == "r" and n.x not in live:
                    live.add(n.x)
                    for _i, _p, q in self.dfn.get(n.x, []):
                        if id(q) not in seen:
                            seen.add(id(q))
                            todo.append(q)
        ch = False
        for i in self.order:
            b = self.B[i]
            L = []
            for s in b.S:
                if s.kind == "def" and s.d not in live and self.effect(s.e):
                    if s.e.op == "call":
                        s.e.T = (8, 0)
                    L.append(St("eff", None, s.e, s.k))
                    ch = True
                elif s.kind == "def" and id(s) not in seen:
                    ch = True
                    if s.e.op == "m" and not self.fn.sw_ins:
                        self.notes.append("dead load at %d" % s.k)
                else:
                    L.append(s)
            b.S = L
        return ch

    def holds(self, gen, kill, ends=False):
        """(block, position) pairs at whose start the value set by the statements gen still stands (ends: also behind the
        last statement)"""
        ev = {}
        for i in self.order:
            e = None
            for s in self.B[i].S:
                if id(s) in gen:
                    e = True
                elif id(s) in kill:
                    e = False
            ev[i] = e
        inn = {i: i != self.order[0] for i in self.order}
        ch = True
        while ch:
            ch = False
            for i in self.order:
                b = self.B[i]
                v = i != self.order[0] and all(ev[p] if ev[p] is not None else inn[p] for p in b.pred if p in inn)
                if v != inn[i]:
                    inn[i], ch = v, True
        ok = set()
        for i in self.order:
            v = inn[i]
            for p, s in enumerate(self.B[i].S):
                if v:
                    ok.add((i, p))
                if id(s) in gen:
                    v = True
                elif id(s) in kill:
                    v = False
            if ends and v:
                ok.add((i, len(self.B[i].S)))
        return ok

    PLAIN = ("c", "f", "ga", "fn", "sa", "tlsarr", "tlsidx", "tlsblk")

    def through(self):
        """copies and constants put through to the readers"""
        for w, D in self.dfn.items():
            if len(D) != 1 or w in self.pweb:
                continue
            _i, _p, s = D[0]
            U = self.use.get(w, [])
            e = s.e
            if not U:
                continue
            if e.op in self.PLAIN or e.op == "m" and e.a == [None, None] and e.T[1] == 8 and iat(e.x[2]):
                pass
            elif e.op == "r" and e.x != w:
                v = self.dfn.get(e.x, [])
                kill = {id(q) for _a, _b, q in v}
                if len(v) + (e.x in self.pweb) > 1 or self.inloop(D[0][0]):
                    ok = self.holds({id(s)}, kill)
                    if not all((i, p) in ok for i, p, _s, _n in U):
                        continue
            else:
                continue
            for _i, _p, q, n in U:
                c = n.T[0]
                n.set(e.copy())
                if c in (1, 2) and n.op == "r" and (n.T[0] == 0 or n.T[1] < 4 and n.T[0] != c and self.on("bsign")):
                    n.T = (c, n.T[1])                         # the reader shows the signedness (movzx: a copy of 1 or 2 bytes)
            self.drop(s)
            for _i, _p, q, _n in U:
                for t in q.trees():
                    self.tidy(t)
            return True
        return False

    def steady(self):
        """variables that only ever hold one part of a thread-local address, set to it or to each other (put away in the frame and
        taken back)"""
        up = {}

        def top(w):
            while up.get(w, w) != w:
                w = up[w]
            return w
        for w, D in self.dfn.items():
            for _i, _p, s in D:
                if s.e.op == "r":
                    up[top(w)] = top(s.e.x)
        G = {}
        for w, D in self.dfn.items():
            for _i, _p, s in D:
                if s.e.op != "r":
                    G.setdefault(top(w), {})[repr(s.e)] = s.e
        gone = {top(w) for w in self.pweb}
        for w in list(self.dfn):
            V = list(G.get(top(w), {}).values())
            if len(V) == 1 and V[0].op in ("tlsarr", "tlsidx", "tlsblk") and top(w) not in gone and self.use.get(w):
                for _i, _p, q, n in self.use[w]:
                    n.set(V[0].copy())
                for _i, _p, q, _n in self.use[w]:
                    for t in q.trees():
                        self.tidy(t)
                return True
        return False

    def consts(self):
        """a constant is put through to a reader when every way to it sets the variable to the same constant"""
        ch = False
        for w, D in self.dfn.items():
            if len(D) < 2 and w not in self.pweb:
                continue
            G = {}
            for _i, _p, s in D:
                if s.e.op in ("c", "ga", "fn"):
                    G.setdefault(repr(s.e), []).append(s)
            for L in G.values():
                gen = {id(s) for s in L}
                ok = self.holds(gen, {id(s) for _i, _p, s in D if id(s) not in gen})
                for i, p, s, n in self.use.get(w, []):
                    if s.kind in ("def", "ret") and s.e.op == "cv" and s.e.a[0] is n and self.B[i].S[-1].kind == "ret" and any(
                            j != i and self.B[j].S[-1].kind == "ret" and repr(q.e) == repr(s.e) for j, _p, q, _n in self.use[w]):
                        continue                              # a known constant is never converted: this is the copy of a shared return
                    if (i, p) in ok and n.op == "r":
                        n.set(L[0].e.copy())
                        for t in s.trees():
                            self.tidy(t)
                        ch = True
        return ch

    def readdress(self):
        """an access at a variable that is itself a sum with an index: the compiler put the sum into the access"""
        ch = False
        for w, D in list(self.dfn.items()):
            if len(D) != 1 or w in self.pweb or D[0][2].e.op != "ea" or D[0][2].e.a[1] is None or D[0][2].e.x[2] or \
                    D[0][2].e.x[3] is not None:
                continue
            i0, p0, s = D[0]
            e = s.e
            rg = {n.x for n in e.walk() if n.op == "r"}
            if any(n.op not in ("r", "ea", "b", "cv", "c") for n in e.walk()):
                continue
            kill = {id(q) for r in rg for _i, _p, q in self.dfn.get(r, [])}
            ok = self.holds({id(s)}, kill)
            for i in self.order:
                for p, q in enumerate(self.B[i].S):
                    if q is s or (i, p) not in ok:
                        continue
                    for n in q.nodes():
                        if n.op == "m" and n.a[1] is not None and n.x[0] == e.x[0] and not n.x[2] and n.x[3] is None and \
                                repr(n.a[0]) == repr(e.a[0]) and repr(n.a[1]) == repr(e.a[1]):
                            n.a, n.x = [N("r", (), e.T, w), None], (0, n.x[1] - e.x[1], None, None)
                            ch = True
        return ch

    def back(self):
        """a value copied into a variable as soon as it is made: whoever reads the value while the two are equal reads
        the variable (the compiler goes the other way: a copy is put through to the register it came from)"""
        P_ = {}
        for w, D in self.dfn.items():
            for _i, _p, s in D:
                if s.e.op == "r" and s.e.x != w and self.size.get(w) == self.size.get(s.e.x):
                    P_.setdefault(frozenset((w, s.e.x)), []).append(s)
        for pr, G in P_.items():
            for R in sorted(pr):
                W = next(x for x in pr if x != R)
                gen = {id(s) for s in G}
                U = [u for u in self.use.get(R, []) if id(u[2]) not in gen]
                if R in self.pweb or not U or not any(s.d == W for s in G):
                    continue
                kill = {id(s) for x in pr for _i, _p, s in self.dfn.get(x, []) if id(s) not in gen}
                ok = self.holds(gen, kill)
                if not all((i, p) in ok for i, p, _s, _n in U):
                    continue
                for _i, _p, _s, n in U:
                    n.x = W
                self.apart(R, G)
                return True
        return False

    def apart(self, R, G):
        """R is read by the copies G alone: every copy with a definition in front of it gets a variable of its own"""
        for i in self.order:
            d = None
            for s in self.B[i].S:
                if s in G and s.e.op == "r" and s.e.x == R and d is not None and len(self.dfn.get(R, [])) > 1:
                    w = max(self.size) + 1
                    for t in (self.size, self.cls, self.xmm, self.kind):
                        if R in t:
                            t[w] = t[R]
                    if R in getattr(self, "ptr", ()):
                        self.ptr.add(w)
                    d.d = s.e.x = w
                    d = None
                elif s.kind == "def" and s.d == R:
                    d = s
                elif any(n.op == "r" and n.x == R for n in s.nodes()):
                    d = None

    def inloop(self, i):
        if i not in self._loop:
            seen, todo = set(), list(self.B[i].succ)
            while todo:
                j = todo.pop()
                if j not in seen:
                    seen.add(j)
                    todo += self.B[j].succ
            self._loop[i] = i in seen
        return self._loop[i]

    def drop(self, s):
        for i in self.order:
            L = self.B[i].S
            for p, q in enumerate(L):
                if q is s:
                    del L[p]
                    return

    @staticmethod
    def overlap(a, b):
        """may two memory nodes overlap?  one base: compare the ranges; two named objects never overlap"""
        (s1, d1, v1, f1), (s2, d2, v2, f2) = a.x, b.x
        n1, n2 = a.T[1], b.T[1]
        if a.a[1] is not None or b.a[1] is not None:
            if (v1 or f1 is not None) and (v2 or f2 is not None) and (v1 is None) != (v2 is None):
                return False
            return True
        if a.a[0] is None and b.a[0] is None:
            if v1 and v2:
                return v1 < v2 + n2 and v2 < v1 + n1
            if f1 is not None and f2 is not None:
                return f1 < f2 + n2 and f2 < f1 + n1
            return False
        if a.a[0] is not None and b.a[0] is not None and repr(a.a[0]) == repr(b.a[0]):
            return d1 < d2 + n2 and d2 < d1 + n1
        return True

    def alias(self, a, b):
        """may two memory nodes overlap?  Nothing else lies in the place for the returned object (slotof)"""
        if self.udt is not None and self.slotted(a) != self.slotted(b):
            return False
        return self.overlap(a, b)

    def slotted(self, m):
        return any(self.fromslot(x) for x in m.a if x is not None)

    def fromslot(self, n):
        """does the address n come from the pointer handed back?"""
        if n.op == "r":
            return n.x in self.udtw
        return n.op not in ("m", "call", "in") and any(self.fromslot(x) for x in n.a if x is not None)

    def kept_safe(self, s):
        """does the statement use the pointer handed back only as an address or in a compare?  Any other use (an argument, a stored value)
        takes the property away: WpaBUProcessUses 1010dbb0, WpaBUTupUsedInRestrictSafeContextOnly 1010e6a0"""
        def ok(n, c):
            if n is None:
                return True
            if n.op == "r":
                return c or n.x not in self.udtw
            if n.op in ("m", "cmp"):
                c = True
            elif not (n.op == "ea" or n.op == "cv" and n.T[1] == 8 or n.op == "b" and n.x in (ADD, SUB)):
                c = False
            return all(ok(x, c) for x in n.a)
        if s.kind == "store" and not ok(s.d, False):
            return False
        return ok(s.e, s.kind == "ret" or s.kind == "def" and s.d in self.udtw)

    def slotof(self):
        """the pointer parameter every way hands back: the place for an object returned by value.  WpaIsRestrictByDesignParam 101976c0
        (WpaBottomUpLocalProcessFunc 1010daf0) takes the parameter called __$ReturnUdt (EntryHasReturnUDT 10095c30: one of the first two) as unaliased, as it
        does with a `__restrict` one; ComputeSymPointsAtSets 100708f0 then gives it an object of its own.  The bytes only show that the pointer comes
        back, and `return this` looks the same: the second parameter is taken for it (a member function), the first one only as a choice"""
        self.udt, self.udtw, self.udtax, h = None, set(), (), self.opts.get("slot") or "1"
        R = [x.e for i in self.order for x in self.B[i].S if x.kind == "ret"]
        if not R or any(e is None for e in R):
            return
        for k, w in enumerate(self.pweb[:2]):
            if w not in self.dfn and all(self.strip(e) == w for e in R):
                self.udtax = ("", "0" if k else "01")
                if str(k) not in h:
                    return
                self.udt, self.udtw = w, {w}
                D = [x for i in self.order for x in self.B[i].S if x.kind == "def" and x.e is not None]
                new = True
                while new:
                    new = {x.d for x in D if x.d not in self.udtw and self.fromslot(x.e)}
                    self.udtw |= new
                if not all(self.kept_safe(x) for i in self.order for x in self.B[i].S):
                    self.udt, self.udtw, self.udtax = None, set(), ()
                return

    def moves(self, e, S, i, j):
        """may the evaluation of e go from behind statement i to statement j of one block?"""
        rd = {n.x for n in e.walk() if n.op == "r"}
        ms = [n for n in e.walk() if n.op == "m"]
        call = self.effect(e)
        for s in S[i + 1:j]:
            if s.kind == "def" and s.d in rd:
                return False
            eff = self.effect(s.e) if s.e is not None else False
            if s.kind == "store" and (call or any(self.alias(s.d, m) for m in ms)) or self.kept_in(e, s):
                return False
            if eff and (call or ms):
                return False
            if call and any(n.op == "m" for n in s.nodes()):
                return False
        return True

    def inorder(self, q, n, e):
        """does the compiler evaluate e, written in the place n of statement q, in front of the calls (and, when e is a call,
        of the reads) that q holds already?  Arguments go from the last to the first, one that is a plain place in memory is
        read at the call itself; the vtable pointer goes before the arguments, a function pointer after them; of two operands
        the one with the call goes first, of two calls the left one; a store's value goes before its address"""
        call = self.effect(e)

        def reads(t):
            return any(m.op == "m" for m in t.walk())

        def calls(t):
            return sum(m.op == "call" for m in t.walk())

        def path(t):
            if t is n:
                return []
            for i, a in enumerate(t.a):
                L = path(a) if a is not None else None
                if L is not None:
                    return [(t, i)] + L
            return None
        if not call and not reads(e):
            return True
        for t in q.trees():
            L = path(t)
            if L is None:
                continue
            if q.kind == "store":
                o = q.e if t is q.d else q.d
                if self.effect(o) and not (t is q.d and (call or any(repr(m) == repr(q.d) for m in q.e.walk()))):
                    return False
            for A, i in L:
                for j, c in enumerate(A.a):
                    if j == i or c is None:
                        continue
                    X, M = self.effect(c), call and reads(c)
                    if not X and not M:
                        continue
                    if A.op != "call":
                        if X and not (call and i < j and calls(e) >= calls(c)):
                            return False
                    elif A.x["t"] is None and i == 0:
                        if X and (A.a[0].op != "m" or n is A.a[0]):
                            return False
                    elif A.x["t"] is None and j == 0:
                        if X or c.op == "m" and any(b is not None and reads(b) for b in c.a):
                            return False
                    elif X and (i < j or n is A.a[i] and e.op == "m"):
                        return False
                    elif not X and i < j and (c.op != "m" or any(b is not None and reads(b) for b in c.a)):
                        return False
        return True

    def fold(self):
        """a value with one reader in its block goes back to the reader"""
        ch = False
        for i in self.order:
            S = self.B[i].S
            p = 0
            while p < len(S):
                s = S[p]
                p += 1
                if s.kind != "def" or s.d in self.pweb:
                    continue
                U = self.use.get(s.d, [])
                if len(self.dfn.get(s.d, [])) != 1 or len(U) != 1 or U[0][0] != i:
                    continue
                q, n = U[0][2], U[0][3]
                j = next((j for j in range(p, len(S)) if S[j] is q), None)
                if j is None or not self.moves(s.e, S, p - 1, j) or not self.inorder(q, n, s.e):
                    continue
                if q.kind == "store" and n is q.e and self.opts.get("rank") != "0" and s.k in self.valuefirst():
                    self.ranks += 1
                    continue
                if s.d in self.twob or self.unfolded(s, q, n):
                    continue
                if s.e.op == "in" and s.e.x.startswith("_Inter"):
                    self.sides += 1
                    half = "ExchangeAdd" in s.e.x and any(
                        m.op == "b" and m.x in (ADD, SUB) and m.a[0] is n and m.a[1].op == s.e.a[1].op == "c" and
                        abs(m.a[1].x) == 1 and s.e.a[1].x == (m.a[1].x if m.x == ADD else -m.a[1].x) for m in q.nodes())
                    if not half and self.opts.get("res") != "fold":
                        continue
                c = n.T[0]
                n.set(s.e)
                if c in (1, 2) and n.T[0] == 0:               # the reader shows the signedness
                    n.T = (c, n.T[1])
                for t in q.trees():
                    self.tidy(t)
                p -= 1
                del S[p]
                ch = True
                self.scan()
        return ch

    def unfolded(self, s, q, n):
        """`lea r,[b+i*S+C]` whose only reader is the base of a memory operand: GoptSingleUseCopyProp 1010c770 and AddrModes
        10062620 would have put the address into the operand.  They did not: the value had a second reader then (a test of
        the pointer that went later), so it was a variable of its own"""
        x = self.ins[s.k] if s.k is not None and s.k < len(self.ins) else None
        if x is None or x.mn != "lea" or not x.ops[1].index or not x.ops[1].base or s.e.op not in ("ea", "b") or \
                self.opts.get("unf") == "0" or q.k is None or s.d in self.pweb:
            return False
        m = next((m for m in q.nodes() if m.op == "m" and m.a[0] is n), None)
        if m is None or m.a[1] is not None:
            return False
        self.unf.add(s.d)
        return True

    def zerostores(self):
        """{instruction: size} of the stores `mov [m],r` of a zero made by `xor r,r` that would hold the constant themselves:
        CmdIdentifyImmedCandidates 10067bc0 takes the constants of operations of 4 and 8 bytes only, and a register pays from two
        stores on (a word always goes through a register, bytes follow one that is there).  A register for one store, or for
        bytes alone, is the operand CgiMemset 10153e30 made (memset, or a value T() of a struct)"""
        out = {}
        for b in self.fn.blocks:
            for k in range(b.start, b.end):
                x = self.ins[k]
                if x.mn != "xor" or len(x.ops) != 2 or x.ops[0].k != "r" or x.ops[1].k != "r" or x.ops[0].reg != x.ops[1].reg:
                    continue
                r, S, ok = x.ops[0].reg, [], False
                if r in SAVED:                                # a variable that is zero on this way
                    continue
                for j in range(k + 1, b.end):
                    y = self.ins[j]
                    if self.fn.eh and self.fn.eh.get("cell", {}).get(j, ("",))[0] == r:
                        S.append((j, self.fn.eh["cell"][j][1]))    # (a cell of the compiler, taken out of the list)
                        continue
                    if y.mn == "ret":
                        ok = r != "rax"
                        break
                    if y.mn == "call":
                        ok = r in ("rax", "r10", "r11")
                        break
                    R = [o for o in y.ops if o.k == "r" and o.reg == r or o.k == "m" and r in (o.base, o.index)]
                    if not R:
                        continue
                    if y.mn == "mov" and y.ops[0].k == "m" and y.ops[1].k == "r" and y.ops[1].reg == r and r not in (y.ops[0].base, y.ops[0].index):
                        S.append((j, y.ops[1].w // 8))
                        continue
                    ok = y.ops[0].k == "r" and y.ops[0].reg == r and y.mn in ("mov", "lea", "movzx", "movsx", "movsxd") and \
                        not any(o.k == "r" and o.reg == r or o.k == "m" and r in (o.base, o.index) for o in y.ops[1:]) or \
                        y.mn == "xor" and len(R) == 2
                    break
                if ok and S and (len(S) == 1 and S[0][1] != 2 or all(n == 1 for _j, n in S)):
                    out.update(S)
        return out

    def cleared(self):
        self.clears = 0
        if self.opts.get("mset") == "0":
            return
        Z = self.zerostores()
        for i in self.order if Z else ():
            for s in self.B[i].S:
                n = Z.get(s.k)
                if s.kind != "store" or n is None or s.x == "vol" or s.e.op != "c" or s.e.x or s.d.T[1] != n or \
                        s.d.op != "m" or s.d.x[3] is not None and (s.d.x[3] in self.wonly or not self.seen(s.d.x[3])):
                    continue
                a = address(N("ea", s.d.a, (0, 8), s.d.x)) if s.d.x[3] is None else N("sa", (), (1, 8), s.d.x[3])
                s.kind, s.e, s.d = "eff", N("in", [a, C(0, 4), C(n, 8)], (8, 0), "memset"), None
                self.clears += 1

    def compared(self):
        """two places compared for equality: `==` keeps the left one in memory and loads the right one (`mov r, [B]; cmp [A], r`).
        The pieces of a memcmp with a constant length (CgiMemcmpUnroll 1014f260, at most three, 8 / 4 / 2 / 1 bytes) load the
        left one instead: `mov r, [A]; cmp r, [B]`, r a temporary nobody else reads"""
        self.memcmps = 0
        if self.opts.get("mcmp") == "0":
            return
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes() if s.k is not None and s.k < len(self.ins) else ():
                    if n.op != "cmp" or n.x not in (1, 2) or n.a[0].op != "m" or n.a[1].op != "m" or n.T[0] == 5 or \
                            n.a[0].T[1] != n.a[1].T[1] or n.a[0].T[0] == 5 or n.a[0].T[1] not in (1, 2, 4, 8):
                        continue
                    b = self.B0[self.blk[s.k]]
                    c = next((k for k in range(min(s.k, b.end - 1), b.start - 1, -1) if self.ins[k].mn == "cmp"), None)
                    if c is None or self.ins[c].ops[0].k != "r" or self.ins[c].ops[1].k != "m" or \
                            self.ins[c].ops[0].w != 8 * n.a[0].T[1]:
                        continue
                    A = [address(N("ea", m.a, (0, 8), m.x)) if m.x[3] is None else
                         N("sa" if m.a[1] is None else "ea", () if m.a[1] is None else m.a, (1, 8), m.x[3] if m.a[1] is None else m.x) for m in n.a]
                    n.set(N("cmp", [N("in", A + [C(n.a[0].T[1], 8)], (1, 4), "memcmp"), C(0, 4)], (1, 4), n.x))
                    self.memcmps += 1

    def seen(self, o):
        """is the address of the own object at o taken somewhere?"""
        return any(n.op == "sa" and n.x == o for i in self.order for s in self.B[i].S for n in s.nodes())

    def topbits(self, n, i, p, depth=0):
        """how many low bits of an integer value can be set, as SizeOpt knows it: operations of the statement itself and
        temporaries made in the same block"""
        full = 8 * n.T[1]
        if n.op == "c":
            return n.x.bit_length() if n.x >= 0 else full
        if n.op == "bool":
            return 1
        if n.op == "cv" and n.a[0].T[0] == 2 and n.a[0].T[1] < n.T[1]:
            return self.topbits(n.a[0], i, p, depth + 1)
        if n.op == "b" and n.x == AND:
            return min(self.topbits(q, i, p, depth + 1) for q in n.a)
        if n.op == "b" and n.x in (OR, XOR):
            return max(self.topbits(q, i, p, depth + 1) for q in n.a)
        if n.op == "b" and n.x == SHR and n.T[0] == 2 and n.a[1].op == "c":
            return max(self.topbits(n.a[0], i, p, depth + 1) - n.a[1].x, 1)
        if n.op == "r" and depth < 4:
            D = self.dfn.get(n.x, [])
            if len(D) == 1 and D[0][0] == i and D[0][1] < p and D[0][2].e.T[1] == n.T[1]:
                return self.topbits(D[0][2].e, i, D[0][1], depth + 1)
        return full

    def squeezed(self):
        """a compare of bytes whose operand was made as 4 bytes: SzoResizeCmp 10142bc0 cuts the compare down when both sides have no
        more than 7 bits (8 for == != and the unsigned relations: SzoUnsignedCC 101aa370), while the operation that made the value keeps its width
        (SmdResizeWorthIt 10142330: an `and` is cut only in front of a compare with 0 or with its own single bit)"""
        self.squeezes = 0
        if self.opts.get("sqz") == "0":
            return
        for i in self.order:
            for p, s in enumerate(self.B[i].S):
                for n in s.nodes():
                    if n.op != "cmp" or n.T[0] == 5 or n.T[1] != 1:
                        continue
                    top, W = 7 if n.T[0] == 1 else 8, []
                    for q in n.a:
                        if q.op == "c":
                            v = q.x & 255
                            W.append((v, None) if v.bit_length() <= top else None)
                        elif q.op == "cv" and q.a[0].T[0] in (0, 1, 2) and q.a[0].T[1] in (4, 8) and self.topbits(q.a[0], i, p) <= top:
                            W.append((None, q.a[0]))
                        else:
                            W.append(None)
                    if None in W or all(q[1] is None for q in W) or len({q[1].T[1] for q in W if q[1] is not None}) > 1:
                        continue
                    z = next(q[1].T[1] for q in W if q[1] is not None)
                    n.a = [N("c", (), (n.T[0], z), v) if q is None else q for v, q in W]
                    n.T = (n.T[0], z)
                    self.squeezes += 1

    def widened(self):
        """`xor eax,eax; cmp ..; setcc al; ret`: the register is cleared for a result that is widened to int (`return a == b`
        in C++ is made as int); a byte result has no use for it.  The text writes the way over int down"""
        self.wides = 0
        if self.opts.get("wide") == "0":
            return
        for i in self.order:
            for s in self.B[i].S:
                if s.kind != "ret" or s.e is None or s.e.T[1] != 1 or s.k is None:
                    continue
                e = s.e
                while e.op in ("cv", "bits") and e.a[0].T[1] == 1:
                    e = e.a[0]
                if e.op not in ("bool", "cmp"):
                    continue
                k, st = s.k - 1, 0
                while k >= self.B0[self.blk[s.k]].start and st < 3:
                    x = self.ins[k]
                    o = x.ops[0] if x.ops else None
                    if x.mn == "call":
                        break
                    if o is not None and o.k == "r" and o.reg == "rax":
                        if st == 0 and x.mn.startswith("set"):
                            st = 1
                        elif st == 1:
                            st = 3 if x.mn == "xor" and x.ops[1].k == "r" and x.ops[1].reg == "rax" else 4
                        elif st == 0:
                            break
                    k -= 1
                if st == 3:
                    s.e = N("cv", [N("cv", [s.e], (1, 4))], (s.e.T[0] or 2, 1))        # (the text gets the type bool: rckeep.truth)
                    self.wides += 1

    def hold(self):
        """a second reader for the variables that keep an address: `v = v ? v : v` (28.2)"""
        self.held = 0
        for i in self.order:
            S = self.B[i].S
            for p in range(len(S) - 1, -1, -1):
                s = S[p]
                if s.kind == "def" and (s.d in self.unf or s.d in self.twob) and len(self.dfn.get(s.d, [])) == 1 and \
                        len(self.use.get(s.d, [])) == 1:
                    def v(w=s.d, T=s.e.T):
                        return N("r", (), T, w)
                    g = s.e.T[1] if s.d in self.twob else 8
                    S.insert(p + 1, St("def", s.d, N("sel", [N("cmp", [v(), C(0, g)], (2, g), 2), v(), v()], s.e.T), s.k))
                    self.held += 1

    def flagfold(self):
        """the comparison goes to the jumps and choices that read it, operands in memory first into a variable"""
        for w, D in list(self.dfn.items()):
            if D[0][2].e.op != "fl":
                continue
            if len(D) > 1:
                raise Unsupported("flags from two places")
            i, p, s = D[0]
            U = self.use.get(w, [])
            for u in U:
                S = self.B[i].S
                j = next((j for j in range(len(S)) if S[j] is u[2]), None) if u[0] == i else None
                if len(U) == 1 and j is not None and self.moves(s.e, S, p, j):
                    continue
                self.keep(s, i)
                break
            for u in U:
                u[3].set(s.e.copy())
                for t in u[2].trees():
                    self.tidy(t)
            self.drop(s)
            return True
        return False

    def keep(self, s, i):
        """operands of the comparison s that may change before it is read get variables of their own"""
        for n in s.e.a:
            if n.op in ("c", "f", "ga", "sa", "fn") or n.op == "r" and len(self.dfn.get(n.x, [])) + (n.x in self.pweb) <= 1:
                continue
            w = self.new(n.T)
            S = self.B[i].S
            S.insert(S.index(s), St("def", w, n.copy(), s.k))
            n.set(N("r", (), n.T, w))

    def new(self, T):
        w = max(self.size) + 1
        self.size[w], self.cls[w], self.W[w] = T[1], T[0], []
        return w

    def settle(self):
        self._loop = {}
        for _ in range(2000):
            self.scan()
            if self.dead():
                continue
            if self.through() or self.steady():
                continue
            if self.late and (self.consts() or self.readdress()):
                continue
            if self.opts.get("back") != "0" and self.back():
                self.backs += 1
                continue
            self.slotof()
            if self.fold():
                continue
            if self.flagfold():
                continue
            break

    def noprefetch(self):
        """CgiAddPrefetchWForLockCmpXchg puts a prefetchw in front of a loop that loads a place and exchanges it"""
        X = {repr(n.a[0]) for i in self.order for s in self.B[i].S for n in s.nodes()
             if n.op == "in" and n.x.startswith("_InterlockedCompareExchange")}
        for i in self.order:
            self.B[i].S = [s for s in self.B[i].S if not (s.kind == "eff" and s.e.op == "in" and s.e.x == "_m_prefetchw"
                                                          and repr(s.e.a[0]) in X)]

    # ---- divisions by a constant
    def divs(self):
        """multiplications that stand for x / C and x % C (MsSignedDivide, MsUnsignedDivide)"""
        def high(n, one):
            """(x, multiplier, signed) of the high half of a multiplication by a constant"""
            if n.op == "r" and n.x in one:
                n = one[n.x].e
            if n.op == "in" and n.x == "mulhi":
                for m, x in (n.a, n.a[::-1]):
                    if m.op == "c":
                        return x, m.x, n.T[0] == 1
            return None

        def shr(n, cls):
            """(value, count) of a right shift; count 0: the value itself"""
            if n.op == "b" and n.x == SHR and n.a[1].op == "c" and n.T[0] == cls:
                return n.a[0], n.a[1].x
            return n, 0

        def core(n, one):
            """signed quotient before the sign is added -> (x, divisor)"""
            q, s = shr(n, 1)
            h, add, y = high(q, one), False, None
            if h is None and q.op == "b" and q.x in (ADD, SUB):
                for a, b in (q.a, q.a[::-1]) if q.x == ADD else (q.a,):
                    h = high(a, one)
                    if h is not None:
                        add, y = True, b
                        break
            if h is None or not h[2]:
                return None
            x, m, _s = h
            bits = 8 * n.T[1]
            M = sx(m, n.T[1])
            if add and (bare(y) != bare(x) or (q.x == ADD) != (M < 0)):
                return None
            d = divisor(M, s, add, bits, True)
            return None if d is None else (x, d)

        def step():
            self.scan()
            one = {w: D[0][2] for w, D in self.dfn.items() if len(D) == 1 and w not in self.pweb}
            for i in self.order:
                for s in self.B[i].S:
                    for n in s.nodes():
                        if n.op != "b":
                            continue
                        bits = 8 * n.T[1]
                        if n.x == ADD:                         # signed: q + (q >> 31)
                            for a, b in (n.a, n.a[::-1]):
                                v, c = shr(b, 2)
                                if c != bits - 1 or bare(v) != bare(a):
                                    continue
                                w = a.x if a.op == "r" and a.x in one and len(self.use.get(a.x, ())) == 2 else None
                                r = core(one[w].e if w is not None else a, one)
                                if r is None:
                                    continue
                                q = B(DIV, r[0].copy(), C(r[1], n.T[1]), n.T[1], 1)
                                if w is not None:
                                    one[w].e = q
                                    n.set(a.copy())
                                else:
                                    n.set(q)
                                return True
                        v, c = shr(n, 2)
                        if n.x == SHR and n.T[0] == 2 and v.op == "b" and v.x == ADD:      # unsigned, 33-bit multiplier
                            for a, b in (v.a, v.a[::-1]):
                                z, one_ = shr(a, 2)
                                h = high(b, one)
                                if h is None or h[2] or one_ != 1 or z.op != "b" or z.x != SUB or \
                                        bare(z.a[1]) != bare(b) or bare(z.a[0]) != bare(h[0]):
                                    continue
                                d = divisor(h[1] & (1 << bits) - 1, c + 1, True, bits, False)
                                if d is not None:
                                    n.set(B(DIV, z.a[0].copy(), C(d, n.T[1]), n.T[1], 2))
                                    return True
                        if n.x == SUB and n.a[1].op == "b" and n.a[1].x == MUL:              # x - x / C * C
                            for a, b in (n.a[1].a, n.a[1].a[::-1]):
                                q = one[a.x].e if a.op == "r" and a.x in one else a
                                if q.op == "b" and q.x == DIV and b.op == "c" and q.a[1].op == "c" and q.a[1].x == b.x and \
                                        bare(q.a[0]) == bare(n.a[0]):
                                    n.set(B(REM, q.a[0].copy(), q.a[1].copy(), n.T[1], q.T[0]))
                                    return True
                    for n in s.nodes():                       # unsigned: high half, shifted or not
                        v, c = shr(n, 2)
                        if v.op == "in" and v.x == "mulhi" and v.T[0] == 2:
                            x, m, _s = high(v, {})  if high(v, {}) else (None, None, None)
                            if x is None or n is v and self.shifted(s, v):
                                continue
                            d = divisor(m & (1 << 8 * v.T[1]) - 1, c, False, 8 * v.T[1], False)
                            if d is not None:
                                n.set(B(DIV, x.copy(), C(d, v.T[1]), v.T[1], 2))
                                return True
            return False
        if not any(n.op == "in" and n.x == "mulhi" for i in self.order for s in self.B[i].S for n in s.nodes()):
            return
        for _ in range(200):
            if not step():
                break
        self.settle()

    @staticmethod
    def shifted(s, v):
        """whether the high half v is shifted right where it stands"""
        return any(n.op == "b" and n.x == SHR and n.a[0] is v for n in s.nodes())

    # ---- merged forms
    def barred(self, body):
        """does the loop hold a change of the exception state?  LgFindTryInLoop 10197380 marks it, LgFindLoops 10072360 the loops
        around it as well: such a loop is not turned round (LgZtripTest1 100496c0) and gets no loop optimization
        (GoptOptimizeLoopHelper 1015c4c0: no code motion, no induction variables, no scalar replacement)"""
        return bool(self.fn.eh) and any(t.kind == "eff" and t.e.op == "call" and (t.e.x["t"] or 0) & ~0xff == 0xe000 for y in body for t in self.B[y].S)

    def promoted(self, how):
        """a place in memory that a loop reads and writes and that stood in a register R meanwhile (LoptScalarReplace 1015a0d0): a
        load in front of the loop, R wherever the place is read, and each store as `R = value; place = R` (it stays in the loop
        when something else there may read the place, otherwise it stands behind the loop).  The mark is the copy: the value is used
        on its own besides R, a variable of the source would be one register.  -> number of such places; how: "" those with the
        mark are places again, "1" all, "0" none"""
        LP, _dom = self.loops({i: self.goes(i) for i in self.order})
        n, done = 0, set()

        def root(w):
            for _ in range(8):
                D = self.dfn.get(w, ())
                if len(D) != 1 or D[0][2].kind != "def" or D[0][2].e.op != "r" or D[0][2].e.T[1] != 8 or \
                        len(self.dfn.get(D[0][2].e.x, ())) > (0 if D[0][2].e.x in self.pweb else 1):
                    break
                w = D[0][2].e.x
            return w

        def key(m):
            if any(c is not None and c.op != "r" for c in m.a):
                return None
            return tuple(root(c.x) if c is not None else None for c in m.a), m.x, m.T[1]

        def read(m, T):
            q = m.copy()
            q.T = T
            return q
        for h, L in sorted(LP.items(), key=lambda x: len(x[1])):
            for i in [i for i in self.order if i in L] if not self.barred(L) else ():
                for s in list(self.B[i].S):
                    if s.kind != "store" or s.e.op != "r" or s.d.op != "m" or s.e.T[1] != s.d.T[1] or s.e.x in self.pweb or s.e.x in done:
                        continue
                    v, m, k = s.e.x, s.d, key(s.d)
                    if k is None or any(self.B[j].S and d in {x.d for x in self.B[j].S if x.kind == "def"} for d in k[0] if d is not None for j in L):
                        continue
                    D = self.dfn.get(v, ())
                    if not any(j not in L for j, _p, _q in D) or not any(j in L for j, _p, _q in D):
                        continue
                    pair, ok = [], True
                    for j, p0, q in D:
                        S = self.B[j].S
                        if j not in L:                        # the load in front of the loop
                            ok &= q.kind == "def" and q.e.op == "m" and key(q.e) == k
                            continue
                        z = next((z for z in range(p0 + 1, len(S)) if S[z].kind == "store" and S[z].e.op == "r" and S[z].e.x == v and
                                  key(S[z].d) == k), None)
                        ok &= z is not None and q.kind == "def" and not self.effect(q.e) and not any(
                            t.kind == "store" and self.alias(t.d, m) or t.e is not None and self.effect(t.e) or t.kind == "def" and t.d == v
                            for t in S[p0 + 1:z])
                        if not ok:
                            break
                        pair.append((j, q, S[z]))
                    mine = {id(z) for _j, _q, z in pair}
                    if not ok or any(id(t) not in mine and (t.kind == "store" and self.alias(t.d, m) or t.e is not None and self.effect(t.e))
                                     for j in L for t in self.B[j].S):
                        continue
                    back = {j: list(self.B[j].S) for j, _q, _z in pair}
                    for j, q, z in pair:                      # the scheduler put the store later: it stood right behind the copy
                        S = self.B[j].S
                        p0, p1 = next(p for p, t in enumerate(S) if t is q), next(p for p, t in enumerate(S) if t is z)
                        if not any(t.kind != "def" or t.d in [c.x for c in z.d.a if c is not None] or
                                   any(r.op == "m" and self.alias(r, m) for r in t.nodes()) for t in S[p0 + 1:p1]):
                            self.B[j].S = S[:p0 + 1] + [z] + S[p0 + 1:p1] + S[p1 + 1:]
                    self.scan()
                    D = self.dfn[v]

                    def leave():
                        for j, S in back.items():
                            self.B[j].S = S
                        self.scan()
                    gen = {id(q) for j, _p, q in D if j not in L} | mine
                    kill = {id(q) for _j, q, _z in pair} | {id(t) for j in self.order for t in self.B[j].S if id(t) not in gen and (
                        t.kind == "store" and self.alias(t.d, m) or t.e is not None and self.effect(t.e))}
                    same = self.holds(gen, kill)
                    # R itself: read as the place where both agree, between the copy and its store as the value
                    U, late = [], {}
                    for j, p0, t, r in self.use.get(v, ()):
                        if id(t) in mine and r is t.e:
                            continue
                        (U if (j, p0) in same and r.T[1] == m.T[1] else late.setdefault("no", [])).append((j, p0, t, r))
                    if any(j in L for j, _p, _t, _r in late.get("no", ())):
                        leave()
                        continue
                    mark = False
                    for j, q, z in pair:
                        if q.e.op == "r" and len(self.dfn.get(q.e.x, ())) == 1 and any(t is not q for _j, _p, t, _r in self.use.get(q.e.x, ())):
                            mark = True
                    if not mark and (how != "1" or not U):
                        n += bool(U) and how != "0"
                        leave()
                        continue
                    n += 1
                    done.add(v)
                    if how == "0":
                        leave()
                        continue
                    for j, q, z in pair:
                        if q.e.op == "r" and len(self.dfn.get(q.e.x, ())) == 1:   # the value used on its own behind the store: the place read again
                            x = q.e.x
                            w = self.holds({id(z)}, kill | {id(t) for _j, _p, t in self.dfn[x]} | (gen - {id(z)}))
                            for j2, p2, t, r in list(self.use.get(x, ())):
                                if t is not q and (j2, p2) in w and r.T[1] == m.T[1]:
                                    r.set(read(m, r.T))
                        z.e = q.e
                        self.B[j].S = [t for t in self.B[j].S if t is not q]
                    for _j, _p, _t, r in U:
                        r.set(read(m, r.T))
                    if not late:
                        for j, _p, q in D:
                            if j not in L:
                                self.B[j].S = [t for t in self.B[j].S if t is not q]
                    self.scan()
        return n

    def partial(self):
        """an own object's field or a global that stands in a register at a join, read again only at the end of the ways that
        may have changed it: the source reads it once, behind the join; the compiler uses the value the other ways still
        have and puts the reading on the changed ones.  Only for places with a name: what a pointer reaches is simply read
        again at the join (SSA partial availability; probe pre1, rc_passes 32.6)"""
        def place(e):
            while e.op in ("cv", "bits", "unbits") and e.T[1] == e.a[0].T[1]:
                e = e.a[0]
            return e if e.op == "m" and e.a[0] is None and e.a[1] is None and (e.x[2] or e.x[3] is not None) else None

        def over(a, b):
            if (a.a[0] is None) != (b.a[0] is None):
                q, m = (a, b) if a.a[0] is None else (b, a)
                if q.x[3] is not None and m.a[0].op == "r" and m.a[0].x in self.pweb and m.a[0].x not in self.dfn:
                    return False                              # a parameter never points to an own object
            return self.alias(a, b)
        again = True
        while again:
            again = False
            self.scan()
            for j in self.order:
                P = list(dict.fromkeys(p for p in self.B[j].pred if p in self.B))
                if len(P) < 2:
                    continue
                C = {}
                for p in P:
                    S, busy = self.B[p].S, []
                    if len(self.B[p].succ) != 1:
                        continue
                    for t in reversed(S):
                        m = place(t.e) if t.kind == "def" else None
                        if t.kind == "br":
                            break
                        if m is not None and not any(n.op == "r" and n.x == t.d for x in busy for n in x.nodes()) and \
                                not any(x.kind == "def" and x.d == t.d or x.kind == "store" and over(x.d, m) or self.effect(x.e) for x in busy):
                            C.setdefault((t.d, repr(t.e)), []).append((p, t, m))
                        busy.append(t)
                        if t.e is not None and self.effect(t.e):
                            break
                for (v, _r), L in C.items():
                    m, e = L[0][2], L[0][1].e
                    rest = [p for p in P if p not in {x[0] for x in L}]
                    if not rest or v in self.pweb:
                        continue
                    gen, kill = set(), set()
                    for i in self.order:
                        for t in self.B[i].S:
                            if t.kind == "def" and t.d == v:
                                q = place(t.e)
                                (gen if q is not None and repr(t.e) == repr(e) else kill).add(id(t))
                            elif t.kind == "store" and t.e.op == "r" and t.e.x == v and repr(t.d.x) == repr(m.x) and \
                                    t.d.a[0] is None and t.d.a[1] is None and t.d.T[1] == m.T[1]:
                                gen.add(id(t))
                            elif t.kind == "store" and (t.d.op != "m" or over(t.d, m)) or t.e is not None and self.effect(t.e):
                                kill.add(id(t))
                    ok = self.holds(gen, kill, ends=True)
                    if any((p, len(self.B[p].S)) not in ok for p in rest):
                        continue
                    new = St("def", v, e.copy(), L[0][1].k)
                    for p, t, _m in L:
                        self.B[p].S = [x for x in self.B[p].S if x is not t]
                    self.B[j].S.insert(0, new)
                    self.scan()
                    U = self.use.get(v, [])
                    stands = self.holds({id(new)}, {id(x) for _i, _p, x in self.dfn[v] if x is not new})
                    may, work, seen = set(), [(j, 1)], set()  # readers the new reading can reach
                    while work:
                        i, q = work.pop()
                        for z in range(q, len(self.B[i].S)):
                            x = self.B[i].S[z]
                            may |= {id(n) for n in x.nodes() if n.op == "r" and n.x == v}
                            if x.kind == "def" and x.d == v:
                                break
                        else:
                            for y in self.B[i].succ:
                                if y not in seen and y in self.B:
                                    seen.add(y)
                                    work.append((y, 0))
                    if all((i, q) in stands for i, q, _x, n in U if id(n) in may):
                        w = self.new(new.e.T)
                        new.d = w
                        for _i, _q, _x, n in U:
                            if id(n) in may:
                                n.x = w
                    self.parts += 1
                    again = True
                    break
                if again:
                    break
        self.scan()

    def lonely(self):
        """two neighbouring constant stores of one size that PpSsaCombineStores left alone: volatile places.  From each store
        on it looks for the first store of that size less than twice the size away (PpSsaBlockSIMD, 50 instructions of one
        block): that one completes the pair or ends the attempt (another value than a constant, the same place, an 8-byte
        value that is no sign-extended immediate, an access in between: PpSsaDefInRange, PpSsaUseInRange).  A volatile store
        is no candidate"""
        self.volst = 0
        if self.fn.eh or self.opts.get("vol") == "0":
            return
        for i in self.order:
            S = self.B[i].S
            K = [p for p, s in enumerate(S) if s.kind == "store" and s.d.op == "m" and s.d.T[1] in (1, 2, 4) and s.d.T[0] != 5
                 and s.d.x[3] is None and s.d.a[0] is not None]
            key = {p: (repr(S[p].d.a), S[p].d.x[0], S[p].d.x[2], S[p].d.T[1]) for p in K}
            for z, p in enumerate(K):
                s, n = S[p], S[p].d.T[1]
                if s.e.op != "c" or s.x == "vol":
                    continue
                q = next((q for q in K[z + 1:] if key[q] == key[p] and abs(S[q].d.x[1] - s.d.x[1]) < 2 * n), None)
                if q is None or S[q].e.op != "c" or abs(S[q].d.x[1] - s.d.x[1]) != n or \
                        None not in (s.k, S[q].k) and abs(S[q].k - s.k) > 50:
                    continue
                t = S[q]
                lo, hi = (s.e.x, t.e.x) if s.d.x[1] < t.d.x[1] else (t.e.x, s.e.x)
                full = (lo & (1 << 8 * n) - 1) | (hi & (1 << 8 * n) - 1) << 8 * n
                if n == 4 and not -(1 << 31) <= sx(full, 8) < 1 << 31:
                    continue
                if any(u.e is not None and self.effect(u.e) or any(self.alias(m, w) for w in u.nodes() if w.op == "m" for m in (s.d, t.d))
                       for u in S[p + 1:q]):
                    continue
                s.x = t.x = "vol"
                self.volst += 1

    @staticmethod
    def vtab(e):
        """the address of an object or function: a table pointer, never a volatile field"""
        while e.op == "cv":
            e = e.a[0]
        return e.op in ("ga", "fn") or e.op == "ea" and e.a[0] is None and e.a[1] is None

    def overwritten(self):
        """a store that a later store of the same block covers, nothing reading the place in between, is deleted by
        GdfRemoveDeadStores (GdfInstrLiveDead 100a0490: the walk to the covering store ends at a possible use, a call and at
        any volatile access).  One that is still there: the place itself is volatile, or a store between the two is (the
        counter of a base class between two vtable stores)"""
        self.overs = 0
        if self.fn.eh or self.opts.get("over") == "0":
            return
        for i in self.order:
            S = self.B[i].S
            for p, s in enumerate(S):
                if s.kind != "store" or s.d.op != "m" or s.x == "vol" or s.d.T[1] > 8 or s.d.x[3] is not None or s.d.a[0] is None and not s.d.x[2]:
                    continue
                key, lo, hi = (repr(s.d.a), s.d.x[0], s.d.x[2]), s.d.x[1], s.d.x[1] + s.d.T[1]
                regs = {n.x for a in s.d.a if a is not None for n in a.walk() if n.op == "r"}
                for q in range(p + 1, len(S)):
                    t = S[q]
                    if t.k is None or t.kind not in ("store", "def") or t.e is not None and self.effect(t.e) or \
                            any(w.op == "m" and self.alias(s.d, w) for x in ([t.e] if t.e is not None else []) + (t.d.a if t.kind == "store" else []) if x is not None for w in x.walk()) or \
                            t.kind == "def" and t.d in regs or t.x == "vol":
                        break
                    if t.kind == "store" and t.d.op == "m" and (repr(t.d.a), t.d.x[0], t.d.x[2]) == key and \
                            t.d.x[1] <= lo and t.d.x[1] + t.d.T[1] >= hi:
                        M = [u for u in S[p + 1:q] if u.kind == "store" and u.d.op == "m"]
                        for u in (M[:1] if M and self.vtab(s.e) else [s, t]):
                            u.x = "vol"
                        self.overs += 1
                        break

    def unmerge(self):
        """constant stores that were joined (PpSsaCombineStores: two neighbours of one size become one store, in the
        place of the second); bit tests and remainders that would look different had they been written as masks"""
        full = self.opts.get("split") == "1"
        self.wide8 = 0

        def split(s):
            m, e = s.d, s.e
            n = m.T[1]
            sc, disp, va, so = m.x
            x = self.ins[s.k] if s.k is not None and s.k < len(self.ins) else None
            at = (va or 0) + disp if m.a[0] is None else disp
            if e.op != "c" or n not in (2, 4, 8) or so is not None or m.a[1] is not None or m.T[0] == 5:
                return [s]
            imm = n == 2 and x is not None and x.mn == "mov" and x.ops[0].k == "m" and x.ops[0].w == 16 and x.ops[1].k == "i"
            self.wide8 += n == 8
            if not (imm or at % n or full and n == 8):
                return [s]
            h = n // 2
            v = e.x & (1 << 8 * n) - 1
            out = []
            for j in (0, 1):
                w = sx(v >> 8 * h * j & (1 << 8 * h) - 1, h)
                a = (sc, disp, va + h * j, so) if va else (sc, disp + h * j, va, so)
                out += split(St("store", N("m", [y.copy() if y is not None else None for y in m.a], (m.T[0], h), a),
                                N("c", (), (e.T[0], h), w), s.k, s.x))
            return out
        for i in self.order:
            b = self.B[i]
            if self.opts.get("split") != "0":
                b.S = [q for s in b.S for q in (split(s) if s.kind == "store" and s.d.op == "m" else [s])]
            for s in b.S:
                for n in list(s.nodes()):
                    if n.op == "cmp" and n.x in (1, 2) and n.a[1].op == "c" and n.a[1].x == 0:
                        a = n.a[0]
                        if a.op == "b" and a.x == AND and a.T[1] in (2, 4, 8) and a.a[1].op == "c" and 0 < a.a[1].x < 0x80 and \
                                a.a[0].op == "b" and a.a[0].x == SHR and a.a[0].a[1].op == "c":
                            n.set(N("cmp", [B(AND, cv((2, 1), a.a[0]), C(a.a[1].x, 1), 1), C(0, 1)], (n.T[0], 1), n.x))
                    elif n.op == "b" and n.x == AND and n.T[1] == 1 and n.a[1].op == "c" and n.a[0].op == "b" and \
                            n.a[0].x == SHR and n.a[0].T == (2, 1) and n.a[0].a[1].op == "c" and n.a[0].a[0].op == "m":
                        q = n.a[0].a[0]                       # a field of a 2-byte unit: the shift was narrowed (SizeOpt)
                        w = N("m", q.a, (2, 2), q.x)
                        n.set(B(AND, cv((2, 1), B(SHR, w, C(n.a[0].a[1].x, 2), 2, 2)), n.a[1], 1, 2))
        self.scan()

    # ---- returns
    @staticmethod
    def show(x, m):
        """text of a statement with its own variables numbered in the order they appear (m: web -> number, None = shared)"""
        def t(n):
            if n is None:
                return "-"
            if n.op == "r":
                v = m.get(n.x, n.x)
                return "r%s:%s" % (v, n.T)
            x = {k: v for k, v in n.x.items() if k != "k"} if isinstance(n.x, dict) else n.x
            return "%s.%s:%s(%s)" % (n.op, x, n.T, ",".join(map(t, n.a)))
        d = t(x.d) if isinstance(x.d, N) else "w%s" % (m.get(x.d, x.d),) if x.d is not None else ""
        return "%s %s = %s -> %s" % (x.kind, d, t(x.e), x.x)

    def same_tail(self, A, B_):
        """number of statements at the end of both blocks that say the same"""
        best = 0
        for k in range(1, min(len(A), len(B_)) + 1):
            T = []
            for S in (A[-k:], B_[-k:]):
                ids = set(map(id, S))
                m = {}
                for x in S:
                    for w in [x.d] * (x.kind == "def") + [n.x for n in x.nodes() if n.op == "r"]:
                        if w not in m and w not in self.pweb and all(id(q) in ids for _i, _p, q in self.dfn.get(w, [])) and \
                                all(id(q) in ids for _i, _p, q, _n in self.use.get(w, [])):
                            m[w] = "L%d" % len(m)
                T.append([self.show(x, m) for x in S])
            if T[0] == T[1]:
                best = k
            elif k > best + 2:
                break
        return best

    def vtail(self):
        """FgEarlyTailDup 1016b3f0 copies the block in front of the exit behind the ways to it, the register numbers are placed by then:
        a store in both copies that takes its value out of the same register, set to another constant on each way, was one store of
        a variable (a constant that belongs to the store alone stands in the store, NColFoldTooCheap 10066040)"""
        self.vtails, self.vweb = 0, set()
        if self.opts.get("vtail") == "0":
            return
        self.scan()

        def loose(x):
            """the register a store takes its constant from"""
            if x.kind != "store" or x.d.op != "m" or x.e.op != "c" or x.x == "vol" or x.k is None or x.k >= len(self.ins):
                return None
            i = self.ins[x.k]
            return i.ops[1].reg if i.mn == "mov" and len(i.ops) == 2 and i.ops[0].k == "m" and i.ops[1].k == "r" else None
        R = [i for i in self.order if self.B[i].S and self.B[i].S[-1].kind == "ret"]
        for a in R:
            W = [(b, self.B[b].S, 0) for b in R if b > a] + \
                [(b, self.B[b].S, j) for j in R if j != a for b in self.B[j].pred if b not in (a, j) and self.B[b].succ == [j] and self.B[b].S]
            for b, T, j in W:
                A = self.B[a].S
                B_ = T + (self.B[j].S if j else [])
                H = []
                for n in range(1, min(len(A), len(B_)) + 1):
                    x, y = A[-n], B_[-n]
                    r = loose(x)
                    if r is None or r != loose(y) or x.e.x == y.e.x or self.ins[x.k].text != self.ins[y.k].text or x.e.T[1] != y.e.T[1]:
                        continue
                    w = self.new((x.e.T[0], x.e.T[1]))
                    H.append((n, x, y, x.e, y.e, w, r))
                    x.e, y.e = N("r", [], x.e.T, w), N("r", [], x.e.T, w)
                if not H:
                    continue
                k = self.same_tail(A, B_)
                done = [h for h in H if h[0] <= k] if k >= 1 + (j == 0) else []
                for h in H:
                    if h not in done:
                        h[1].e, h[2].e = h[3], h[4]
                for n, x, y, e, g, w, r in done:
                    for S, s, c in ((A, x, e), (T, y, g)):
                        at = self.lastwrite(r, s.k, self.B0[self.blk[s.k]].start)
                        S.insert(len(S) - (k if S is A else k - len(B_) + len(T)), St("def", w, c.copy(), s.k if at is None else at))
                    self.vweb.add(w)
                    self.vtails += 1
                if done:
                    self.scan()
                    return self.vmore()

    def vmore(self):
        n, w = self.vtails, self.vweb
        self.vtail()
        self.vtails, self.vweb = self.vtails + n, self.vweb | w

    def tails(self):
        """the block in front of the exit stands behind every way to it when it is short (FgEarlyTailDup): one again"""
        self.vtail()
        ch = True
        while ch:
            ch = False
            self.scan()
            R = [i for i in self.order if self.B[i].S and self.B[i].S[-1].kind == "ret"]
            for p, a in enumerate(R):
                for b in R[p + 1:]:
                    A, B_ = self.B[a], self.B[b]
                    k = self.same_tail(A.S, B_.S)
                    if k < 2:
                        continue
                    if k == len(B_.S):
                        J = b
                    else:
                        J = max(self.B) + 1
                        q = Blk(J)
                        q.S, q.succ, q.pred, q.term = B_.S[-k:], [], [b], "ret"
                        self.B[J] = q
                        self.order.insert(self.order.index(b) + 1, J)
                        B_.S = B_.S[:-k]
                        B_.succ, B_.term, B_.next = [J], "fall", J
                    A.S = A.S[:-k]
                    A.succ, A.term, A.next = [J], "jmp", J
                    self.B[J].pred.append(a)
                    self.tailed = ch = True
                    break
                if ch:
                    break
        self.latedup()
        self.thread()

    def covers(self, t, s):
        """store t writes every byte of store s"""
        return t.kind == s.kind == "store" and t.d.op == s.d.op == "m" and \
            (repr(t.d.a), t.d.x[0], t.d.x[2], t.d.x[3]) == (repr(s.d.a), s.d.x[0], s.d.x[2], s.d.x[3]) and \
            t.d.x[1] <= s.d.x[1] and t.d.x[1] + t.d.T[1] >= s.d.x[1] + s.d.T[1]

    def latedup(self):
        """the short block in front of the exit is copied behind every way to it after the dead stores went (FgEarlyTailDup
        1016b3f0): a store right in front of such a copy that the copy covers proves that the copy was one block with
        the other way's"""
        self.lated = 0
        how = self.opts.get("late", "")
        if how == "0":
            return
        ch = True
        while ch:
            ch = False
            self.scan()
            R = [i for i in self.order if self.B[i].S and self.B[i].S[-1].kind == "ret"]
            for a in R:
                A = self.B[a]
                for j in R:
                    for b in list(self.B[j].pred) if j != a else ():
                        B_, J = self.B[b], self.B[j]
                        if b == a or b == j or B_.succ != [j] or not B_.S:
                            continue
                        k = self.same_tail(A.S, B_.S + J.S)
                        n = k - len(J.S)
                        if n < 1 or how != "all" and not (k < len(A.S) and any(self.covers(t, A.S[-k - 1]) for t in A.S[-k:])) and \
                                not any(q.op == "r" and q.x in self.vweb for t in A.S[-k:] for q in t.nodes()):
                            continue
                        if n < len(B_.S):
                            c = max(self.B) + 1
                            q = Blk(c)
                            q.S, q.succ, q.pred, q.term, q.next = B_.S[-n:], [j], [b], B_.term, B_.next
                            self.B[c] = q
                            self.order.insert(self.order.index(b) + 1, c)
                            B_.S = B_.S[:-n]
                            B_.succ, B_.term, B_.next = [c], "fall", c
                            J.pred[J.pred.index(b)] = c
                        else:
                            c = b
                        A.S = A.S[:-k]
                        A.succ, A.term, A.next = [c], "jmp", c
                        self.B[c].pred.append(a)
                        self.lated += 1
                        self.tailed = ch = True
                        break
                    if ch:
                        break
                if ch:
                    break

    def thread(self):
        """ways through empty blocks go straight on"""
        for i in list(self.order):
            b = self.B[i]
            if b.S or b.next is None or b.next == i or i == self.order[0]:
                continue
            n = b.next
            for p in list(b.pred):
                P_ = self.B[p]
                if P_.S and P_.S[-1].kind == "br" and P_.S[-1].x == i:
                    P_.S[-1].x = n
                if P_.S and P_.S[-1].kind == "sw":
                    T, d, *V = P_.S[-1].x
                    P_.S[-1].x = ([n if t == i else t for t in T], n if d == i else d, *V)
                if P_.next == i:
                    P_.next = n
                P_.succ = [n if x == i else x for x in P_.succ]
                if p not in self.B[n].pred:
                    self.B[n].pred.append(p)
            if i in self.B[n].pred:
                self.B[n].pred.remove(i)
            self.order.remove(i)
            del self.B[i]

    def goes(self, i):
        """successors of a block: [the next one, jump targets ..]"""
        b = self.B[i]
        out = [] if b.next is None else [b.next]
        for s in b.S:
            if s.kind == "br":
                out.append(s.x)
            elif s.kind == "sw":
                out += [t for t in list(s.x[0]) + [s.x[1]] if t is not None]
        return list(dict.fromkeys(out))

    def link(self, q, w):
        """one step of the chain a small switch becomes: block q ends with the test of (w - d) == 0, w left out for the
        first one.  -> (operand, d, web that holds the difference or None, block of the case, block of the rest)"""
        b = self.B[q]
        s = b.S[-1] if b.S else None
        if s is None or s.kind != "br" or s.e.op != "cmp" or s.e.x not in (1, 2) or s.e.a[1].op != "c" or b.next is None or \
                s.x == b.next or s.e.T[1] not in (4, 8):
            return None
        case, rest = (s.x, b.next) if s.e.x == 1 else (b.next, s.x)
        e, d = s.e.a[0], s.e.a[1].x
        t, D = None, None
        v = self.var(e) if e.op == "r" else None
        if v is not None and d == 0 and len(b.S) > 1 and b.S[-2].kind == "def" and b.S[-2].d == v and \
                (b.S[-2].e.op == "b" and b.S[-2].e.x in (ADD, SUB) and b.S[-2].e.a[1].op == "c" or w is not None):
            t, D = v, b.S[-2]                                 # (a call's result tested in front of the chain is the operand itself)
            e = D.e
        if e.op == "b" and e.x in (ADD, SUB) and e.a[1].op == "c":
            d += e.a[1].x if e.x == SUB else -e.a[1].x
            e = e.a[0]
        elif t is not None:
            return None
        if w is not None and (self.var(e) != w or len(b.S) != (2 if t is not None else 1)):
            return None
        return e, d, t, case, rest

    def wasted(self, j):
        """is nothing read of what instruction j (`dec`, `sub` or `cmp` of a register) leaves, neither the register nor the flags"""
        r, todo, seen = self.ins[j].ops[0].reg, [(self.blk[j], j + 1, self.ins[j].mn != "cmp", True)], set()
        while todo:
            i, k, value, flags = todo.pop()
            b = self.B0[i]
            while k < b.end and (value or flags):
                y = self.ins[k]
                if flags and (y.mn[0] == "j" and y.mn != "jmp" or y.mn.startswith(("set", "cmov")) or y.mn in ("adc", "sbb")) or \
                        value and (r in self.reads(y) or y.mn == "ret" and r == "rax" and self.ret):
                    return False
                flags = flags and (y.mn.startswith("mov") or y.mn in ("lea", "push", "pop", "jmp", "nop", "xchg"))
                value = value and r not in self.written(y) and not (y.mn == "call" and r in VOLATILE)
                k += 1
            if value or flags:
                for q in b.succ:
                    if q in self.B0 and (q, value, flags) not in seen:
                        seen.add((q, value, flags))
                        todo.append((q, self.B0[q].start, value, flags))
        return True

    def chains(self):
        """the compare chain of a small switch: SwMdLowerSubSwitch 10155690 keeps x - (last value) in one register and tests
        it for 0, `dec` or `sub` in between; chosen by SwMdDoCmpAsSub 10165bb0 for ascending single values from 0 on
        when that is shorter than plain compares.  No other source gives differences of differences"""
        for q in list(self.order):
            if q not in self.B:
                continue
            f = self.link(q, None)
            if f is None:
                continue
            e, d, t, case, rest = f
            x, C, Z, at, w = e, [(d, case)], [], q, t
            if w is None:                                     # the first value is 0: x itself is tested
                w = self.var(e)
                if w is None or d != 0:
                    continue
            while rest is not None and rest != q and self.B[rest].pred == [at]:
                g = self.link(rest, w)
                if g is None or g[1] < 0 or w == t and len(self.use.get(w, [])) != 2:
                    break
                Z.append(rest)
                C.append((C[-1][0] + g[1], g[3]))
                at, rest, w, t = rest, g[4], g[2], g[2]
                if w is None:
                    break
            z = self.B[at].S[-1]                              # a case that leads where the rest goes: its jump is gone, the
            j = z.k + 1 if z.e.x == 1 else self.B0[rest].start if rest in self.B0 else len(self.ins)      # `dec` stays
            J = len(C)
            while w is not None or t is not None or len(C) > 1:
                y, o = self.ins[j] if j < len(self.ins) else None, self.ins[z.k - 1].ops
                if y is None or y.mn not in ("dec", "sub", "cmp") or not o or o[0].k != "r" or y.ops[0].k != "r" or \
                        y.ops[0].reg != o[0].reg or y.mn != "dec" and y.ops[1].k != "i" or \
                        any(x_.k == j for i in self.order for x_ in self.B[i].S):
                    break
                C.append((C[-1][0] + (1 if y.mn == "dec" else y.ops[1].val), None))
                j += 1
            while len(C) > J and not self.wasted(j - 1):      # still read: an operation of the rest, no leftover of a test
                C.pop()
                j -= 1
            V, old, score = [v for v, _t in C], 0, 0
            for v in V:                                       # the choice of SwMdDoCmpAsSub
                score += (v - old == 1) + 3 * (not -128 <= v < 128 and -128 <= v - old < 128)
                old = v
            if len(C) < 2 or not score or V != sorted(set(V)) or V[0] < 0 or len(C) > 5 or \
                    w is not None and w == t and len(self.use.get(w, [])) != 1:
                continue
            for i, (v, c) in enumerate(C):
                if c is None:                                 # the same statements as in the rest, once more: merged after
                    n = max(self.B) + 1                       # the last dead `dec` had been looked for
                    r = self.B[rest]
                    self.B[n] = X = Blk(n)
                    X.S = [St(y.kind, y.d.copy() if isinstance(y.d, N) else y.d, y.e.copy() if y.e is not None else None, y.k, y.x)
                           for y in r.S]
                    X.next, X.term = r.next, r.term
                    self.order.insert(self.order.index(rest), n)
                    C[i] = (v, n)
            b = self.B[q]
            k = b.S[-1].k
            del b.S[-1 if f[2] is None else -2:]
            b.S.append(St("sw", None, x.copy(), k, ([t_ for _v, t_ in C], rest, V)))
            b.next, b.term = None, "switch"
            self.order = [i for i in self.order if i not in Z]
            for i in Z:
                del self.B[i]
            for i in self.order:
                self.B[i].succ = self.goes(i)
            for i in self.order:
                self.B[i].pred = [i2 for i2 in self.order if i in self.B[i2].succ]
            self.scan()

    def loops(self, succ):
        """({header: blocks of the loop} of the edges that go back to a block that dominates them, {block: its dominators})"""
        head = self.order[0]
        pred = {}
        for i, L in succ.items():
            for t in L:
                pred.setdefault(t, set()).add(i)
        ids = list(succ)
        dom = {i: set(ids) for i in ids}
        dom[head] = {head}
        ch = True
        while ch:
            ch = False
            for i in ids:
                P = [dom[p] for p in pred.get(i, ())]
                if i != head and P:
                    d = set.intersection(*P) | {i}
                    if d != dom[i]:
                        dom[i], ch = d, True
        out = {}
        for i, L in succ.items():
            for h in L:
                if h in dom[i]:
                    body, todo = out.setdefault(h, {h}), [i]
                    while todo:
                        q = todo.pop()
                        if q not in body:
                            body.add(q)
                            todo += pred.get(q, ())
        return out, dom

    @staticmethod
    def values(e):
        """(x, values) when the comparison e asks for ((x + C) & ~bits) == 0: x is -C plus any part of the bits"""
        if e.op != "cmp" or e.x not in (1, 2) or e.a[1].op != "c" or e.a[1].x or e.a[0].op != "b" or e.a[0].x != AND:
            return None
        m, t = e.a[0].a[1], e.a[0].a[0]
        if m.op != "c" or t.op != "b" or t.x not in (ADD, SUB) or t.a[1].op != "c" or t.T[0] == 5:
            return None
        n = t.T[1]
        top = (1 << 8 * n) - 1
        free, a = ~m.x & top, (t.a[1].x if t.x == SUB else -t.a[1].x) & top
        B = [1 << k for k in range(8 * n) if free >> k & 1]
        if not 1 <= len(B) <= 3 or free == 1:
            return None
        V = [a]
        for b in B:
            V += [v + b & top for v in V]
        return t.a[0], sorted(sx(v, n) for v in V), n

    def bitsets(self):
        """the bit-test pass (btopt 10102b70, once behind the sweeps) looks at a chain of blocks that compare one variable
        with constants and leave it by two ways, works out the set of values of one way and asks for all of them at once.
        Any chain with the same set gives the same code: equality tests one after the other"""
        for i in list(self.order):
            b = self.B[i]
            s = b.S[-1] if b.S else None
            q = self.values(s.e) if s is not None and s.kind == "br" and b.next is not None and s.x != b.next else None
            if q is None:
                continue
            e, V, n = q
            yes, no = (s.x, b.next) if s.e.x == 1 else (b.next, s.x)
            b.S.pop()
            if e.op != "r":
                w = self.new((0, n))
                b.S.append(St("def", w, e.copy(), s.k))
                e = N("r", (), (0, n), w)
            self.sets += 1
            for k, v in enumerate(V):
                last = k == len(V) - 1
                b.S.append(St("br", None, N("cmp", [e.copy(), C(v, n)], (0, n), 2 if last else 1), s.k, no if last else yes))
                if last:
                    b.next = yes
                else:
                    x = Blk(max(self.B) + 1)
                    self.B[x.id] = x
                    self.order.insert(self.order.index(b.id) + 1, x.id)
                    x.term, b.next = b.term, x.id
                    b = x

    def reads(self, x):
        """registers an instruction reads (64-bit names); a call: the argument registers it is known to take"""
        out = set()
        for i, o in enumerate(x.ops):
            if o.k == "m":
                out |= {o.base, o.index}
            elif o.k == "r" and (i or x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd", "pop") and not x.mn.startswith("set")):
                out.add(o.reg)
        mn = x.mn.split()[-1] if x.rep else x.mn
        if mn == "xor" and x.ops[0].k == "r" and x.ops[1].k == "r" and x.ops[0].reg == x.ops[1].reg:
            out = set()
        if mn == "call":
            out |= {"rcx", "rdx", "r8", "r9"}
        elif mn == "ret":
            out.add("rax")
        elif mn in ("cdq", "cqo", "cdqe", "cwde", "cmpxchg"):
            out.add("rax")
        elif mn in ("mul", "div", "idiv") or mn == "imul" and len(x.ops) == 1:
            out |= {"rax", "rdx"}
        elif x.rep:
            out |= {"rcx", "rdi", "rsi", "rax"}
        return out - {None, "rsp", "rip"}

    def earlier(self):
        """NColor hands out the registers before Schedule puts the instructions in their last order.  A value that goes on in
        register r (a copy to r, or an operation with r as its result) is offered r first (partner list of
        NColDeterminePhysregUseable) and gets it when r is free over its whole life.  Where the bytes show r free and the
        value in another register, r was still to be read behind the value's definition: -> [(definition, last read of r)]"""
        out, I = [], self.ins
        for b in self.fn.blocks:
            for d in range(b.start, b.end):
                x = I[d]
                if x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd") or x.ops[0].k != "r" or x.ops[0].reg == "rsp":
                    continue
                v = x.ops[0].reg
                u, c = d + 1, b
                while True:                                   # the value's next reader, over blocks with one way in
                    if u == c.end:
                        n = [q for q in self.fn.blocks if q.start == u]
                        if not n or len(n[0].pred) != 1 or n[0].idx not in c.succ:
                            u = None
                            break
                        c = n[0]
                    y = I[u]
                    if v in self.reads(y) or y.mn == "call" or v in self.written(y):
                        break
                    u += 1
                    if u - d > 14:
                        u = None
                        break
                if u is None or I[u].mn == "call" or v not in self.reads(I[u]):
                    continue
                y = I[u]
                if not (y.mn == "mov" and y.ops[1].k == "r" or y.mn == "lea" and y.ops[1].index is None and y.ops[1].base == v) or \
                        y.ops[0].k != "r" or y.ops[0].reg == v or y.ops[0].reg in KEPT:
                    continue
                r = y.ops[0].reg
                if any(r in self.reads(I[k]) or r in self.written(I[k]) for k in range(d, u)):
                    continue
                k = d - 1
                while k >= b.start and r not in self.reads(I[k]) and r not in self.written(I[k]) and I[k].mn != "call":
                    k -= 1
                if k >= b.start and r in self.reads(I[k]) and I[k].mn != "call" and v not in self.reads(I[k]) and \
                        v not in self.written(I[k]):
                    out.append((d, k))
        return out

    # ---- registers the allocator went past (NColDeterminePhysregAvail 10069570)
    # It walks rax rcx rdx r8 r9 r10 r11 and takes the first one that is free over the whole life and has been for one
    # instruction; no other order is possible unless the value is copied to or from a register (partner) or the register lies
    # in the preference window (15 instructions) of a value that was copied from or to it.
    def chosen(self, d):
        """the scratch register that instruction d fills by free choice: a load or an address, never copied on"""
        x = self.ins[d]
        if x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd") or x.ops[0].k != "r" or x.ops[1].k != "m":
            return None
        r = x.ops[0].reg
        if r not in VOLATILE[:7] or r in self.reads(x) or x.mn == "lea" and x.ops[1].base == "rsp":
            return None
        for k in range(d + 1, self.B0[self.blk[d]].end):
            y = self.ins[k]
            if y.mn == "call":
                break
            if r in self.reads(y):
                if y.mn == "mov" and y.ops[0].k == y.ops[1].k == "r" or r == "rcx" and self.bycl(y) or \
                        y.rep or y.mn in ("div", "idiv", "mul", "cdq", "cqo") or y.mn == "lea" and y.ops[0].reg != r:
                    return None
            if r in self.written(y):
                break
        return r

    @staticmethod
    def bycl(x):
        return x.mn in SHIFTS and x.ops[-1].k == "r" and x.ops[-1].reg == "rcx" and len(x.ops) > 1

    def window(self, q, d):
        """may a preference window lie over register q at instruction d?"""
        for k in range(max(0, d - 20), min(len(self.ins), d + 17)):
            x = self.ins[k]
            if x.mn == "mov" and len(x.ops) == 2 and x.ops[0].k == x.ops[1].k == "r" and x.ops[1 if k < d else 0].reg == q:
                return True
        return False

    def behind(self, q, d):
        """is instruction d run within 18 instructions behind a copy out of register q?  Blocks may stand elsewhere in the tuple list"""
        todo, best = [(self.blk[d], d - 1, 18)], {}
        while todo:
            i, j, n = todo.pop()
            b = self.B0[i]
            while j >= b.start and n:
                x = self.ins[j]
                if x.mn == "mov" and len(x.ops) == 2 and x.ops[0].k == x.ops[1].k == "r" and x.ops[1].reg == q:
                    return True
                j, n = j - 1, n - 1
            if n:
                for p in b.pred:
                    if best.get(p, 0) < n:
                        best[p] = n
                        todo.append((p, self.B0[p].end - 1, n))
        return False

    def chain(self, k):
        """instructions in front of k that are always run directly before it, nearest first, up to a call"""
        b, j = self.B0[self.blk[k]], k - 1
        for _ in range(200):
            while j < b.start:
                if len(b.pred) != 1 or b.pred[0] == b.idx:
                    return
                b = self.B0[b.pred[0]]
                j = b.end - 1
            if self.ins[j].mn == "call":
                return
            yield j
            j -= 1

    def passes(self, r, k):
        """a value was put into a register behind r in the walk although nothing reads r before the call k: r was busy"""
        W = VOLATILE[:7]
        L = []
        for j in self.chain(k):
            if r in self.reads(self.ins[j]) or r in self.written(self.ins[j]):
                break
            L.append(j)
        for j in L[:-1] if len(L) > 1 else ():
            q = self.chosen(j)
            if q is not None and W.index(q) > W.index(r) and not self.window(r, j) and \
                    (q not in ARG_G or any(q in self.written(self.ins[i]) for i in L[:L.index(j)]) or self.ins[k].ops[0].k == "m" and self.ins[k].ops[0].base == q):
                return True
        return False

    def sits(self, r, k):
        """the value for register r lies in r from the start although a register in front of r in the walk was free"""
        W, L = VOLATILE[:7], []
        for j in self.chain(k):
            L.append(j)
            if r in self.written(self.ins[j]):
                break
        else:
            return False
        d = L[-1]
        U = [j for j in L[:-1] if r in self.reads(self.ins[j])]
        x = self.ins[d]
        while x.mn in ("and", "or", "add", "sub", "shl", "shr", "inc", "dec") and x.ops[0].k == "r":  # worked on in place
            U.append(d)
            for j in self.chain(d):
                L.append(j)
                if r in self.written(self.ins[j]):
                    break
            else:
                return False
            d = L[-1]
            x = self.ins[d]
        if not U or x.mn not in ("mov", "lea", "movzx", "movsx", "movsxd") or x.ops[1].k != "m" or r in self.reads(x):
            return False
        u = L[L.index(max(U, key=lambda j: -L.index(j)))]     # the last reader
        at = L.index(u)
        S = L[at:] + [j for j, _ in zip(self.chain(d), range(2))]
        for q in W[:W.index(r)]:
            if any(q in self.reads(self.ins[j]) or q in self.written(self.ins[j]) for j in S) or self.window(q, d):
                continue
            nx = next((j for j in reversed(L[:at]) if q in self.reads(self.ins[j]) or q in self.written(self.ins[j])), None)
            if nx is not None and q not in self.reads(self.ins[nx]):
                return True
        return False

    def passed(self, q, j, b):
        """does register q still hold the value of instruction j at a call?  Then it is an argument: a partner, no free choice"""
        if q not in ARG_G:
            return False
        todo, seen = [(j + 1, b)], set()
        while todo:
            k, c = todo.pop()
            while k < c.end:
                x = self.ins[k]
                if x.mn == "call" or x.mn == "jmp" and c.term not in ("jmp", "switch"):
                    return True
                if q in self.written(x) or x.mn == "ret":
                    break
                k += 1
            else:
                for i in c.succ:
                    if i not in seen:
                        seen.add(i)
                        todo.append((self.B0[i].start, self.B0[i]))
        return False

    def livein(self, i):
        """scratch registers read in block i before anything writes them"""
        out, had = set(), set()
        for k in range(self.B0[i].start, self.B0[i].end):
            out |= set(self.reads(self.ins[k])) - had
            had |= set(self.written(self.ins[k]))
            if self.ins[k].mn == "call":
                break
        return out

    def skipsrax(self, R):
        """rax was not taken for a value behind the last place that fills it: the function returns what lies there"""
        seen, todo = set(), [(self.blk[s.k], s.k - 1) for s in R]
        while todo:
            i, j = todo.pop()
            b = self.B0[i]
            while j >= b.start:
                x = self.ins[j]
                if "rax" in self.reads(x) or "rax" in self.written(x) or x.mn == "call":
                    # an int widened in another register: the short new value would have stayed in eax
                    if x.mn == "mov" and x.ops[0].k == x.ops[1].k == "r" and x.ops[1].reg == "rax" and x.ops[0].reg in VOLATILE[1:7]:
                        q, n = x.ops[0].reg, next(self.chain(j), None)
                        U = [k for k in range(j + 1, b.end) if q in self.reads(self.ins[k])]
                        if U and n is not None and "rax" not in self.written(self.ins[n]) and \
                                not (q == "rcx" and any(self.bycl(self.ins[k]) for k in U)) and \
                                all(len(self.B0[i].pred) == 1 for i in b.succ if q in self.livein(i)):
                            return True
                    break
                q = self.chosen(j)
                if q not in (None, "rax") and (j == b.start or "rax" not in self.reads(self.ins[j - 1])):
                    U = [k for k in range(j + 1, b.end) if q in self.reads(self.ins[k])]
                    if U and self.gone(q, U[-1], b) and not self.passed(q, j, b) and \
                            not any(y.mn == "mov" and y.ops[0].k == y.ops[1].k == "r" and y.ops[0].reg == "rax"
                                    for y in self.ins[j + 1:j + 17]):       # (a window in front of a copy into rax)
                        return True
                j -= 1
            else:
                for p in b.pred:
                    if p not in seen:
                        seen.add(p)
                        todo.append((p, self.B0[p].end - 1))
        return False

    def early(self):
        """rax was not taken for a value although nothing touches it until the constant of the return is put there: the variable
        that is returned got this constant further up -> text of the constant or None"""
        if self.opts.get("early") == "0" or self.ret is None or self.ret[0] in (5, 12):
            return None
        found = set()
        for b in self.B0.values():
            if b.end <= b.start or self.ins[b.end - 1].mn != "ret":
                continue
            c = None
            for j in range(b.end - 1, b.start - 1, -1):
                x = self.ins[j]
                if "rax" in self.written(x):
                    if x.mn == "xor" and x.ops[0].k == x.ops[1].k == "r" and x.ops[0].reg == x.ops[1].reg:
                        c = 0
                    elif x.mn == "mov" and x.ops[1].k == "i" and x.ops[0].k == "r":
                        c = x.ops[1].val
                    break
                if "rax" in self.reads(x) and x.mn != "ret":
                    break
            if c is None:
                continue
            seen, todo = set(), [(b.idx, j - 1)]
            while todo:
                i, j = todo.pop()
                a = self.B0[i]
                while j >= a.start:
                    x = self.ins[j]
                    if "rax" in self.reads(x) or "rax" in self.written(x) or x.mn == "call":
                        break
                    q = self.chosen(j)
                    if q not in (None, "rax") and not self.window("rax", j) and not self.behind("rax", j) and (j == a.start or not (
                            {"rax"} & (set(self.reads(self.ins[j - 1])) | set(self.written(self.ins[j - 1])))) and self.ins[j - 1].mn != "call"):
                        U = [k for k in range(j + 1, a.end) if q in self.reads(self.ins[k])]
                        if U and self.gone(q, U[-1], a) and not self.passed(q, j, a):
                            found.add(c)
                    j -= 1
                else:
                    for p in a.pred:
                        if p not in seen:
                            seen.add(p)
                            todo.append((p, self.B0[p].end - 1))
        return found.pop() if len(found) == 1 else None

    def valuefirst(self):
        """NColor (NColPrioritizeCandidates 10184d70) serves the shorter of two one-block lifetimes first, and the first one
        gets the first free register of rax rcx rdx r8 r9 r10 r11.  In `mov [p+c], v` with p and v both made for this store
        alone both end here, so the one loaded LAST in front of the scheduler has the earlier register.  The compiler loads
        the address of a store before a value that is a plain place in memory; v in the later register: the value was loaded
        first, it stood in a variable of its own -> {instruction that loads v}"""
        if self._vf is not None:
            return self._vf
        self._vf, I = set(), self.ins
        W = ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11"]
        for b in self.fn.blocks:
            for u in range(b.start, b.end):
                x = I[u]
                if x.mn != "mov" or x.ops[0].k != "m" or x.ops[1].k != "r" or x.ops[0].index is not None:
                    continue
                p, v = x.ops[0].base, x.ops[1].reg
                if p not in W or v not in W or W.index(v) < W.index(p):
                    continue
                D = {}
                for r in (p, v):
                    k = u - 1
                    while k >= b.start and r not in self.written(I[k]) and r not in self.reads(I[k]) and I[k].mn != "call":
                        k -= 1
                    if k >= b.start and I[k].mn == "mov" and I[k].ops[0].k == "r" and I[k].ops[0].reg == r and I[k].ops[1].k == "m":
                        D[r] = k
                if len(D) < 2:
                    continue
                lo = min(D.values())                          # p's register was free for v as well, on both sides
                if any(p in self.reads(I[k]) or p in self.written(I[k]) for k in range(max(b.start, lo), u) if k != D[p]):
                    continue
                if v in self.reads(I[D[p]]) or p in self.reads(I[D[v]]) or not self.gone(p, u, b) or not self.gone(v, u, b):
                    continue
                self._vf.add(D[v])
        return self._vf

    def gone(self, r, u, b):
        """is r not read any more behind instruction u?  Looked at up to the end of the block and in the blocks behind it"""
        todo, seen = [(u + 1, b)], set()
        while todo:
            k, c = todo.pop()
            while k < c.end:
                if r in self.reads(self.ins[k]) and self.ins[k].mn not in ("call", "ret"):
                    return False
                if r in self.written(self.ins[k]) or self.ins[k].mn == "call":
                    break
                k += 1
            else:
                for i in c.succ:
                    if i not in seen:
                        seen.add(i)
                        todo.append((self.B0[i].start, self.B0[i]))
        return True

    def prior(self):
        """the definitions of `earlier` go in front of the statement that reads the register last"""
        self.priors = 0
        for d, k in self.earlier():
            for b in self.B.values():
                P = [i for i, s in enumerate(b.S) if s.k == d and s.kind == "def"]
                if len(P) != 1:
                    continue
                j = P[0]
                i = next((i for i, s in enumerate(b.S) if s.k is not None and s.k >= k), j)
                if i < j and self.moves(b.S[j].e, b.S, i - 1, j) and \
                        not any(s.d == b.S[j].d or any(n.op == "r" and n.x == b.S[j].d for n in s.nodes()) for s in b.S[i:j]):
                    b.S.insert(i, b.S.pop(j))
                    self.priors += 1
                break

    def zerofirst(self):
        """the address of a table is made for its store alone and lies in rax, the 0 for other stores in a register behind rax:
        both were alive together (a 0 that is first used later would have found rax free again and taken it), so a store of 0
        stands in front of the store of the address in the source.  The scheduler hides that, the registers do not"""
        W, I = VOLATILE[:7], self.ins
        for b in self.B0.values():
            for z in range(b.start, b.end):
                x = I[z]
                if x.mn != "xor" or x.ops[0].k != "r" or x.ops[1].k != "r" or x.ops[0].reg != x.ops[1].reg or x.ops[0].reg not in W[1:]:
                    continue
                q, U, k = x.ops[0].reg, [], z + 1
                while k < b.end and q not in self.written(I[k]) and I[k].mn != "call":
                    if q in self.reads(I[k]):
                        U.append(k)
                    k += 1
                if not U or k < b.end and I[k].mn == "call" or any(I[u].mn != "mov" or I[u].ops[0].k != "m" or I[u].ops[1].k != "r" or
                                                                  I[u].ops[1].reg != q for u in U) or self.window("rax", z) and \
                        any(I[j].mn == "mov" and I[j].ops[0].k == I[j].ops[1].k == "r" and I[j].ops[1].reg == "rax" for j in range(b.start, z)):
                    continue
                for j in range(b.start, U[-1]):
                    if I[j].mn != "lea" or I[j].ops[0].reg != "rax" or I[j].ops[1].base != "rip":
                        continue
                    T = [i for i in range(j + 1, b.end) if I[i].mn != "ret" and ("rax" in self.reads(I[i]) or "rax" in self.written(I[i]))]
                    if not T or I[T[0]].mn != "mov" or I[T[0]].ops[0].k != "m" or "rax" not in self.reads(I[T[0]]) or \
                            I[T[0]].ops[0].base == "rax" or len(T) > 1 and "rax" in self.reads(I[T[1]]):
                        continue
                    if any(j2 != j and ("rax" in self.reads(I[j2]) or "rax" in self.written(I[j2])) for j2 in range(z, U[-1]) if j2 != T[0] and not (len(T) == 2 and j2 == T[1] and I[b.end - 1].mn == "ret")):
                        continue                              # rax had another value in the life of the 0
                    self.swapzero(T[0], U)
                    break

    def swapzero(self, t, U):
        for b in self.B.values():
            i = next((i for i, s in enumerate(b.S) if s.k == t and s.kind == "store"), None)
            if i is None:
                continue
            Z = [j for j, s in enumerate(b.S) if s.k in U and s.kind == "store"]
            if Z and Z[0] > i and b.S[i].d.op == "m" and all(s.kind == "store" and s.d.op == "m" and s.e.op in ("c", "sa", "ga", "f") or j == i
                                                            for j, s in enumerate(b.S[i:Z[0] + 1], i)) and \
                    not any(self.alias(b.S[Z[0]].d, s.d) for s in b.S[i:Z[0]]):
                b.S.insert(i, b.S.pop(Z[0]))
                self.zeros += 1

    def carry(self):
        """A variable that only ever holds what lies in one place of memory (every definition loads the place or is stored there at
        once) is the place itself: the optimizer kept its value in a register over the join (SSA partial availability, section 10).
        The sign in the bytes: the value is computed in a register of its own and copied into the one that is carried on"""
        for w in list(self.dfn):
            self.scan()
            D = self.dfn.get(w, [])
            if len(D) < 2 or w in self.pweb:
                continue
            LD = [d for d in D if d[2].e.op == "m" and d[2].e.T[1] == self.size[w]]
            SD = [d for d in D if d not in LD]
            if not LD or not SD:
                continue
            M = LD[0][2].e
            if M.x[3] is not None or any(repr(d[2].e) != repr(M) for d in LD) or any(n.op != "r" for n in M.a if n is not None) or \
                    any(len(self.dfn.get(n.x, ())) + (n.x in self.pweb) != 1 or n.x == w for n in M.a if n is not None):
                continue
            P = []                                            # definition -> its store
            for i, k, d in SD:
                S = self.B[i].S
                for j in range(k + 1, len(S)):
                    q = S[j]
                    if q.kind == "store" and q.d.op == "m" and q.x != "vol" and self.place(q.d) == self.place(M):
                        if q.e.op == "r" and q.e.x == w:
                            P.append((i, d, q))
                        break
                    if q.kind == "def" and q.d == w or any(self.effect(t) for t in q.trees()) or \
                            any(n.op == "m" and self.alias(n, M) for n in q.nodes()):
                        break
            if len(P) != len(SD):
                continue
            seen = 0
            for i, d, q in P:
                a = self.ins[d.k]
                seen += d.e.op != "r" and a.mn == "mov" and a.ops[0].k == "r" and a.ops[1].k == "r"
            if not seen and self.opts.get("carry") != "all":
                continue
            own = {id(q) for _i, _d, q in P}
            kill = {id(q) for i in self.order for q in self.B[i].S if id(q) not in own and (
                any(self.effect(t) for t in q.trees()) or q.kind == "store" and (q.d.op != "m" or self.alias(q.d, M)))}
            ok = self.holds({id(d[2]) for d in D}, kill)
            if not all((i, k) in ok for i, k, q, _n in self.use.get(w, [])):
                continue
            drop = {id(q) for _i, _d, q in P} | {id(d[2]) for d in LD}
            for i, k, q, n in self.use.get(w, []):
                if id(q) not in drop:
                    n.set(N("m", [a.copy() if a is not None else None for a in M.a], (n.T[0] or M.T[0], n.T[1]), M.x))
            for i, d, q in P:
                S = self.B[i].S
                S[next(j for j, x in enumerate(S) if x is d)] = St("store", q.d, d.e, d.k, q.x)
            for i in self.order:
                self.B[i].S = [x for x in self.B[i].S if id(x) not in drop]
            self.carries += 1
        self.scan()

    @staticmethod
    def place(m):
        return repr(m.a), m.x[0], m.x[1], m.x[2], m.x[3], m.T[1]

    def natural(self):
        """the blocks in source order: arms in front of their join, loops in one piece, exits behind them.  The place
        in the bytes is the work of FgDFOReorderLoopRecogEx and of the late flow steps."""
        V = [i for i in self.order if self.B[i].S and self.B[i].S[-1].kind == "ret" and self.B[i].S[-1].e is None]
        end = V[-1] if len(V) > 1 else None                   # the ways out of a void function are one place
        if end is not None:
            if len(self.B[end].S) > 1:
                q = Blk(max(self.B) + 1)
                q.S, q.term = [self.B[end].S.pop()], "ret"
                self.B[q.id] = q
                self.order.append(q.id)
                self.B[end].next = end = q.id
            for i in V:
                if i != end and self.B[i].S and self.B[i].S[-1].kind == "ret":
                    self.B[i].S.pop()
                    self.B[i].next = end

        def skip(i):                                          # a block without statements is only a jump
            seen = set()
            while not self.B[i].S and self.B[i].next is not None and i not in seen:
                seen.add(i)
                i = self.B[i].next
            return i
        for b in self.B.values():
            if b.next is not None:
                b.next = skip(b.next)
            for s in b.S:
                if s.kind == "br":
                    s.x = skip(s.x)
                elif s.kind == "sw":
                    s.x = type(s.x)([[skip(t) for t in s.x[0]], None if s.x[1] is None else skip(s.x[1])] + list(s.x[2:]))
        first = skip(self.order[0])

        def reach():
            succ, todo = {}, [first]
            while todo:
                i = todo.pop()
                if i not in succ:
                    succ[i] = self.goes(i)
                    todo += succ[i]
            return succ
        def follow(h, L):
            """(ways out of a loop, the block where it goes on)"""
            out = [(i, t) for i in sorted(L, key=lambda i: at[i]) for t in succ[i] if t not in L]
            T = [t for i, t in out if h in succ[i]] + [t for i, t in out if i == h]
            T += [t for t, _c in collections.Counter(t for _i, t in out).most_common()]
            return out, T[0] if T else None
        succ = reach()
        keep, self.order = self.order, [first] + [i for i in self.order if i != first]
        at = {i: n for n, i in enumerate(keep)}
        LP, dom = self.loops(succ)
        for h in sorted(LP, key=lambda h: len(LP[h])):        # `return x;` inside a loop: a statement of its own
            L = LP[h]
            F = follow(h, L)[1]
            for i in sorted(L):
                b = self.B[i]
                s = b.S[-1] if b.S else None
                if s is None or s.kind != "br":
                    continue
                for t in (s.x, b.next):
                    if t is None or t == F or t in L or len(self.B[t].S) != 1 or self.B[t].S[0].kind != "ret" or \
                            self.B[t].S[0].e is None or len([p for p in succ if t in succ[p]]) < 2:
                        continue
                    r = self.B[t].S[0]
                    q = Blk(max(self.B) + 1)
                    q.S, q.term = [St("ret", None, r.e.copy(), r.k)], "ret"
                    self.B[q.id] = q
                    keep.insert(keep.index(t), q.id)
                    if t == s.x:
                        s.x = q.id
                    else:
                        b.next = q.id
        at = {i: n for n, i in enumerate(keep)}
        succ = reach()
        self.order = [first]
        LP, dom = self.loops(succ)
        own = {h: set(L) for h, L in LP.items()}
        main = {}                                              # where a loop goes on
        arm = set()                                            # ways out of a loop that stand inside it: return, break
        for h in sorted(LP, key=lambda h: len(LP[h])):
            L = own[h]
            out, F = follow(h, L)
            if F is not None:
                main[h] = F
            for t in dict.fromkeys(t for _i, t in out if t != F):
                R = {b for b in succ if t in dom[b]}
                if F in R or R & L or any(p not in L and p not in R for p in succ if t in succ[p]):
                    continue
                arm.add(t)
                for g in LP:
                    if L <= own[g]:
                        LP[g] |= R
        post, seen = [], set()
        inn = {i: [h for h, L in LP.items() if i in L] for i in succ}

        def rank(i, t):
            out = sum(t not in LP[h] for h in inn[i])          # leaves how many loops
            return -out, t in arm, 1 if t == self.B[i].next else 0, -at[t]
        st = [(first, iter(sorted(succ[first], key=lambda t: rank(first, t))))]
        seen.add(first)
        while st:
            i, it = st[-1]
            t = next(it, None)
            if t is None:
                post.append(i)
                st.pop()
            elif t not in seen:
                seen.add(t)
                st.append((t, iter(sorted(succ[t], key=lambda q, t=t: rank(t, q)))))
        R = post[::-1]
        for h in sorted(LP, key=lambda h: -len(LP[h])):
            L = LP[h]
            p = [n for n, i in enumerate(R) if i in L]
            if p and p[-1] - p[0] + 1 != len(p):
                a, z = p[0], p[-1] + 1
                R[a:z] = [i for i in R[a:z] if i in L] + [i for i in R[a:z] if i not in L]
        old = [i for i in keep if i in succ]
        self.placed = R != old
        if self.opts.get("place") == "0":
            R = old
        if self.opts.get("place") != "0":
            R = self.landings(R, LP, {h: main[h] for h in main})
        self.order = R
        self.B = {i: self.B[i] for i in R}
        for n, i in enumerate(R):
            b = self.B[i]
            b.succ = self.goes(i)
            f = R[n + 1] if n + 1 < len(R) else None
            if b.next is not None and b.next != f and b.S and b.S[-1].kind == "br" and b.S[-1].x == f and \
                    b.S[-1].e.op == "cmp":
                s = b.S[-1]
                s.e = N("cmp", s.e.a, s.e.T, INV[s.e.x])
                s.x, b.next = b.next, f
        for i in R:
            self.B[i].pred = [p for p in R if i in self.B[p].succ]
        self.scan()

    REL = {1: "=", 2: "<>", 3: "<", 4: ">", 5: "<=", 6: ">="}

    # ---- tests the optimizer would have known
    @staticmethod
    def var(n):
        """the variable a node reads as a whole, or None"""
        while n.op == "cv" and n.T[1] == n.a[0].T[1]:
            n = n.a[0]
        return n.x if n.op == "r" else None

    def facts(self):
        """[(block, branch, outcome)] of the tests whose outcome the assertions of the optimizer give: a variable an access
        goes through is not 0 behind it, a comparison holds on a way behind it that has no other entrance
        (GdfInsertAssertions 100c0280, GdfInsertAssertion 100bf0f0); where ways meet, what holds on all of them"""
        succ = {i: self.goes(i) for i in self.order}
        pred = {i: [p for p in self.order if i in succ[p]] for i in self.order}
        var = self.var

        def key(e):
            v, b = var(e.a[0]), e.a[1]
            if v is None:
                return None
            u = b.x if b.op == "c" else var(b)
            return None if u is None else (v, b.op == "c", u, e.T[1])

        def run(i, F, out=None):
            F = dict(F)
            for s in self.B[i].S:
                D = {var(n.a[0]) for n in s.nodes() if n.op == "m" and n.a[0] is not None and n.a[1] is None}
                if out is not None and s.kind == "br" and s.e.op == "cmp" and s.e.T[0] != 5:
                    W, f = set(self.REL[s.e.x]), F.get(key(s.e))
                    if f and (f <= W or not f & W):
                        out.append((i, s, f <= W))
                if s.kind == "def":
                    for k in [k for k in F if k[0] == s.d or not k[1] and k[2] == s.d]:
                        del F[k]
                    u = var(s.e)
                    if u is not None and u != s.d:
                        F.update({(s.d,) + k[1:]: f for k, f in F.items() if k[0] == u})
                    D.discard(s.d)
                for v in D - {None}:
                    F[(v, True, 0, 8)] = frozenset("<>")
            G = {q: F for q in succ[i]}
            s = self.B[i].S[-1] if self.B[i].S else None
            if s is not None and s.kind == "br" and s.e.op == "cmp" and s.e.T[0] != 5 and s.x != self.B[i].next:
                k, W = key(s.e), frozenset(self.REL[s.e.x])
                for q in succ[i]:
                    if k is not None and len(pred[q]) == 1:
                        w = W if q == s.x else frozenset("<=>") - W
                        G[q] = {**F, k: w & F.get(k, w) or w}
            return G
        IN, work = {self.order[0]: {}}, [self.order[0]]
        while work:
            i = work.pop(0)
            for q, G in run(i, IN[i]).items():
                o = IN.get(q)
                m = G if o is None else {k: o[k] | G[k] for k in o if k in G and len(o[k] | G[k]) < 3}
                if m != o:
                    IN[q] = m
                    if q not in work:
                        work.append(q)
        out = []
        for i in self.order:
            if i in IN:
                run(i, IN[i], out)
        return out

    def vain(self, how):
        """a test whose outcome the optimizer knows is gone in the bytes; one that is there was of another variable: the
        value was computed again, or it is the result of an inlined function (r = v on the way that found it, r = 0 on
        the others) that the caller put into a variable of its own.  A test against a negative constant: the two tests are
        of different signedness (an index searched as int, taken over as unsigned).  how: "" again where that is possible, else the result
        variable; res = always the result variable; 0 = left as they are.  -> number of such tests"""
        done, n = set(), 0
        self.flip = []
        while True:
            H = [(q, s, True) for q, s, out in self.facts() if id(s) not in done and s.e.x in (1, 2) and
                 s.e.a[1].op == "c" and out == (s.e.x == 2) and self.var(s.e.a[0]) is not None]
            H += [(q, s, False) for q, s in self.kept() if id(s) not in done]
            if self.opts.get("below") != "0":
                H += [(q, s, None) for q, s, out in self.facts() if id(s) not in done and s.e.x in (1, 2) and
                      s.e.a[1].op == "c" and s.e.a[1].x == 0 and out == (s.e.x == 1) and self.var(s.e.a[0]) is not None]
            if not H:
                return n
            q, s, al = H[0]
            done.add(id(s))
            v = self.var(s.e.a[0])
            if al is None:
                n += self.below(v, q, s, how != "0")
                continue
            c = s.e.a[1]
            if how in ("", "new") and s.e.x in (1, 2) and c.op == "c" and c.x < 0 and s.e.T[1] >= 4:
                self.flip.append(s)                           # Tuple::CmpLeafs: -1 and 0xffffffff are different constants
                if how == "":
                    n += 1
                    continue
            how_ = "" if how == "new" else how
            if al and how_ == "" and self.opts.get("zero2") != "0" and self.loopguard(v, q, s):
                s.e = N("cmp", [s.e.a[0], C(0, s.e.T[1])], (2, s.e.T[1]), 4 if s.e.x == 2 else 5)
                self.anew(v, q, s, True)
                n += 1
                continue
            if not al and self.twins(q, s, how_ == "") or how_ not in ("res", "two", "again") and self.anew(v, q, s, how_ == "") or \
                    al and how_ not in ("res", "again") and self.opts.get("two") != "0" and self.twoload(v, q, s, how_ in ("", "two")) or \
                    how_ not in ("res", "two") and self.opts.get("again") != "0" and self.again(v, q, s, how_ in ("", "again")) or \
                    (self.found if al else self.copied)(v, q, s, how != "0"):
                n += 1

    def settled(self, p, t, e, pred):
        """outcome of the comparison e on the way p -> t as GoptConstantFoldCompareBlk sees it: the comparison p itself ends
        with has the same operands and the same or the reverse condition, or both operands are known constants"""
        want, eq, seen, old, first = e.copy(), [], set(), 0, True
        W = set(self.REL[want.x])

        def const():
            a, b = want.a
            if a.op == b.op == "c":
                x, y = a.x, b.x
                if want.T[0] == 2:
                    m = (1 << 8 * want.T[1]) - 1
                    x, y = x & m, y & m
                return ("<" if x < y else ">" if x > y else "=") in W
            k = tuple(map(repr, want.a))
            return "=" in W if any(tuple(map(repr, f.a)) == k for f in eq) else None
        for n in want.walk():
            if n.op == "r":
                r = self.valued(n.x, p)
                if r is not None and r.e.op == "c" and r.e.T[1] == n.T[1]:
                    n.set(r.e.copy())
        r = const()
        if r is not None:
            return r
        while p not in seen:
            seen.add(p)
            b = self.B[p]
            s = b.S[-1] if b.S else None
            if s is not None and s.kind == "br" and s.x != b.next and s.e.op == "cmp" and s.e.T[0] != 5:
                F = set(self.REL[s.e.x])
                F = F if t == s.x else set("<=>") - F
                if first and tuple(map(repr, s.e.a)) == tuple(map(repr, want.a)) and (s.e.T == want.T or want.x < 3):
                    if F == W or F == set("<=>") - W:
                        return F == W
                if F == {"="} and s.e.a[1].op == "c":
                    eq.append(s.e.copy())
                r = const()
                if r is not None:
                    return r
            for s in reversed(b.S):
                if s.kind != "def":
                    continue
                v = s.e
                while v.op == "cv" and v.T[1] == v.a[0].T[1]:
                    v = v.a[0]
                old += 1
                for n in [n for x in [want] + eq for n in x.walk()]:
                    if n.op == "r" and n.x == s.d:
                        if v.op in ("r", "c") and v.T[1] == n.T[1]:
                            n.set(v.copy())
                        else:
                            n.x = "old%d" % old
                r = const()
                if r is not None:
                    return r
            P = pred.get(p, ())
            if len(P) != 1:
                return None
            first, t, p = False, p, P[0]
        return None

    def kept(self):
        """[(block, branch)] of the tests a block begins with that a way with a known outcome still goes through: the
        optimizer would have led that way past the test, so the block began with something else in the source"""
        succ = {i: self.goes(i) for i in self.order}
        pred = {i: [p for p in self.order if i in succ[p]] for i in self.order}
        LP, dom = self.loops(succ)
        out = []
        for q in self.order:
            b = self.B[q]
            s = b.S[0] if b.S else None
            if s is None or s.kind != "br" or s.e.op != "cmp" or b.next is None or s.x == b.next or s.e.T[0] == 5 or \
                    self.var(s.e.a[0]) is None or any(n.op in ("m", "call") for n in s.e.walk()):
                continue
            for p in pred[q]:
                if q not in dom[p] and not any(q in L and p not in L for L in LP.values()) and \
                        self.settled(p, q, s.e, pred) is not None:
                    out.append((q, s))
                    break
        return out

    def twins(self, q, s, do):
        """the test of block q compares two variables that are set behind ONE test in the bytes, constants on one way: in the
        source each of them has a test of its own (begin and end of an array: size ? data : 0, size ? data + size : 0); the
        way from one to the other was led past the second test (GoptConstantFoldCompareBlk) after the test in q had been
        looked at, so the known outcome in q stayed"""
        v, u = self.var(s.e.a[0]), self.var(s.e.a[1])
        succ = {i: self.goes(i) for i in self.order}
        pred = {i: [p for p in self.order if i in succ[p]] for i in self.order}
        if v is None or u is None or v == u or len(pred[q]) != 2:
            return False
        x, y = pred[q]
        d = x if pred[y] == [x] else y if pred[x] == [y] else pred[x][0] if len(pred[x]) == 1 and pred[x] == pred[y] else None
        D = self.B.get(d)
        t = D.S[-1] if D is not None and D.S else None
        if t is None or t.kind != "br" or t.e.op != "cmp" or D.next is None or self.effect(t.e) or set(succ[d]) - {x, y, q}:
            return False
        W = []
        for z in (t.x, D.next):                               # what the two ways set
            A = [] if z == q else self.B[z].S
            E = {}
            for r in A:
                if r.kind != "def" or r.d not in (v, u) or r.d in E or self.effect(r.e):
                    return False
                E[r.d] = r.e
            for w in (v, u):
                if w not in E:
                    r = self.valued(w, d)
                    if r is None or r.e.op != "c":
                        return False
                    E[w] = r.e
            if v in {n.x for n in E[u].walk() if n.op == "r"}:
                i = [r.d for r in A]
                if i.index(v) > i.index(u):
                    return False
                e = E[u].copy()
                for n in list(e.walk()):
                    if n.op == "r" and n.x == v:
                        n.set(E[v].copy())
                E[u] = e
            if u in {n.x for n in E[v].walk() if n.op == "r"}:
                return False
            W.append((z, E))
        c = [all(e.op == "c" for e in E.values()) for _z, E in W]
        if sum(c) != 1:
            return False
        if not do:
            return True
        k = t.k
        zero, some = W[c.index(True)][1], W[c.index(False)][1]
        rel = t.e.x if c[0] else INV[t.e.x]              # the relation under which both are constant
        old = {id(r) for r in (self.valued(v, d), self.valued(u, d)) if r is not None}
        D.S.remove(t)
        n = max(self.B) + 1
        order = []
        top = D
        for j, w in enumerate((v, u)):
            Z, A = Blk(n), Blk(n + 1)
            J = Blk(n + 2) if j == 0 else self.B[q]
            n += 3
            e = t.e.copy()
            e.x = INV[rel]
            top.S.append(St("br", None, e, k, A.id))
            top.next, top.term = Z.id, "br"
            for X, E in ((Z, zero), (A, some)):
                X.S, X.next, X.term = [St("def", w, E[w].copy(), k)], J.id, "fall"
                self.B[X.id] = X
                order.append(X.id)
            if j == 0:
                self.B[J.id] = J
                order.append(J.id)
            top = J
        gone = {z for z, _E in W if z != q}
        self.order = [i for i in self.order if i not in gone]
        for z in gone:
            del self.B[z]
        i = self.order.index(d) + 1
        self.order[i:i] = order
        for i in self.order:
            self.B[i].succ = self.goes(i)
        for i in self.order:
            self.B[i].pred = [x for x in self.order if i in self.B[x].succ]
        self.scan()
        for w in (v, u):                                      # the constants set in front of the test
            for i, _p, r in list(self.dfn.get(w, [])):
                if id(r) in old:
                    reach = self.reached(w, r, {id(o) for _a, _b, o in self.dfn[w] if o is not r})
                    if not any((a, b) in reach for a, b, _s, _n in self.use.get(w, [])):
                        self.B[i].S.remove(r)
            self.scan()
        w = self.var(t.e.a[0])
        if w is not None:
            self.anew(w, d, self.B[d].S[-1], True)
        return True

    def valued(self, v, p):
        """the statement whose value v has at the end of block p on every way, or None"""
        D = self.dfn.get(v, [])
        if v in self.pweb and not any(i == p for i, _p, _r in D):
            return None
        e = self.B[p].S
        e = len(e) - 1 if e and e[-1].kind in ("br", "sw", "ret") else len(e)
        for _i, _p, r in D:
            if r.kind != "def":
                continue
            ok = self.holds({id(r)}, {id(x) for _a, _b, x in D if x is not r}, ends=True)
            if (p, e) in ok:
                return r
        return None

    def copied(self, v, q, s, do):
        """the test at the start of block q and the readers behind it read a copy of v made there"""
        T = s.e.a[0].T
        if T[1] != self.size[v]:
            return False
        w = self.new(T)
        c = St("def", w, N("r", (), T, v), s.k)
        S = self.B[q].S
        S.insert(0, c)
        ok = self.holds({id(c)}, {id(x) for _i, _p, x in self.dfn.get(v, [])})
        R = [n for i in self.order for j, x in enumerate(self.B[i].S) if (i, j) in ok and x is not c
             for n in x.nodes() if n.op == "r" and n.x == v and n.T[1] == T[1]]
        if len(R) < 2 or not do:                              # the copy of a single reader is folded
            S.remove(c)
            for D in (self.size, self.cls, self.W):
                del D[w]
            return len(R) > 1
        for n in R:
            n.x = w
        self.scan()
        return True

    def below(self, v, q, s, do):
        """`if (!v) X;  if (v) ..`: behind X the variable is known to be 0 and the second test would be gone.  It is still in the
        bytes: v came out of an inlined function that tested and returned a variable of its own (two copies, the folding looks
        over one).  Written with the first test as `v <= 0` unsigned: the same code, and no equality is known"""
        if s.e.a[1].op != "c" or s.e.a[1].x or s.e.T[1] not in (4, 8) or s.e.T[0] == 5:
            return False
        succ = {i: self.goes(i) for i in self.order}
        pred = {i: [p for p in self.order if i in succ[p]] for i in self.order}
        i, seen = q, set()
        while i not in seen and len(pred[i]) == 1 and not any(x.kind == "def" and x.d == v for x in self.B[i].S):
            seen.add(i)
            d = pred[i][0]
            t = self.B[d].S[-1] if self.B[d].S else None
            if t is not None and t.kind == "br" and t.x != self.B[d].next and t.e.op == "cmp" and t.e.x in (1, 2) and \
                    self.var(t.e.a[0]) == v and t.e.a[1].op == "c" and t.e.a[1].x == 0 and t.e.T[1] == s.e.T[1] and \
                    i == (t.x if t.e.x == 1 else self.B[d].next):
                if do:
                    t.e = N("cmp", [t.e.a[0], C(0, t.e.T[1])], (2, t.e.T[1]), 4 if t.e.x == 2 else 5)
                return True
            i = d
        return False

    def anew(self, v, q, s, do):
        """the readers of v compute its value again where nothing has changed it"""
        p = self.B[q].S.index(s)
        for _i, _p, d in self.dfn.get(v, []):
            if d.kind != "def" or self.effect(d.e) or d.e.op in self.PLAIN + ("r",):
                continue
            rd = {n.x for n in d.e.walk() if n.op == "r"}
            ms = [n for n in d.e.walk() if n.op == "m"]
            if v in rd:
                continue
            kill = {id(x) for i in self.order for x in self.B[i].S if x is not d and (
                x.kind == "def" and (x.d == v or x.d in rd) or x.kind == "store" and any(self.alias(x.d, m) for m in ms) or
                ms and x.e is not None and self.effect(x.e))}
            ok = self.holds({id(d)}, kill)
            if (q, p) not in ok:
                continue
            if do:
                others = {id(x) for _a, _b, x in self.dfn[v] if x is not d}
                reach = self.reached(v, d, others)
                left = 0
                for i, j, x, n in self.use.get(v, []):
                    if (i, j) in ok and n.op == "r" and n.x == v and n.T[1] == d.e.T[1]:
                        c = 2 if 2 in (n.T[0], self.cls.get(v)) else n.T[0]
                        n.set(d.e.copy())
                        if n.op == "m" and c == 2 and n.T[0] in (0, 1):
                            n.T = (2, n.T[1])
                    elif (i, j) in reach:
                        left += 1
                if not left:
                    for i in self.order:
                        self.B[i].S = [x for x in self.B[i].S if x is not d]
                self.scan()
            return True
        return False

    def again(self, v, q, s, do):
        """the place v was loaded from was read a second time behind the first test, in front of the first statement that could
        change it, and what is tested and used from the second test on is that second reading (the object pointer of an expanded
        member function: `if (*p) { T *o = *p; decrement; if (o) ..`).  The two readings are one register since the shared
        loads, the assertion of the first test is about the first one (GdfInsertAssertion 100bf0f0)"""
        return any(d.kind == "def" and d.e is not None and self.again1(v, q, s, do, i, p, d) for i, p, d in list(self.dfn.get(v, [])))

    def again1(self, v, q, s, do, i0, p0, d):
        """`again` for the definition d of v, statement p0 of block i0"""
        e, T = d.e, s.e.a[0].T
        if e.op != "m" or T[1] != self.size[v] or e.T[1] != T[1] or s.e.a[0].op != "r":
            return False
        f = e.a[0] if e.a[0] is not None and e.a[1] is None and e.a[0].op == "call" else None
        if any(n.op in ("call", "vol") or n.op == "in" for n in e.walk() if f is None) or \
                any(n.op == "r" and n.x == v for n in e.walk()):
            return False
        rd = set() if f is not None else {n.x for n in e.walk() if n.op == "r"}
        ms = [n for n in e.walk() if n.op == "m"] if f is None else [e]
        kill = {id(x) for i in self.order for x in self.B[i].S if x is not d and (
            x.kind == "def" and (x.d == v or x.d in rd) or x.kind == "store" and any(self.alias(x.d, m) for m in ms) or
            x.e is not None and self.effect(x.e))}
        ok = self.holds({id(d)}, kill)
        succ = {i: self.goes(i) for i in self.order}
        LP, dom = self.loops(succ)
        ps = self.B[q].S.index(s)
        K = [(i, p) for i, p in ok if id(self.B[i].S[p]) in kill and (i == q and p < ps or i != q and i in dom[q])]
        if len(K) != 1 or any((i in L) != (q in L) for i, _p in K for L in LP.values()):
            return False
        i, p = K[0]
        x = self.B[i].S[p]
        if x.kind == "def" and x.d == v:
            return False
        if not do:
            return True
        if f is not None:                                     # what the place was got from gets a variable
            t = self.new(f.T)
            c = St("def", t, f.copy(), d.k)
            f.set(N("r", (), f.T, t))
            self.B[i0].S.insert(p0, c)
            if i == i0:
                p += 1
        w = self.new(T)
        c = St("def", w, e.copy(), x.k)
        if T[0] == 2 and c.e.T[0] in (0, 1):
            c.e.T = (2, c.e.T[1])
        self.B[i].S.insert(p, c)
        self.scan()
        ok = self.holds({id(c)}, {id(y) for _i, _p, y in self.dfn.get(v, [])})
        ps = self.B[q].S.index(s)
        for j in self.order:
            if j == q or q in dom[j]:
                for y, r in enumerate(self.B[j].S):
                    if (j, y) in ok and (j != q or y >= ps):
                        for n in r.nodes():
                            if n.op == "r" and n.x == v and n.T[1] == T[1]:
                                n.x = w
        self.agains += 1
        self.scan()
        return True

    agains = 0

    def twoload(self, v, q, s, do):
        """the first test asked the place itself and the variable was loaded behind it (`if (p->m) { w = p->m; .. if (w) ..`):
        two loads until GlobalOptimize makes one of them, the second test is looked at before that.  Where the place cannot be
        read again at the second test (a call or an interlocked operation in between)"""
        for i, p, d in self.dfn.get(v, []):
            if d.kind != "def" or d.e.op != "m" or d.e.T[1] != self.size[v]:
                continue
            D = self.B[i]
            t = D.S[-1]
            F = [n for n in d.e.a if n is not None for n in n.walk() if n.op == "call"]
            if t.kind != "br" or t.x == D.next or D.next is None or t.e.op != "cmp" or self.var(t.e.a[0]) != v or t.e.a[1].op != "c" or \
                    any(x.kind != "def" or self.effect(x.e) or any(n.op == "r" and n.x == v for n in x.nodes()) for x in D.S[p + 1:-1]) or \
                    len(F) > 1 or F and d.e.a[0] is not F[0] or not F and self.effect(d.e):
                continue
            ok = self.holds({id(d)}, {id(x) for _a, _b, x in self.dfn[v] if x is not d})
            if (q, self.B[q].S.index(s)) not in ok:
                continue
            A = [z for z in (t.x, D.next) if self.liveinto(v, z)]
            if len(A) != 1 or (A[0], 0) not in ok or [x for x in self.order if A[0] in self.goes(x)] != [i]:
                continue
            if not do:
                return True
            if F:                                             # the place hangs on the result of a call: that stays in front
                w = self.new((1, 8))
                D.S.insert(len(D.S) - 1, St("def", w, F[0].copy(), d.k))
                d.e.a[0] = N("r", (), (1, 8), w)
            t.e.a[0] = d.e.copy()
            D.S = [x for x in D.S if x is not d]
            self.B[A[0]].S.insert(0, d)
            self.scan()
            return True
        return False

    def loopguard(self, v, q, s):
        """is the second test `v != 0` the test `0 < v` of a loop that counts up from 0 (`if (n) { for (i = 0; i < n; ..) ..`)?  The two
        are different conditions (unsigned less against not equal) as long as known outcomes are looked for, `ja` against 0
        becomes `jne` only later"""
        c = s.e.a[1]
        if c.op != "c" or c.x or s.e.T[0] == 5 or s.e.T[1] not in (4, 8):
            return False
        z = s.x if s.e.x == 2 else self.B[q].next
        succ = {i: self.goes(i) for i in self.order}
        LP, _dom = self.loops(succ)
        seen = set()
        while z is not None and z not in LP and z not in seen and len(succ[z]) == 1 and \
                all(x.kind == "def" and not self.effect(x.e) for x in self.B[z].S):
            seen.add(z)
            z = succ[z][0]
        if z not in LP:
            return False
        D = [d.e for _i, _p, d in self.dfn.get(v, []) if d.kind == "def"]
        for i in LP[z]:
            t = self.B[i].S[-1] if self.B[i].S else None
            if t is None or t.kind != "br" or z not in (t.x, self.B[i].next) or t.e.op != "cmp" or t.e.T[0] != 2 or t.e.x < 3 or \
                    t.e.T[1] != s.e.T[1]:
                continue
            if any(self.var(a) == v or any(alike(a, e) for e in D) for a in t.e.a):
                return True
        return False

    def liveinto(self, v, z):
        """is the variable read behind the start of block z before it is set again?"""
        todo, done = [z], {z}
        while todo:
            i = todo.pop()
            for s in self.B[i].S:
                if any(n.op == "r" and n.x == v for n in s.nodes()):
                    return True
                if s.kind == "def" and s.d == v:
                    break
            else:
                for t in self.goes(i):
                    if t not in done:
                        done.add(t)
                        todo.append(t)
        return False

    def reached(self, v, d, others):
        """(block, position) pairs the definition d of v may reach"""
        out, todo = set(), []
        for i in self.order:
            if any(x is d for x in self.B[i].S):
                todo.append((i, next(j for j, x in enumerate(self.B[i].S) if x is d) + 1))
        done = set()
        while todo:
            i, j = todo.pop()
            S = self.B[i].S
            for j in range(j, len(S)):
                out.add((i, j))
                if id(S[j]) in others:
                    break
            else:
                for t in self.goes(i):
                    if t not in done:
                        done.add(t)
                        todo.append((t, 0))
        return out

    def found(self, v, q, s, do):
        """the variable tested by s at the end of block q is a copy of a result variable with several sources"""
        T, K = s.e.a[0].T, s.e.a[1]
        if T[1] != self.size[v]:
            return False
        b = self.B[q]
        X = s.x if s.e.x == 1 else b.next
        if X is None or s.x == b.next:
            return False
        succ = {i: self.goes(i) for i in self.order}
        pred = {i: [p for p in self.order if i in succ[p]] for i in self.order}
        LP, dom = self.loops(succ)
        seen, todo = set(), [q]
        while todo:                                           # what stands behind the test
            i = todo.pop()
            if i not in seen:
                seen.add(i)
                todo += [t for t in succ[i] if t not in dom[i]]
        P = [p for p in pred[X] if p not in seen and not any(q in L and p not in L and q != h for h, L in LP.items())]
        want = N("cmp", [s.e.a[0], K], s.e.T, 1)
        P = [p for p in P if self.truth(p, X, want, pred) is True] or P
        if not P or X in dom[q]:
            return False
        if not do:
            return True
        r, w = self.new(T), self.new(T)
        top = max(self.B) + 1
        if len(b.S) > 1:
            J = Blk(top)
            J.S, J.next, J.term = [b.S.pop()], b.next, b.term
            b.next, b.term = J.id, "fall"
            b.S.append(St("def", r, N("r", (), T, v), s.k))
            self.order.insert(self.order.index(q) + 1, J.id)
        else:
            J, E = b, Blk(top)
            E.S, E.next, E.term = [St("def", r, N("r", (), T, v), s.k)], q, "fall"
            for p in pred[q]:
                self.lead(p, q, E.id)
            self.B[E.id] = E
            self.order.insert(self.order.index(q), E.id)
        self.B[J.id] = J
        Z = Blk(top + 1)
        Z.S, Z.next, Z.term = [St("def", r, K.copy(), s.k)], J.id, "fall"
        self.B[Z.id] = Z
        self.order.insert(self.order.index(J.id), Z.id)
        for p in P:
            self.lead(p, X, Z.id)
        J.S.insert(0, St("def", w, N("r", (), T, r), s.k))
        s.e.a = [N("r", (), T, w), K]
        for i in self.order:
            self.B[i].succ = self.goes(i)
        for i in self.order:
            self.B[i].pred = [x for x in self.order if i in self.B[x].succ]
        ok = self.holds({id(J.S[0])}, {id(x) for _i, _p, x in self.dfn.get(v, [])})
        for i in self.order:
            for p, x in enumerate(self.B[i].S):
                if (i, p) in ok and x is not J.S[0]:
                    for n in x.nodes():
                        if n.op == "r" and n.x == v and n.T[1] == T[1]:
                            n.x = w
        self.scan()
        return True

    def lead(self, p, t, q):
        """the way from block p to block t goes to block q"""
        b = self.B[p]
        if b.next == t:
            b.next = q
        for s in b.S:
            if s.kind == "br" and s.x == t:
                s.x = q
            elif s.kind == "sw":
                s.x = type(s.x)([[q if x == t else x for x in s.x[0]], q if s.x[1] == t else s.x[1]] + list(s.x[2:]))

    def still(self, q, succ, pred, dom):
        """is the outcome of the test that ends block q known from an earlier one on every way that is left to it?  Such a test
        was taken out (HshEnterAssertion, GoptQuickConstantFoldCompare) while the blocks were gone through in order, unless a way
        on which the first test had the other outcome still led to it: that way goes round it only since then"""
        e = self.B[q].S[-1].e
        k, T = tuple(map(repr, e.a)), e.T

        def who(e):
            return {(n.x, frozenset(id(d) for d in n.d) if n.d is not None else n.x if len(self.dfn.get(n.x, ())) < 2 else id(n))
                    for x in e.a for n in x.walk() if n.op == "r"}
        V = who(e)
        mem = any(n.op == "m" for x in e.a for n in x.walk())
        W = set(self.REL[e.x])
        for d in dom[q] - {q}:
            s = self.B[d].S[-1] if self.B[d].S else None
            if s is None or s.kind != "br" or s.x == self.B[d].next or s.e.op != "cmp" or s.e.T[0] == 5 or s.e.T != T and s.e.x > 2:
                continue
            if tuple(map(repr, s.e.a)) != k or V != who(s.e):
                continue
            for c, F in ((s.x, set(self.REL[s.e.x])), (self.B[d].next, set("<=>") - set(self.REL[s.e.x]))):
                if c in dom[q] and pred.get(c) == [d] and (F <= W or not F & W):
                    if mem:
                        on, todo = set(), [q]
                        while todo:
                            x = todo.pop()
                            if x not in on:
                                on.add(x)
                                todo += [y for y in pred.get(x, ()) if c in dom[y]]
                        if any(t.kind == "store" or t.e is not None and self.effect(t.e) for x in on for t in self.B[x].S):
                            continue
                    return True
        return False

    rejoined = 0

    def unthread(self, do):
        """ways that go round a test because its outcome is known on them lead to the test again: the inverse of the
        folding of known compares (GoptConstantFoldCompareBlk).  -> number of such ways.  do: True all of them; "kept" only
        those to a test that is left although its outcome is known now (`still`), and those that pass a join of the source
        (`meets`): the test `v == c` is all its block does and two more ways meet there, so a statement ended in front of it"""
        n = 0
        only = do == "kept"
        for _ in range(20):
            succ = {i: self.goes(i) for i in self.order}
            pred = {i: [p for p in self.order if i in succ[p]] for i in self.order}
            LP, dom = self.loops(succ)
            hit = None
            for q in self.order:
                b = self.B[q]
                s = b.S[-1] if b.S else None
                if s is None or s.kind != "br" or s.e.op != "cmp" or s.x == b.next or b.next is None or self.effect(s.e):
                    continue
                every = not only or not any(q in L for L in LP.values()) and (q in self.left or self.still(q, succ, pred, dom))
                back, todo = set(), [q]                       # a way that comes from behind the test would make a loop nobody entered
                while todo and self.opts.get("cyc") != "0":   # at the test: such a one was led past a later test
                    y = todo.pop()
                    for x in succ[y]:
                        if x not in back and x not in dom[y]:
                            back.add(x)
                            todo.append(x)
                for t, want in ((s.x, True), (b.next, False)):
                    last = t in dom[q]                        # the last test of a loop
                    if last and self.opts.get("cont") == "0":
                        continue
                    for p in pred.get(t, ()):
                        if p == q or q in dom[p] or p in back or p in dom[q] and pred[q] == [p] and len(b.S) == 1 or \
                                any(q in L and p not in L and q != h for h, L in LP.items()):
                            continue
                        if last and (t not in dom[p] or p not in dom[q] or not self.goon(p, q, t, succ, pred)):
                            continue                          # `continue` in front of the test at the end: a statement ended there
                        if not every and not last and not (p in dom[q] and self.meets(p, q, t, s, pred)):
                            continue
                        if self.truth(p, t, s.e, pred) is want:
                            hit = q, t, p, every
                            break
                    if hit:
                        break
                if hit:
                    break
            if hit is None:
                if only:
                    self.rejoined = n
                    if not n:
                        return self.unthread(False)
                return n
            n += 1
            if not do:
                return n
            q, t, p, every = hit
            if every:
                self.left.add(q)
            b = self.B[q]
            if len(b.S) > 1:                                  # the test gets a block of its own
                T = Blk(max(self.B) + 1)
                T.S, T.next, T.term = [b.S.pop()], b.next, b.term
                self.B[T.id] = T
                b.next = q2 = T.id
                self.order.insert(self.order.index(q) + 1, q2)
            else:
                q2 = q
            P = self.B[p]
            if P.next == t:
                P.next = q2
            for s in P.S:
                if s.kind == "br" and s.x == t:
                    s.x = q2
            for i in self.order:
                self.B[i].succ = self.goes(i)
            for i in self.order:
                self.B[i].pred = [x for x in self.order if i in self.B[x].succ]
            self.scan()
        return n

    def goon(self, p, q, t, succ, pred):
        """a loop ends `if (c) goto head; X; if (c) goto head;` with one c: X was the arm of an if in front of the last test
        (`do { ..  if (!c) X;  } while (c)`), the way round it was led past the test, its outcome is known there"""
        z = self.B[p].S[-1]
        e = self.B[q].S[-1].e
        if z.kind != "br" or z.e.op != "cmp" or tuple(map(repr, z.e.a)) != tuple(map(repr, e.a)):
            return False
        i, seen = q, set()
        while i != p:                                         # one way from p to q, nothing else comes in
            if i in seen or len(pred[i]) != 1:
                return False
            seen.add(i)
            i = pred[i][0]
        V = {n.x for a in e.a for n in a.walk() if n.op == "r"}
        return not any(x.kind == "def" and x.d in V for j in seen for x in self.B[j].S)

    def meets(self, p, q, t, s, pred):
        """the test in q repeats the one at the end of p, and nothing sets its variable in between.  Nested under the first
        test it would be known on every way and gone; it is still in the bytes, so it stands behind the join: the two are
        separate statements, `if (v) ..  if (v) ..`"""
        P = self.B[p]
        z = P.S[-1] if P.S else None
        if len(self.B[q].S) != 1 or set(self.REL[s.e.x]) != {"="} or self.order.index(p) > self.order.index(q) or \
                z is None or z.kind != "br" or z.e.op != "cmp" or tuple(map(repr, z.e.a)) != tuple(map(repr, s.e.a)) or \
                len(pred[q]) < 2:
            return False
        V = {n.x for a in s.e.a for n in a.walk() if n.op == "r"}
        after, todo = set(), [x for x in self.goes(p) if x != t]
        while todo:
            i = todo.pop()
            if i not in after and i != p:
                after.add(i)
                todo += self.goes(i) if i != q else []
        seen, todo = {p}, [q]
        while todo:
            i = todo.pop()
            if i not in seen and i in after:
                seen.add(i)
                if any(x.kind == "def" and x.d in V for x in self.B[i].S):
                    return False
                todo += pred.get(i, ())
        return True

    def truth(self, p, t, e, pred):
        """outcome of the comparison e on the way p -> t: True, False or None = not known there.  Of the comparisons further
        back only an equality counts (the routine sees the last comparison of p itself and known constants)"""
        want = e.copy()
        facts, first = [], p
        old = 0

        def answer():
            W = set(self.REL[want.x])
            k = tuple(map(repr, want.a))
            if want.a[0].op == want.a[1].op == "c":
                x, y = want.a[0].x, want.a[1].x
                if want.T[0] == 2:
                    m = (1 << 8 * want.T[1]) - 1
                    x, y = x & m, y & m
                return ("<" if x < y else ">" if x > y else "=") in W
            for f, F in facts:
                if tuple(map(repr, f.a)) == k and (f.T == want.T or want.x < 3):
                    if F <= W:
                        return True
                    if not F & W:
                        return False
            return None
        seen = set()
        while p not in seen:
            seen.add(p)
            b = self.B[p]
            s = b.S[-1] if b.S else None
            if s is not None and s.kind == "br" and s.x != b.next and s.e.op == "cmp" and s.e.T[0] != 5:
                F = set(self.REL[s.e.x])
                F = F if t == s.x else set("<=>") - F
                if p == first or F == {"="}:
                    facts.append((s.e.copy(), F))
                r = answer()
                if r is not None:
                    return r
            for s in reversed(b.S):
                if s.kind == "def":
                    v = s.e
                    while v.op == "cv" and v.T[1] == v.a[0].T[1]:
                        v = v.a[0]
                    old += 1
                    for x in [want] + [f for f, _F in facts]:
                        for n in list(x.walk()):
                            if n.op == "r" and n.x == s.d:
                                if v.op in ("r", "c") and v.T[1] == n.T[1]:
                                    n.set(v.copy())
                                else:
                                    n.x = "old%d" % old
                    r = answer()
                    if r is not None:
                        return r
                if s.kind not in ("def", "br") or self.effect(s.e):
                    old += 1
                    for x in [want] + [f for f, _F in facts]:
                        for n in x.walk():
                            if n.op == "m":
                                n.set(N("r", (), n.T, "old%d" % old))
            P = pred.get(p, ())
            if len(P) != 1:
                return None
            t, p = p, P[0]
        return None

    def landings(self, R, LP, main):
        """a loop whose way out does not stand behind it gets an empty block there that goes on to it"""
        for h in sorted(main, key=lambda h: len(LP[h])):
            F = main[h]
            p = [n for n, i in enumerate(R) if i in LP[h]]
            if not p or p[-1] - p[0] + 1 != len(p):
                continue
            z = p[-1] + 1
            if z < len(R) and R[z] == F or F in R[:p[0]]:
                continue
            q = Blk(max(self.B) + 1)
            q.next, q.succ = F, [F]
            self.B[q.id] = q
            G = self.B[R[p[0] - 1]] if p[0] else None         # the test in front of the loop goes the same way
            g = [R[p[0] - 1]] if G is not None and G.next == R[p[0]] and G.S and G.S[-1].kind == "br" and G.S[-1].x == F else []
            for i in list(LP[h]) + g:
                b = self.B[i]
                if b.next == F:
                    b.next = q.id
                for s in b.S:
                    if s.kind == "br" and s.x == F:
                        s.x = q.id
                    elif s.kind == "sw":
                        s.x = type(s.x)([[q.id if t == F else t for t in s.x[0]], q.id if s.x[1] == F else s.x[1]] + list(s.x[2:]))
            for g in LP:
                if h != g and LP[h] <= LP[g] and F in LP[g]:
                    LP[g] = LP[g] | {q.id}
            R = R[:z] + [q.id] + R[z:]
        return R

    def exits(self):
        """what the source says at the ends: exit= (nothing) a return per way / keep as in the bytes / same one statement
        for ways that end with the same constant / one a single return of a variable.  The block in front of the exit was
        copied to the ways when it was short (FgEarlyTailDup)"""
        self.scan()
        self.ends_own = set()
        if self.opts.get("exb") != "0" and self.opts.get("exit") != "keep":
            self.jumpback()
        R = [s for i in self.order for s in self.B[i].S if s.kind == "ret" and s.e is not None]
        self.nret = len(R)
        t = collections.Counter(self.show(s, {}) for s in R if s.e.op in self.PLAIN)
        self.twice = any(n > 1 for n in t.values())
        g = collections.Counter(self.leave(s) for s in R)
        self.copies = any(n > 1 for n in g.values()) or self.sole(R)
        self.shared = any(len(self.B[i].S) == 1 and self.B[i].S[0].kind == "ret" and len(self.B[i].pred) > 1 for i in self.order)
        how = self.opts.get("exit", "")
        if how in ("", "tail") and self.carried(R):
            how = "one"
        if how in ("same", "one"):
            self.join(how)
        elif how != "keep":
            self.returns()
            if how == "tail":
                self.join(how)

    CALLEE = {"rbx", "rbp", "rsi", "rdi", "r12", "r13", "r14", "r15"} | {"xmm%d" % i for i in range(6, 16)}

    def leave(self, s):
        """(value, instructions that restore the registers) of a return: equal ends that stand several times in the
        code are copies of one statement (FgEarlyTailDup); separate statements would have been merged"""
        k, T = s.k, []
        b = self.B0[self.blk[k]]
        for j in range(min(k, b.end - 1), b.start - 1, -1):
            x = self.ins[j]
            if x.mn == "pop" or x.mn in ("add", "lea") and x.ops[0].k == "r" and x.ops[0].reg == "rsp" or \
                    x.mn.startswith("mov") and x.ops[0].k == "r" and x.ops[0].reg in self.CALLEE and x.ops[1].k == "m" and \
                    x.ops[1].base in ("rsp", "r11", "rbp", "rax"):
                T.append(x.text)
        return self.show(s, {}), frozenset(T)

    def join(self, how):
        """one return statement behind several ways"""
        G = {}
        for i in self.order:
            b = self.B[i]
            if i in self.ends_own and how != "one":
                continue
            if b.S and b.S[-1].kind == "ret" and b.S[-1].e is not None and (how in ("one", "tail") or b.S[-1].e.op in self.PLAIN):
                G.setdefault("" if how == "one" else self.leave(b.S[-1]) if how == "tail" else self.show(b.S[-1], {}), []).append(i)
        if how == "tail":
            G = self.alikes(G)
        for g in G.values():
            if len(g) < 2:
                continue
            E = [self.B[i].S[-1] for i in g]
            J = max(self.B) + 1
            q = Blk(J)
            alike = len({self.show(s, {}) for s in E}) == 1
            if alike:
                e = E[0].e.copy()
            else:
                T = self.ret or next((s.e.T for s in E if s.e.op != "c"), E[0].e.T)
                w = self.new((T[0], T[1]))
                e = N("r", (), T, w)
            q.S, q.pred, q.term = [St("ret", None, e, E[-1].k)], list(g), "ret"
            for i in g:
                b = self.B[i]
                r = b.S.pop()
                if not alike:
                    b.S.append(St("def", w, r.e, r.k))
                b.succ, b.term, b.next = [J], "jmp", J
            self.B[J] = q
            self.order.append(J)
        self.scan()

    def constat(self, i, w):
        """is web w a constant on every way that reaches the start of block i?"""
        seen, todo, n = set(), list(self.B[i].pred), 0
        if i == self.order[0]:
            return False
        while todo:
            i = todo.pop()
            if i in seen:
                continue
            seen.add(i)
            D = [s for s in self.B[i].S if s.kind == "def" and s.d == w]
            if D:
                if D[-1].e.op != "c":
                    return False
                n += 1
            elif i == self.order[0] or not self.B[i].pred:
                return False
            else:
                todo += self.B[i].pred
        return n > 0

    def carried(self, R):
        """a return whose variable can only be a constant there, handed over from another register (`mov eax, ebx`): a return
        of its own would build the constant in place (`xor eax, eax`).  So the ends are copies of one statement, unless another
        end does build its constant in place"""
        if self.opts.get("exn") == "0" or not 1 < len(R) <= 8 or any(s.e.op == "c" and self.handover(s)[1] is None for s in R):
            return False
        for i in self.order:
            b = self.B[i]
            if len(b.S) == 1 and b.S[0].kind == "ret" and b.S[0].e is not None and b.S[0].e.op == "r" and \
                    self.handover(b.S[0])[1] is not None and self.constat(i, b.S[0].e.x):
                self.exn = True
                return True
        return False

    def merged(self, E, r):
        """does a way into the return block E end with a definition of the register X that `mov rax, X` in E hands over?  With
        a return of its own the value would have gone to rax at once: the ways meet in a variable, one statement returns it"""
        j, X = self.handover(r)
        if j is None or len(self.dfn.get(r.e.x, ())) < 2:
            return False
        for p in E.pred:
            v = self.lastdef(self.B[p], r.e)
            if v is None or self.B[p].next != E.id:
                continue
            x = self.ins[v.k]
            if not (x.ops and x.ops[0].k == "r" and x.ops[0].reg == X):
                continue
            return True
        return False

    def settles(self, p, e, r):
        """does the test at the end of block p make variable r a known constant on the way to block e?  A return of its own
        would hold that constant there (an instruction, so an epilogue of its own as well): the shared epilogue means one
        statement that returns the variable"""
        P = self.B[p]
        s = P.S[-1] if P.S else None
        if s is None or s.kind != "br" or s.e.op != "cmp" or s.x == P.next or set(self.REL[s.e.x]) not in ({"="}, {"<", ">"}):
            return False
        a, b = s.e.a
        return a.op == "r" and a.x == r.x and b.op == "c" and (s.x == e) == (set(self.REL[s.e.x]) == {"="})

    def jumpback(self):
        """a conditional jump BACK to a block that only returns: the layout is a reverse post-order, one shared statement
        would stand behind all its ways.  So the way had a return of its own, a whole block that FgDoCommonTailMerge
        100b4e10 joined with the earlier copy.  Not when a loop leads there: its way out is laid out behind the loop"""
        LP = self.loops({i: self.goes(i) for i in self.order})[0]
        for e in [i for i in self.order if len(self.B[i].S) == 1 and self.B[i].S[0].kind == "ret"]:
            r = self.B[e].S[0]
            if r.e is not None and r.e.op != "r" and r.e.op not in self.PLAIN or any(p in L for p in self.B[e].pred for L in LP.values()):
                continue
            for p in list(self.B[e].pred):
                P = self.B[p]
                b = P.S[-1] if P.S else None
                if b is None or b.kind != "br" or b.x != e or P.next == e or b.k <= r.k or len(self.B[e].pred) < 2:
                    continue
                q = Blk(max(self.B) + 1)
                q.S, q.pred, q.term = [St("ret", None, r.e.copy() if r.e is not None else None, r.k)], [p], "ret"
                self.B[q.id] = q
                b.x = q.id
                P.succ = [q.id if x == e else x for x in P.succ]
                self.B[e].pred.remove(p)
                self.order.insert(self.order.index(p) + 1, q.id)
                self.ends_own.add(q.id)
        self.scan()

    def bare(self, s):
        """is the block of return s nothing but the epilogue, right behind another return?  A jump to the next
        block is gone before FgCodeMotion 10048d90 copies epilogues, so such a copy held an instruction of its own then:
        the constant the test in front makes known (`xor eax, eax`, dropped by MscClean behind `test rax, rax`)"""
        b = self.B0[self.blk[s.k]]
        if b.start == 0 or not self.ins[b.start - 1].mn.endswith("ret"):
            return False
        for j in range(b.start, b.end):
            x = self.ins[j]
            if not (x.mn == "pop" or x.mn.endswith("ret") or x.mn in ("add", "lea") and x.ops[0].k == "r" and x.ops[0].reg == "rsp" or
                    x.mn.startswith("mov") and x.ops[0].k == "r" and x.ops[0].reg in self.CALLEE and x.ops[1].k == "m" and
                    x.ops[1].base in ("rsp", "r11", "rbp", "rax")):
                return False
        return True

    def handover(self, s):
        """(index, register) of the instruction `mov rax, X` in front of return s that hands the value over, (None, None)"""
        b = self.B0[self.blk[s.k]]
        for j in range(b.end - 1, b.start - 1, -1):
            x = self.ins[j]
            if x.ops and x.ops[0].k == "r" and x.ops[0].reg in ("rax", "xmm0"):
                if x.mn.startswith("mov") and x.ops[1].k == "r" and x.ops[1].reg != x.ops[0].reg:
                    return j, x.ops[1].reg
                break
            if x.mn == "call":
                break
        return None, None

    def sole(self, Q):
        """are the returns Q, which restore different registers, copies of the only return statement?  (exr below)"""
        R = [s for i in self.order for s in self.B[i].S if s.kind == "ret" and s.e is not None]
        if self.opts.get("exr") == "0" or len(Q) != len(R) or not 1 < len(R) <= 8 or len({self.show(s, {}) for s in R}) > 1:
            return False
        n = collections.Counter()
        for i in self.order:                                  # ways, not copies: a jump each to a block that only returns
            for s in self.B[i].S:
                if s.kind == "ret" and s.e is not None:
                    n[self.leave(s)] += max(1, len(self.B[i].pred)) if len(self.B[i].S) == 1 else 1
        return len(n) > 1 and (max(n.values()) > 1 or len({self.handover(s)[1] for s in R}) > 1)

    def alikes(self, G):
        """groups of equal ends (value, restored registers) -> groups that are one statement.
        exk: a copy that is a bare epilogue is a return of its own.
        exr: ends of one value that restore different registers, the only value the function returns: the register is saved on
        some ways only and two or more of them leave (one way alone would have been merged with the others unless it takes
        the value from another register): one statement for all, copied per way when ways * instructions <= 8 and nothing
        else jumps to the exit (FgEarlyTailDup 1016b3f0)"""
        if self.opts.get("exk") != "0":
            for k, g in list(G.items()):
                if len(g) > 1:
                    R = [i for i in g if self.B[i].S[-1].e.op == "r" and self.bare(self.B[i].S[-1])]
                    if R and len(R) < len(g):
                        G[k] = [i for i in g if i not in R]
                        self.exk = True
        if len(G) > 1 and self.sole([s for g in G.values() for s in (self.B[i].S[-1] for i in g)]):
            G = {next(iter(G)): sorted((i for g in G.values() for i in g), key=self.order.index)}
            self.exr = True
        return G

    def returns(self):
        """ways to a block that only returns get the return themselves"""
        for e in [i for i in self.order if len(self.B[i].S) == 1 and self.B[i].S[0].kind == "ret"]:
            E = self.B[e]
            r = E.S[0]
            if r.e is None or r.e.op != "r" and r.e.op not in self.PLAIN:
                continue
            if self.opts.get("exo") != "0" and r.e.op == "r" and len(E.pred) > 1 and any(self.settles(p, e, r.e) for p in E.pred):
                self.exo = True
                continue
            if self.opts.get("exm") != "0" and r.e.op == "r" and len(E.pred) > 1 and self.merged(E, r):
                self.exm = True
                continue
            for p in list(E.pred):
                P = self.B[p]
                if P.next == e and not (P.S and P.S[-1].kind == "br" and P.S[-1].x == e):
                    v = self.lastdef(P, r.e)
                    if v is None and r.e.op == "r":
                        continue
                    x = St("ret", None, r.e.copy(), r.k)
                    if v is not None and len(self.dfn[r.e.x]) > 1 and \
                            (self.opts.get("exw") == "0" or not any(self.wanted(q, r.e.x) for q in P.succ if q != e)):
                        # its own web from here on, unless the other way out of P reads the same value
                        w = self.new((self.cls[r.e.x], self.size[r.e.x]))
                        v.d = w
                        x.e.x = w
                    P.succ = [s for s in P.succ if s != e]
                    P.next = None
                    if P.S and P.S[-1].kind == "br":          # behind a test: a block of its own
                        q = Blk(max(self.B) + 1)
                        q.S, q.pred, q.term = [x], [p], "ret"
                        self.B[q.id] = q
                        P.next = q.id
                        P.succ.append(q.id)
                        self.order.insert(self.order.index(p) + 1, q.id)
                    else:
                        P.S.append(x)
                    E.pred.remove(p)
            if not E.pred and e != self.order[0]:
                self.order.remove(e)
                del self.B[e]
            self.scan()

    def wanted(self, i, w):
        """does a way from the start of block i read web w before it is set again?"""
        seen, todo = set(), [i]
        while todo:
            i = todo.pop()
            if i in seen or i not in self.B:
                continue
            seen.add(i)
            for s in self.B[i].S:
                if any(n.op == "r" and n.x == w for n in s.nodes()):
                    return True
                if s.kind == "def" and s.d == w:
                    break
            else:
                todo += self.B[i].succ
        return False

    def lastdef(self, P, n):
        """the statement of block P whose value reaches its end in the web of read n and nowhere else"""
        if n.op != "r":
            return None
        for s in reversed(P.S):
            if s.kind == "def" and s.d == n.x:
                return s if not any(m.op == "r" and m.x == n.x for q in P.S[P.S.index(s) + 1:] for m in q.nodes()) else None
        return None

    # ---- types
    def everyway(self, b):
        """does every way from the entry to an exit go through block b?"""
        seen, todo = {b}, [self.order[0]]
        while todo:
            i = todo.pop()
            if i not in seen:
                seen.add(i)
                g = self.goes(i)
                if not g:
                    return False
                todo += g
        return True

    def plain(self):
        """a local of at most 8 bytes gets the home cell of the first parameter that an instruction reads as a plain operand in
        a block on every way (MdmFlagUnsafeForStackPackParams 10072750), not of one that is only dereferenced or handed on.
        A local in the cell of such a parameter: the parameter was copied first, like the `this` of an expanded member"""
        self.scan()
        self.plains, first = 0, self.order[0]

        def reads(t, w, top=True):
            if t.op == "r":
                return top and t.x == w
            return any(reads(a, w, t.op not in ("m", "call")) for a in t.a if a is not None)
        for i, w in enumerate(self.pweb[:4]):
            o, U = 8 + 8 * i, self.use.get(w, [])
            if o in self.homed or o in self.saves or o not in self.slots and self.inobj(o) is None or w in self.dfn or not U or \
                    any(reads(t, w) and self.everyway(u[0]) for u in U for t in u[2].trees()) or \
                    any(first in self.goes(j) for j in self.order):
                continue
            v = self.new((self.cls[w], self.size[w]))
            for u in U:
                u[3].x = v
            self.B[first].S.insert(0, St("def", v, N("r", (), (self.cls[w], self.size[w]), w), 0))
            self.plains += 1

    def vanished(self):
        """was there a way out of the function in front of everything that was folded away later?  A local of at most 8 bytes gets the
        home cell of the first parameter an instruction reads as a plain operand in a block on every way (MdmFlagUnsafeForStackPackParams
        10072750, bit vector +0x9c of the blocks); that is settled in the first setup phase, before `if (inline_false()) return;` is
        folded.  A local in the first cell BEHIND the homes of all parameters although such a parameter exists and nothing lies in its
        home: no block with a read was on every way then"""
        n = len(self.params)
        O = set(self.objs) | self.slots
        if self.opts.get("fold0") == "0" or n > 3 or self.fn.eh or 8 + 8 * n not in O or 8 + 8 * n in self.homed or 8 + 8 * n in self.saves:
            return 0
        self.scan()

        def reads(t, w, top=True):
            if t.op == "r":
                return top and t.x == w
            return any(reads(a, w, t.op not in ("m", "call")) for a in t.a if a is not None)
        for i, w in enumerate(self.pweb[:n]):
            if 8 + 8 * i in O and 8 + 8 * i not in self.saves or 8 + 8 * i in self.homed:
                return 0                                      # another object has the home
            if 8 + 8 * i not in self.saves and any(8 + 8 * i < o < 0x28 for o in self.saves):
                return 0                                      # so has a cell the register saves pass over (MdmUsesOneParamHomeLocation
                                                              # 1008fc00): a result that is stored and never read lies there
            if any(reads(t, w) and self.everyway(u[0]) for u in self.use.get(w, []) for t in u[2].trees()):
                return i + 1
        return 0

    def types(self):
        self.ptr = set()
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    if n.op in ("m", "ea") and n.a[0] is not None and n.a[0].op == "r":
                        self.ptr.add(n.a[0].x)
                    elif n.op == "b" and n.x == ADD and n.T[1] == 8 and n.a[0].op == "r" and n.a[1].op == "c":
                        self.ptr.add(n.a[0].x)
        vote = {}
        for i in self.order:
            for s in self.B[i].S:
                for n in s.nodes():
                    for c, x in [(n.T[0], n)] + [(n.T[0], x) for x in n.a if n.op == "cmp" and x is not None]:
                        if x.op == "r" and c in (1, 2):
                            vote.setdefault(x.x, [0, 0, 0])[c] += 1
        for w in self.size:
            if self.cls.get(w, 0) == 0:
                v = vote.get(w, (0, 0, 0))
                self.cls[w] = 2 if v[2] > v[1] else 1
        for w, (loc, T) in zip(self.pweb, self.params):
            if T and T[0] in (1, 2) and T[1] == self.size[w]:
                v = vote.get(w, (0, 0, 0))
                self.cls[w] = 1 if T[1] < 4 and v[1] and not v[2] and self.on("bsign") else T[0]
        for _ in range(3):
            for i in self.order:
                for s in self.B[i].S:
                    if s.kind == "def" and self.klass(s.e) == 2 and s.d not in self.ptr and self.cls[s.d] == 1:
                        self.cls[s.d] = 2
        for s in self.flip if self.opts.get("vain", "") == "" else ():
            s.e.T = (3 - self.klass(s.e.a[0]), s.e.T[1])

    def klass(self, n):
        """signedness of a value: 1 or 2 (other classes as they are)"""
        if n.T[0]:
            return n.T[0]
        if n.op == "r":
            return self.cls.get(n.x) or 1
        if n.op == "b":
            c = [self.klass(x) for x in n.a if x.op != "c"]
            return 2 if 2 in c and n.x not in (SHL,) else 1
        if n.op == "sel":
            return 2 if 2 in [self.klass(x) for x in n.a[1:] if x.op != "c"] else 1
        if n.op in ("u", "cv", "vol") and n.a:
            return self.klass(n.a[0])
        return 1

    # ---- the list
    def F(self):
        return Rows(self).F

    def dump(self):
        out = []
        for i in self.order:
            b = self.B[i]
            out.append("B%d  succ %s next %s" % (i, b.succ, b.next))
            out += ["   " + repr(s) for s in b.S]
        return "\n".join(out)


SIDE = ("_Inter", "_mm_mfence", "_mm_pref", "_m_pref", "_mm_pause", "__rdtsc")


_VEC = {}


def vecops():
    """packed instructions and their intrinsics (rcvec make)"""
    if not _VEC:
        _VEC.update(json.load(open(ROOT / "data" / "vecops.json", encoding="utf-8"))["one"])
    return _VEC


_INTR = {}


def intrinsics():
    """number of an intrinsic by its name"""
    if not _INTR:
        for k, v in json.load(open(ROOT / "data" / "intrin.json", encoding="utf-8")).items():
            for d in v:
                _INTR.setdefault(d["name"], int(k))
    return _INTR


class Rows:
    """statements -> the list format of rcil0.capture"""

    def __init__(self, L):
        self.L = L
        self.n = 1 << 32
        self.rows, self.syms, self.labels, self.tls = [], {}, {}, set()
        self.ndef = 0
        self.gsym, self.osym, self.wsym = {}, {}, {}
        self.nid = 0
        kind = 3 if L.opts.get("vars") == "cse" else 4
        self.formals = []
        for i, w in enumerate(L.pweb):
            s = self.sym((L.cls[w], L.size[w]), 5, ptr=w in L.ptr)
            self.wsym[w] = s
            self.formals.append({"sym": s, "k": 2, "size": L.size[w], "cls": L.cls[w]})
        self.vkind = kind
        self.row(0x592, kind=0x17, fl=0)
        order = L.order
        tgt = {s.x for i in order for s in L.B[i].S if s.kind == "br"}
        self.own = {}                                         # SwTidyCases: a case of a compare chain that leads to the
        for i in order:                                       # rest, or to the place of the value before it, had a label
            for s in L.B[i].S:                                # (statements) of its own
                if s.kind == "sw":
                    tgt |= set(s.x[0]) | {s.x[1]} - {None}
                    old = None
                    for v, t in zip(s.x[2], s.x[0]) if len(s.x) > 2 else ():
                        if t == s.x[1] or old == (v - 1, t):
                            self.own[id(s), v] = (t, (1 << 21) + len(self.own))
                        old = (v, t)
        for a, i in enumerate(order):
            b = L.B[i]
            if b.next is not None and (a + 1 >= len(order) or order[a + 1] != b.next):
                tgt.add(b.next)
        ex = 1 << 20
        mark = self.straight() if L.opts.get("pred") != "0" else ()
        for a, i in enumerate(order):
            b = L.B[i]
            self.row(0x591, kind=0x19, fl=0)
            if i in tgt:
                self.labels[self.row(0x594, kind=0x1a, fl=0)["p"]] = i
                for t, n in self.own.values():
                    if t == i:
                        self.labels[self.row(0x594, kind=0x1a, fl=0)["p"]] = n
            done = False
            if i in mark:
                self.row(0x577, kind=0x14, src=[self.lf(7, (1, 4), val=TOP)])
            for s in b.S:
                self.stmt(s, ex, a, i)
                done = s.kind in ("ret", "sw")
            if done and s.kind == "sw":
                pass
            elif done and a + 1 < len(order) or not done and b.next is None and b.term == "ret" and a + 1 < len(order):
                self.goto(ex)
            elif not done and b.term == "stop":
                self.row(0x54e, kind=0x11, src=[], ty=0)
            elif not done and b.next is not None and (a + 1 >= len(order) or order[a + 1] != b.next):
                self.goto(b.next, 0x103 if self.rows[-1]["fl"] & 0x80 else 0x547)
        self.labels[self.row(0x594, kind=0x1a, fl=0)["p"]] = ex
        self.row(0x593, kind=0x18, fl=0)
        self.F = {"name": "FUN_%x" % L.va, "rows": self.rows, "syms": self.syms, "formals": self.formals,
                  "labels": self.labels, "scopes": [], "cfg": [], "tls": sorted(self.tls), "low": 1,
                  "frame": {s: e for e, s in self.osym.items() if not isinstance(e, tuple)}}
        A = {loc[1] for V in L.args.values() for loc, _t in V if isinstance(loc, tuple)}
        if any(k not in L.taken and L.soff(L.ins[k].ops[0], k) not in A for k in L.flagged):
            self.F["result"] = 1                              # an object returned by value (rcobj)

    def fresh(self):
        self.n += 16
        return self.n

    def sym(self, T, kind, name=None, ptr=False, **kw):
        s = self.fresh()
        self.nid += 1
        h = bytearray(0x64)
        h[8] = kind
        h[0xb] = 0x20 if ptr else 0
        if kind == 4:
            h[4] = 1
        self.syms[s] = {"p": s, "id": self.nid, "type": T[0] << 12 | T[1], "fl": 0, "base": s, "size": T[1], "off": 0,
                        "lt": 0, "phys": 0, "name": name, "kind": kind, "f9": h[9], "f31": 0, "deflink": 0, "cls": T[0],
                        "tsize": T[1], "hex": h.hex()}
        self.syms[s].update(kw)
        return s

    def row(self, op, kind=0xc, src=None, dst=None, ty=0, cc=0, fl=1, rel=0):
        r = {"i": len(self.rows), "p": self.fresh(), "kind": kind, "fl": fl, "op": op, "line": 0, "ty": ty, "cc": cc,
             "e": 1, "sz": 0}
        if fl & 1:
            r["src"], r["dst"] = src or [], dst or []
            r["hex"] = "00" * 0x3c + struct.pack("<I", rel).hex()
        self.rows.append(r)
        return r

    def goto(self, lab, op=0x547):
        self.row(op, kind=0x11, src=[self.lf(4, (0, 0), label=lab)])

    def straight(self):
        """{block behind the tests at the top of a loop that is closed by a plain jump}: LgZtripTest1 100496c0 copies the test of
        every loop whose first block leaves it by a taken branch; a test at the top without a copy did not leave the loop then: the
        condition went through a variable (`while (it.valid())`, an inlined function `if (..) return true; return false;`)"""
        L, out = self.L, set()
        P = {}
        for i in L.order:
            for j in L.goes(i):
                P.setdefault(j, set()).add(i)
        at = {i: a for a, i in enumerate(L.order)}
        for i in L.order:
            b = L.B[i]
            if b.term != "jmp" or L.goes(i) != [b.next] or at.get(b.next, 1 << 30) > at[i]:
                continue
            h, body, todo = b.next, {b.next, i}, [i]
            while todo:
                x = todo.pop()
                if x != h:
                    for q in P.get(x, ()):
                        if q not in body:
                            body.add(q)
                            todo.append(q)
            if any(q != i and q in body for q in P.get(h, ())) or L.order[0] in body and L.order[0] != h:
                continue                                      # (a second way back; a join further up, no loop)
            n, x = 0, h
            while len(L.goes(x)) == 2 and L.B[x].S and L.B[x].S[-1].kind == "br" and (x == h or len(P[x]) == 1):
                y = [q for q in L.goes(x) if q in body]
                if len(y) != 1 or x != h and any(t.kind != "br" and self.L.effect(t.e) for t in L.B[x].S if t.e is not None):
                    break
                n, x = n + 1, y[0]
            if n and x != h and not L.barred(body):
                out.add(x)
        return out

    def rotated(self, i, s):
        """the jump back s ends a loop whose test was put in front of it as well (LgZtripTest1)"""
        L = self.L
        a = L.order.index(s.x)
        P_ = L.B[L.order[a - 1]] if a else None
        if P_ is None or P_.next != s.x or not P_.S or P_.S[-1].kind != "br" or P_.S[-1].x != L.B[i].next:
            return False
        g, c = P_.S[-1].e, s.e
        return g.op == c.op == "cmp" and INV[g.x] == c.x and g.T == c.T and list(map(repr, g.a)) == list(map(repr, c.a))

    def lf(self, k, T, **kw):
        o = {"p": self.fresh(), "k": k, "next": 0, "size": T[1], "cls": T[0], "def": 0, "lfl": 0x40}
        o.update(kw)
        return o

    def T(self, n):
        return (self.L.klass(n), n.T[1])

    def temp(self, T):
        return self.lf(1, T, sym=self.sym(T, 2))

    def glob(self, va, T=(0, 0)):
        if va not in self.gsym:
            imp = iat(va)
            self.gsym[va] = self.sym((T[0] or 1, T[1]), 10 if imp else 7, name=("__imp_FUN_%x" if imp else "DAT_%x") % va)
            if tls()["lo"] <= va < tls()["hi"]:
                self.tls.add(self.gsym[va])
        d = self.syms[self.gsym[va]]
        if d["tsize"] < T[1]:
            d.update(cls=T[0] or 1, tsize=T[1], size=T[1])
        return self.gsym[va]

    def obj(self, off, T=(6, 0)):
        """symbol of a place in a frame object"""
        L = self.L
        e = L.atobj(off)
        if e is None:
            raise Unsupported("frame address outside every object")
        if e in L.homed and (e - 8) // 8 < len(L.pweb):
            b = self.wsym[L.pweb[(e - 8) // 8]]
        else:                                                 # also a local that StackPack put in a parameter's home slot
            if e not in self.osym:
                n = L.objs[e]
                a = L.acc.get(e, set())
                if e >= 8 and not any(e < o < e + 8 for o in L.acc):
                    n = L.said.get(e) or (max(a) if a else L.objs[e])
                    a = {n}
                one = [T for T in [(0, n)] if n in (1, 2, 4, 8) and a == {n}]
                self.osym[e] = self.sym((1, n) if one else (6, n), 4)
            b = self.osym[e]
        d = self.syms[b]
        if off == e and (T[1] in (0, d["tsize"])):
            return b
        key = (e, off, T)
        if key not in self.osym:
            self.osym[key] = self.sym(T if T[1] else (6, 0), 4, base=b, off=off - e)
        return self.osym[key]

    def var(self, w):
        if w not in self.wsym:
            self.wsym[w] = self.sym((self.L.cls[w], self.L.size[w]), self.vkind, ptr=w in self.L.ptr)
        return self.wsym[w]

    def leaf(self, n):
        """operand records of a node; its operations are written before"""
        op, T = n.op, self.T(n)
        if op == "r":
            c = self.L.cls[n.x]
            return [self.lf(2, (n.T[0] if n.T[0] in (1, 2) and c in (1, 2) else c, self.L.size[n.x]), sym=self.var(n.x))]
        if op == "c":
            return [self.lf(7, T, val=n.x & (1 << 8 * T[1]) - 1 if T[0] == 2 and T[1] else n.x)]
        if op == "f":
            return [self.lf(8, (5, n.T[1] or 4), fbytes=struct.pack("<d", n.x).hex())]
        if op == "ga":
            return [self.lf(3, (1, 8), sym=self.glob(n.x))]
        if op == "fn":
            return [self.lf(4, (1, 8), callee="FUN_%x" % n.x)]
        if op == "sa":
            return [self.lf(3, (1, 8), sym=self.obj(n.x))]
        if op == "m" and isinstance(n.T, Any):
            return [self.oper(N("in", [address(N("ea", n.a, (0, 8), n.x))], n.T, LOADU[n.T[0]]), T)]
        if op in ("m", "ea"):
            return self.address(n, T)
        if op in ("bits", "unbits"):                          # a load keeps the parts of its address
            return self.leaf(n.a[0])
        return [self.oper(n, T)]

    def address(self, n, T):
        s, d, va, so = n.x
        b, i = n.a
        if n.op == "m" and b is None and i is None:
            if va:
                return [self.lf(2, T, sym=self.glob(va, T))]
            if so is not None:
                return [self.lf(2, T, sym=self.obj(so, T))]
        out = []
        o = self.lf(6 if n.op == "m" else 5, T if n.op == "m" else (1, 8), base=0, index=0, scale=s, disp=d, msym=0)
        if va:
            o["msym"] = self.glob(va)
        elif so is not None:
            e = self.L.atobj(so)
            if e is None:
                raise Unsupported("frame address outside every object")
            o["msym"], o["disp"] = self.obj(e), d + so - e
        for w, x in (("base", b), ("index", i)):
            if x is not None:
                q = self.leaf(x)
                if q[0]["k"] in (5, 6):                       # an address in an address: through a temporary
                    t = self.temp((q[0]["cls"], q[0]["size"]))
                    self.row(0x510, src=q, dst=[t], ty=q[0]["cls"] << 12 | q[0]["size"])
                    q = [dict(t, p=self.fresh())]
                o[w] = q[0]["p"]
                out += q
        return [o] + out

    def oper(self, n, T, dst=None):
        """rows of an operation -> the leaf that holds its value"""
        ty = T[0] << 12 | T[1]
        if n.op in ("cmp",):
            C_ = (n.T[0] or max(self.L.klass(x) for x in n.a if x.op != "c") if any(x.op != "c" for x in n.a) else 1)
            src = [o for x in n.a for o in self.leaf(x)]
            t = self.temp((9, 0))
            self.row(0x53d, src=src, dst=[t], ty=C_ << 12 | n.T[1])
            return dict(t, p=self.fresh())
        if n.op in ("bool", "sel"):
            c = n.a[0]
            if c.op != "cmp":
                raise Unsupported("choice on " + c.op)
            q = self.oper(c, c.T)
            v = n.a[1:] if n.op == "sel" else [N("c", (), T, 1), N("c", (), T, 0)]
            src = [q] + [o for x in v for o in self.leaf(x)]
            t = self.temp(T)
            self.row(0x552, kind=0x10, src=src, dst=[t], ty=ty, rel=c.x)
            return dict(t, p=self.fresh())
        if n.op == "call":
            a = list(n.a)
            if n.x["t"] is not None:
                src = [self.lf(4, (1, 8), callee="FUN_%x" % n.x["t"])]
            else:
                src = self.leaf(a.pop(0))
            for x, t in zip(a, n.x["ts"]):
                q = self.leaf(x)
                k = (t[0] if t[0] in (1, 2, 5) else q[0]["cls"], t[1] or q[0]["size"])
                if q[0]["k"] == 7:
                    q[0].update(cls=k[0], size=k[1])
                p = self.temp(k)
                self.row(0x50d, src=q, dst=[p], ty=k[0] << 12 | k[1])
                src.append(dict(p, p=self.fresh()))
            d = []
            if T[0] != 8:
                d = [self.temp(T)]
            r = self.row(0x545, kind=0xe, src=src, dst=d, ty=ty)
            if n.x.get("var") is not None:
                r["var"] = n.x["var"]
            if n.x.get("tags"):
                r["tags"] = n.x["tags"]
            return dict(d[0], p=self.fresh()) if d else None
        if n.op == "in":
            d = 0xbb6 if n.x == "sat" else intrinsics().get(n.x)
            if d is None:
                raise Unsupported("operation " + n.x)
            src = [o for x in n.a for o in self.leaf(x)]
            t = [self.temp(T)] if T[0] != 8 else []
            self.row(0x553, kind=0x12, src=src, dst=t, ty=ty)["intr"] = d
            return dict(t[0], p=self.fresh()) if t else None
        if n.op == "vol":
            t = self.temp(T)
            self.row(0x511, src=self.leaf(n.a[0]), dst=[t], ty=ty)
            return dict(t, p=self.fresh())
        if n.op in ("bits", "unbits"):
            return self.leaf(n.a[0])[0]
        op = {"cv": 0x514, "b": n.x, "u": n.x}.get(n.op)
        if op is None:
            raise Unsupported("node %s %s" % (n.op, n.x or ""))
        src = [o for x in n.a for o in self.leaf(x)]
        if n.op == "cv" and n.x == "signed" and (src[0]["cls"], src[0]["size"]) == (2, 4) and src[0]["k"] != 7:
            t = self.temp((1, 4))                             # cvtdq2ps / cvtsi2ss r32 convert a signed number
            self.row(op, src=src, dst=[t], ty=1 << 12 | 4)
            src = [dict(t, p=self.fresh())]
        if n.op == "b" and T[0] == 2 and T[1] and n.x != SHR:
            for o in src:                                     # a constant has the class of its operation
                if o["k"] == 7:
                    o.update(cls=2, val=o["val"] & (1 << 8 * (o["size"] or T[1])) - 1)
        t = self.temp(T)
        self.row(op, src=src, dst=[t], ty=ty)
        return dict(t, p=self.fresh())

    def stmt(self, s, ex, a, i):
        if s.kind == "eff":
            q = self.oper(s.e, (8, 0) if s.e.op == "call" else self.T(s.e))
            if s.e.op == "vol":                               # a read for nothing
                self.row(0x577, kind=0x14, src=[q])
        elif s.kind == "def":
            T = (self.L.cls[s.d], self.L.size[s.d])
            q = self.leaf(s.e)
            self.ndef += 1
            self.row(0x510, src=q, dst=[self.lf(2, T, sym=self.var(s.d), hex="00" * 0x18 + struct.pack("<I", self.ndef).hex() +
                                                "00" * 0x28)], ty=T[0] << 12 | T[1])
        elif s.kind == "sw":
            T, d = s.x[:2]
            e, off = s.e, 0
            V = s.x[2] if len(s.x) > 2 else range(len(T))
            if len(s.x) == 2 and e.op == "b" and e.x in (ADD, SUB) and e.a[1].op == "c":
                e, off = e.a[0], -e.a[1].x if e.x == ADD else e.a[1].x
            q = self.leaf(e)
            C_ = []
            for v, t in zip(V, T):
                t = self.own.get((id(s), v), (0, t))[1]
                if t == d:
                    continue
                if C_ and C_[-1][2] == t and C_[-1][1] == v + off - 1:
                    C_[-1] = (C_[-1][0], v + off, t)
                else:
                    C_.append((v + off, v + off, t))
            self.row(0x550, kind=0x13, src=q, ty=q[0]["cls"] << 12 | q[0]["size"]).update(cases=C_, default=d, table=1)
        elif s.kind == "store" and s.d.op == "m" and isinstance(s.d.T, Any):
            self.oper(N("in", [address(N("ea", s.d.a, (0, 8), s.d.x)), s.e], (8, 0), STOREU[s.d.T[0]]), (8, 0))
        elif s.kind == "store":
            q = self.leaf(s.e)
            T = (q[0]["cls"] if q[0]["size"] == s.d.T[1] and not s.d.T[0] else s.d.T[0] or 1, s.d.T[1])
            m = N(s.d.op, s.d.a, T, s.d.x)
            self.row(0x511 if s.d.op == "m" and (s.d.x[3] in self.L.wonly or s.x == "vol") else 0x510, src=q, dst=self.leaf(m),
                     ty=T[0] << 12 | T[1])
        elif s.kind == "br":
            c = s.e
            if c.op != "cmp":
                raise Unsupported("jump on " + c.op)
            q = self.oper(c, c.T)
            back = s.x in self.L.order[:a + 1]
            r = self.row(0x546, kind=0x11, src=[self.lf(4, (0, 0), label=s.x), q], cc=c.x | (0x20 if back else 0))
            if back and self.rotated(i, s):
                r["fl"] |= 0x80
        elif s.kind == "ret":
            if s.e is not None:
                q = self.leaf(s.e)
                self.row(0x528, kind=0xf, src=q, ty=q[0]["cls"] << 12 | q[0]["size"])
        else:
            raise Unsupported("statement " + s.kind)


def lift(addr, opts=None):
    return Lift(addr, opts).F()


def bits(t):
    """`(x & A) | B` with common bits in A and B is folded to one constant when both operations stand in one statement or
    are joined as single-use values.  Left as a pair in the bytes: two writes of an own object through a pointer to it (two
    bit fields set by an inlined member function; the address takes the pointer's place behind that round)"""
    rx = re.compile(r"^(    (v\d+)\.)(m(\d+)_\d_(\d)\.f|o(\d+)) = (?:\([su]\d\))?\2\.(m(\d+)_\d_(\d)\.f|o(\d+)) & (-?\d+)\w* \| (-?\d+)\w*;$")
    L, n = t.split("\n"), None
    for i in range(len(L) - 1, -1, -1):
        m = rx.match(L[i])
        if not m or (m.group(4) or m.group(6)) != (m.group(8) or m.group(10)) or not (m.group(5) and m.group(5) == m.group(9)):
            continue
        z = int(m.group(5))
        a, b = int(m.group(11)) & (1 << 8 * z) - 1, int(m.group(12)) & (1 << 8 * z) - 1
        if not a & b:
            continue
        if n is None:
            n = max([int(x) for x in re.findall(r"\bv(\d+)\b", t)] or [0])
        n += 1
        k = int(m.group(4))
        w = "*(u%d*)%s" % (z, "((s8)v%d + %di64)" % (n, k) if k else "(s8)v%d" % n)
        c = {4: "u", 8: "ui64"}.get(z, "")
        q = "(u%d)(%%s)" % z if z < 4 else "%s"
        L[i:i + 1] = ["    v%d = (P)(s8)&%s;" % (n, m.group(2)), "    %s = %s;" % (w, q % ("%s & %d%s" % (w, a, c))),
                      "    %s = %s;" % (w, q % ("%s | %d%s" % (w, b, c)))]
        j = max(k for k in range(i) if L[k] == "{")
        L.insert(j + 1, "    P v%d;" % n)
    return "\n".join(L)


def text(addr, opts=None, L=None):
    """C++ of the lifted function, with the optimizer's changes undone"""
    import rcun
    from rcil2c import Printer
    o = dict(opts or {})
    L = L or Lift(addr, o)
    F = L.F()
    if o.get("undo", "1") == "1":
        F = rcun.undo(F)
    t = byvalue(predicate(bits(Printer(F, form=o.get("form", "")).text())), L.stays())
    if o.get("str") != "0":
        t = strings(t)
    how = o.get("lock", "")
    t = nameless(t) if how == "0" or not how and L.lone() is False else t
    return wayout(slot(t, L), L)


def wayout(t, L):
    """the way out in front of everything whose condition an inline function answers with a constant (Lift.vanished)"""
    if not L.vanish:
        return t
    B = t.split("\n")
    i = next(k for k, x in enumerate(B) if " rt_fn(" in x and not x.endswith(";"))
    j = i + 2
    while re.match(r"^    [^=(]*\b[av]\d+(\[[^\]]*\])?;$", B[j]) and not B[j].strip().startswith("return"):
        j += 1
    ret = "return;" if re.search(r"\bvoid rt_fn\(", B[i]) else "return 0;"
    return "\n".join(B[:i] + ["static __forceinline bool hf() { return false; }"] + B[i:j] + ["    if (hf()) {", "    " + ret, "    }"] + B[j:])


def slot(t, L):
    """the parameter that is the place for the returned object (Lift.slotof) as a pointer nothing else reaches: `PR`, a `__restrict` pointer"""
    if L.udt is None or L.udt not in L.pweb:
        return t
    k = L.pweb.index(L.udt)
    return re.sub(r"(\brt_fn\([^\n]*)\bP (a%d\b[^\n]*\)$)" % k, r"\1PR \2", t, count=1, flags=re.M)


TOP = 7499636                                                 # a statement of this number marks a loop that was not rotated


def predicate(t):
    """`while (A && B) {` with the mark behind it: the condition goes through a variable"""
    if str(TOP) not in t:
        return t
    L, n = t.split("\n"), max([int(x) for x in re.findall(r"\bv(\d+)\b", t)] or [0])
    new = []
    for i in range(len(L) - 1, -1, -1):
        if not re.match(r"^\s*%d\w*;$" % TOP, L[i]):
            continue
        q = i - 1
        while q > 0 and not L[q].strip():
            q -= 1
        m = re.match(r"^(\s*)while \((.*)\)( \{)?$", L[q] if L[q].strip() != "{" else L[q - 1])
        del L[i]
        if m:
            n += 1
            z, k = m.group(1), q if L[q].strip() != "{" else q - 1
            C = ["if (%s) {" % m.group(2), "    v%d = 1;" % n, "} else {", "    v%d = 0;" % n, "}", "if (!v%d) break;" % n]
            L[k:q + 1] = [z + "while (1)" + (m.group(3) or "")] + ([] if m.group(3) else [z + "{"]) + [z + "    " + c for c in C]
            new.append("    bool v%d;" % n)
    j = max(k for k in range(len(L)) if L[k] == "{")
    L[j + 1:j + 1] = new[::-1]
    return "\n".join(L)


OFF = ()                                                              # rules switched off for a comparison: OFF = ("hand", "keep", ..)
SHIFTS = ("shl", "shr", "sar", "rol", "ror", "shld", "shrd")
KEPT = {"rbx", "rbp", "rsi", "rdi", "r12", "r13", "r14", "r15"}
def piece(addr, _P={}):
    """is the function a cleanup or catch piece of another one?  EhMakeFunclet 100457c0 marks it (+0xe4, 0x80000), and
    LoFinalTryCallRetToJmp 1016cba0 makes no jump in a piece whose last block writes rdx, in which the parent's frame arrives:
    a call with one argument is a jump, one with two is not (fun3.cpp)"""
    if not _P:
        p = rcpath.ROOT / "data/ehparent.json"
        _P.update(json.loads(p.read_text()) if p.exists() else {"": None})
    return addr in _P


EPI = KEPT | {"rsp", "r11"} | {"xmm%d" % i for i in range(6, 16)}
LOCKED = re.compile(r"^\s*(v\d+) = ((?:\(\w+\))?_Interlocked\w+\(.*\));$")


def nameless(t):
    """results of interlocked operations that are only compared, written inside the test: a named one leaves a dead store
    behind (`mov [v], eax`, CgiInterlocked) and with it a cell of the frame, a home cell when one is free"""
    B = t.split("\n")
    n = {}
    for ln in B:
        for v in re.findall(r"\bv\d+\b", ln):
            n[v] = n.get(v, 0) + 1
    i = 0
    while i + 1 < len(B):
        m = LOCKED.match(B[i])
        q = B[i + 1]
        if m and n.get(m.group(1)) == 3 and len(re.findall(r"\b%s\b" % m.group(1), q)) == 1 and q.lstrip().startswith(("if (", "return ", "} while (")) and \
                not re.search(r"\(\w+ = |&&|\|\|", q[:q.index(m.group(1))]):
            B[i + 1] = re.sub(r"\b%s\b" % m.group(1), lambda _: m.group(2), q)
            del B[i]
            B = [x for x in B if not re.match(r"^\s*[\w ]+\b%s;$" % m.group(1), x)]
            i -= 1
        i += 1
    return "\n".join(B)


def strings(t):
    """the loops the compiler writes for strlen, wcslen and strcpy.  The counter of strlen starts at -1 and is the SECOND part
    of the address (a loop somebody wrote has it first); strcpy keeps the distance of the two strings in one register"""
    B, used = t.split("\n"), False
    i = 0
    while i < len(B):
        if B[i].strip() not in ("do {", "do"):
            i += 1
            continue
        h = i + (B[i].strip() == "do")                        # line of the brace
        z = B[i][:len(B[i]) - len(B[i].lstrip())]
        c = B[h + 1].strip() if h + 2 < len(B) else ""
        m = re.match(r"(\w+) = (?:\(P\)\(\(s8\))?\1\)? \+ 1u?i64\)?;$", c)
        q = re.match(r"\} while \(\*\(s([12])\*\)\((.+) \+ (?:\(s8\))?(\w+)(?: \* 2i64)?\) != \(s[12]\)0\);$", B[h + 2].strip()) if m else None
        if q and q.group(3) == m.group(1) and not re.search(r"\b%s\b" % m.group(1), q.group(2)) and (q.group(1) == "2") == ("* 2i64)" in B[h + 2]):
            x, j = m.group(1), i - 1
            while j >= 0 and re.match(r"\s*[^{}]*;$", B[j]) and not re.search(r"\b%s\b|\bgoto\b|\breturn\b" % x, B[j]):
                j -= 1
            n = re.match(r"\s*%s = (\(\w+\))?-1i64;$" % x, B[j]) if j >= 0 else None
            if n:
                f, ty = ("strlen", "char") if q.group(1) == "1" else ("wcslen", "wchar_t")
                B[i:h + 3] = ["%s%s = %s%s((const %s*)(%s));" % (z, x, n.group(1) or "", f, ty, q.group(2))]
                del B[j]
                used = True
                continue
        k = B[h + 1:h + 5]
        m = re.match(r"(\w+) = \*\([us]1\*\)(?:\(s8\))?(\w+);$", k[0].strip()) if len(k) == 4 else None
        if m and i:
            v, x = m.groups()
            d = re.match(r"\s*(\w+) = (?:\(P\))?\((.+) - (?:\(s8\))?%s\);$" % x, B[i - 1])
            if d and re.match(r"%s = (?:\(P\)\(\(s8\))?%s \+ 1u?i64\)?;$" % (x, x), k[1].strip()) and \
                    re.match(r"\*\([us]1\*\)\((?:\(s8\))?%s \+ (?:\(s8\))?%s \+ -1i64\) = %s;$" % (d.group(1), x, v), k[2].strip()) and \
                    re.match(r"\} while \(%s != (?:\([us]1\))*0\);$" % v, k[3].strip()) and \
                    all(len(re.findall(r"\b%s\b" % w, t)) == n for w, n in ((v, 4), (d.group(1), 3))):
                rest = re.search(r"^.*\b%s\b.*$" % x, "\n".join(B[h + 5:]), re.M)
                if rest is None or re.match(r"\s*%s = (?!.*\b%s\b)" % (x, x), rest.group(0)):
                    B[i - 1:h + 5] = ["%sstrcpy((char*)(%s), (const char*)%s);" % (z, d.group(2), x)]
                    used = True
                    i -= 1
                    continue
        i += 1
    if not used:
        return t
    t = "\n".join(B)
    for v in set(re.findall(r"^    [\w ]+?\b(v\d+);$", t, re.M)):      # variables of the loops
        if len(re.findall(r"\b%s\b" % v, t)) == 1:
            t = re.sub(r"^    [\w ]+?\b%s;\n" % v, "", t, flags=re.M)
    return "#include <string.h>\n" + t


def byvalue(t, i):
    """the parameter i made a struct passed by value (behind the last: one more that nobody reads)"""
    m = re.search(r'^(extern "C" )?(\w+) rt_fn\((.*?)\)\n\{\n', t, re.M) if i is not None else None
    if not m:
        return t
    P = [p.strip() for p in m.group(3).split(",")] if m.group(3).strip() not in ("", "void") else []
    if i < len(P):
        T, _, n = P[i].rpartition(" ")
        body = re.sub(r"\b%s\b" % n, n + ".v", t[m.end():])
    else:
        T, n, body = "s4", "a%d" % len(P), t[m.end():]
        P.append("")
        i = len(P) - 1
    P[i] = "Zv%d %s" % (i, n)
    return "%sstruct Zv%d { %s v; };\n%s%s rt_fn(%s)\n{\n%s" % (t[:m.start()], i, T, m.group(1) or "", m.group(2), ", ".join(P), body)


def check(addr, src, flags):
    import rccmp
    import rctruth
    return rccmp.compile_and_compare(src, flags, int(addr, 16), rctruth.size_of(addr), "rt_fn")


def args(a):
    o = dict(x.split("=", 1) for x in a if "=" in x)
    return [x for x in a if "=" not in x], o


FITS = {}                                                      # partitions of the frame (rcframe) by function
AXES = (("exit", ("", "one", "same", "keep")), ("ret", ("", "value", "void", "float")), ("tail", ("1", "0")),
        ("rep", ("", "1", "0")), ("thr", ("", "1", "0")), ("vain", ("", "res", "0", "new", "two", "again")), ("place", ("", "0")), ("cond", ("", "sel")), ("res", ("", "fold")), ("dep", ("", "0")), ("back", ("", "0")), ("vt", ("", "0")), ("split", ("", "1", "0")),
        ("edge", ("", "all", "0")), ("part", ("", "0")), ("vars", ("named", "cse")), ("form", ("", "loops", "flat")), ("lock", ("", "0")))
PRINT = ("vars", "form", "lock", "van")                                      # the others change the lifted list itself


def cpp(F):
    """flag sets without /TC: the text is C++, the code the same"""
    return list(dict.fromkeys(tuple(f for f in x if f.upper() not in ("/TC", "-TC")) for x in F))


def axes(L):
    """the choices the bytes of this function leave open"""
    A = dict(AXES)
    if L.nret < 2 and not L.shared:
        del A["exit"]
    elif L.copies:                                            # copies of one exit: one statement
        A["exit"] = ("tail", "one", "same", "", "keep")
    elif L.twice:                                             # two returns of one constant would share their exit
        A["exit"] = ("one", "same", "", "keep")
    if L.dec.own_ret != ("?",) or L.sure:
        del A["ret"]
    for k, v in (("rep", L.promos), ("thr", L.known), ("vain", L.vains), ("place", L.placed), ("cond", L.arms), ("tail", L.tailed), ("res", L.sides), ("dep", L.deps), ("back", L.backs), ("vt", L.vtest), ("split", L.wide8),
                 ("edge", L.edged), ("part", L.parts)):
        if not v:
            del A[k]
    if not any(x.lock and x.mn != "inc" or x.mn == "xchg" for x in L.ins):
        del A["lock"]
    elif L.lone() is False:
        A["lock"] = ("", "1")
    if "thr" in A and not L.rejoined:
        A["thr"] = ("", "1")
    if "vain" in A and not L.flip:
        A["vain"] = ("", "res", "0", "two", "again")
    for k, v in (("plain", L.plains), ("prior", L.priors), ("byte", L.bytes1), ("vol", L.volst), ("rank", L.ranks), ("early", L.early() is not None), ("zero", L.zeros)):
        if v:                                                 # rules that are right nearly always
            A[k] = ("", "0")
    if L.vanish:
        A["fold0"] = ("", "0")
    if L.udtax:                                               # the pointer handed back: an object returned by value?
        A["slot"] = L.udtax
    if L.sinks:
        A["sink"] = ("", "1", "0")
    if L.retbytes:
        A["rb"] = ("", "0")
    if L.crossings:                                           # `r = X; if (C) r = Y;` instead of two arms (FgCrossJumpRemove)
        A["cross"] = ("", "back", "0") if L.crossbacks else ("", "0")
    if getattr(L, "outs", 0):                                 # fifth and later arguments no prototype shows
        A["out"] = ("", "0")
    i = L.stays()
    if i is not None:                                         # which parameter is the struct passed by value
        A["byval"] = ("",) + tuple("p%d" % j for j, (loc, _t) in enumerate(L.params[:4]) if j != i and loc in ARG_G) + ("0",)
    if rckeep.empty(L.fn):                                    # extent of the member objects that have a pointer
        A["van"] = ("", "17", "33", "64", "0")
    if L.under:
        A["under"] = ("", "1", "2")[:L.under + 1]
    if L.fits:                                                # partitions of the frame that fit the layout, and the one by addresses
        A["fit"] = ("", "1", "2", "3", "4")[:L.fits] + ("old",)
    if L.flagged:
        A["hid"] = ("", "1")
    np = [str(n) for n in sorted(L.handed())] + L.np
    if np:
        A["np"] = tuple(dict.fromkeys(np + [""]))
    for k, (sure, poss) in L.extra.items():                   # arguments of a call without a known prototype
        A["a%d" % k] = tuple(sorted((str(j) for j in range(sure, poss + 1)), key=lambda v: v != str(L.first_[k])))
    return A


def one(q):
    """one function: the choices are tried one after the other, each with the best of the others"""
    addr, o = q
    import rcbench
    import rccmp
    import rctruth
    r = {"addr": addr, "size": rctruth.size_of(addr)}
    t0 = time.time()
    try:
        G = rccmp.game(int(addr, 16), r["size"])
        fls = cpp(rcbench.flag_sets_of(addr, G))
        L0 = Lift(addr, o)
        A = {k: v for k, v in axes(L0).items() if k not in o}
        lifts, seen, n = {}, {}, [0]

        def run(cur):
            """(rows, flags, text) of the best flag set"""
            p = dict(o, **cur)
            key = tuple(sorted((k, v) for k, v in cur.items() if k not in PRINT and v != dflt[k]))
            if key not in lifts:
                lifts[key] = Lift(addr, p, dec=L0.dec) if key else L0
            L = lifts[key]
            L.opts["vars"] = p.get("vars", "named")
            t = text(addr, p, L=L)
            if t not in seen:
                best = (1 << 30, "", t)
                for fl in fls:
                    c = check(addr, t, fl)
                    n[0] += 1
                    if c.get("ok"):
                        best = min(best, (c["rows"], " ".join(fl), t))
                    else:
                        r.setdefault("err", (c.get("err") or "")[-300:])
                    if best[0] == 0:
                        break
                seen[t] = best
            return seen[t]
        cur = {k: v[0] for k, v in A.items()}
        dflt = dict(cur, exit="") if "exit" in cur else dict(cur)
        best = run(cur)
        for _ in range(int(o.get("sweeps", 2))):
            ch = False
            for k, vals in A.items():
                for v in vals:
                    if best[0] == 0 or v == cur[k]:
                        continue
                    try:
                        b = run(dict(cur, **{k: v}))
                    except Exception as e:                    # noqa: BLE001
                        r.setdefault("alt", "%s=%s %s: %s" % (k, v, type(e).__name__, str(e)[:80]))
                        continue
                    if b[0] < best[0]:
                        best, cur, ch = b, dict(cur, **{k: v}), True
            if not ch or best[0] == 0:
                break
        r["n"] = n[0]
        r["text"] = best[2]
        if best[0] < 1 << 30:
            r.update(rows=best[0], flags=best[1], how={k: v for k, v in cur.items() if v != dflt[k]})
            r.pop("err", None)
    except Unsupported as e:
        r["unsup"] = str(e)
    except Exception as e:                                    # noqa: BLE001
        import traceback
        tb = traceback.extract_tb(e.__traceback__)[-1]
        r["bug"] = "%s: %s @%s:%d" % (type(e).__name__, str(e)[:90], Path(tb.filename).name, tb.lineno)
    r["sec"] = round(time.time() - t0, 2)
    return r


def cmd_rt(a):
    import concurrent.futures
    import rcprint
    names, o = args(a)
    tag = o.pop("tag", "last")
    n = int(o.pop("n", 1 << 20))
    d = ROOT / "runs" / "low"
    d.mkdir(parents=True, exist_ok=True)
    out = open(d / (tag + ".jsonl"), "w", encoding="utf-8")
    tot, why, ex = collections.Counter(), collections.Counter(), {}
    t0 = time.time()
    with concurrent.futures.ProcessPoolExecutor(2) as p:
        for nm in names:
            c = collections.Counter()
            for r in p.map(one, [(x, o) for x in rcprint.sample(nm)[:n]], chunksize=2):
                r["s"] = nm
                out.write(json.dumps(r) + "\n")
                c["n"] += 1
                c["exact"] += r.get("rows") == 0
                for k in ("unsup", "bug", "err"):
                    if r.get(k):
                        c[k] += 1
                        w = "%s: %s" % (k, r[k].strip().splitlines()[-1][-110:] if k == "err" else r[k][:110])
                        why[w] += 1
                        ex.setdefault(w, r["addr"])
            tot.update(c)
            print(nm, dict(c), "%.0f s" % (time.time() - t0), flush=True)
    print("total", dict(tot))
    for w, n in why.most_common(int(o.get("top", 40))):
        print("%4d %s  %s" % (n, w, ex[w]))


def cmd_show(a):
    import rcbench
    import rccmp
    import rctruth
    names, o = args(a)
    addr = names[0]
    L = Lift(addr, o)
    if "dump" in names or o.get("dump"):
        print(L.dump())
    print("\n".join(L.notes))
    t = text(addr, o, L=L)
    print(t)
    G = rccmp.game(int(addr, 16), rctruth.size_of(addr))
    for fl in cpp(rcbench.flag_sets_of(addr, G)):
        c = check(addr, t, fl)
        print(" ".join(fl), "rows", c.get("rows"), (c.get("err") or "")[-600:])
        if c.get("ok") and c["rows"] and o.get("asm", "1") == "1":
            print("\n".join(map(str, c["diff"][:int(o.get("top", 40))])))


def cmd_cmp(a):
    """text of the lifted list beside the text of the compiler's own list at the optimizer's end"""
    import difflib
    import rcfix
    import rcun
    from rcil2c import Printer
    names, o = args(a)
    for addr in names:
        d = rcfix.truth(addr, "opt")
        if not d or not d.get("F"):
            print(addr, "no list")
            continue
        try:
            t = Printer(rcun.undo(d["F"])).text()
        except Exception as e:                                # noqa: BLE001
            print(addr, "list not printed:", e)
            continue
        u = text(addr, o)
        c = check(addr, u, d["flags"])
        ct = check(addr, t, d["flags"])
        print("== %s size %d: lifted %s rows, compiler's list %s rows" % (addr, d.get("size") or 0, c.get("rows"), ct.get("rows")))
        A, B_ = ([x.strip() for x in q.splitlines() if x.strip() and not x.startswith(("typedef", "extern"))] for q in (t, u))
        for x in difflib.unified_diff(A, B_, "compiler", "lifted", n=int(o.get("n", 1)), lineterm=""):
            print("  " + x[:180])
        if o.get("asm") == "1" and c.get("ok"):
            print("\n".join(map(str, c["diff"][:int(o.get("top", 20))])))


if __name__ == "__main__":
    a = sys.argv[1:]
    if not a:
        print(__doc__)
    else:
        {"rt": cmd_rt, "show": cmd_show, "cmp": cmd_cmp}[a[0]](a[1:])
