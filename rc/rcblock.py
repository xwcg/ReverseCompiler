"""rcblock.py - what a differing straight-line region COMPUTES, game against draft.

Two instruction runs that differ row by row can still compute the same values (then only the order differs: the
order of the statements, of the operands, or the scheduler's), or different values (then the source expression is
wrong). This tool executes both runs symbolically - every register and memory cell starts as a named input - and
compares, per store and per register left behind, the expression trees:

  same        identical tree, operand for operand
  commuted    same tree once the operands of + * and or xor min max are sorted (operand order differs)
  DIFFERENT   another value (wrong expression / other inputs)

and it prints the order in which the stores happen on each side (statement order) and the first-operand choice of
every commutative operation (which operand the compiler loaded into the destination register).

  rcblock.py ADDR [--src FILE] [--ctx N]            every differing region of the draft (pool draft by default)
No third-party lifter; operands are read from the instruction text of the game and of our object code.
"""
import re
import sys
from pathlib import Path

from rcpath import ROOT  # noqa: E402

COMM = {"add", "mul", "and", "or", "xor", "min", "max", "fadd", "fmul", "pand", "por", "pxor", "padd"}
COPY = {"mov", "movss", "movsd", "movaps", "movups", "movapd", "movupd", "movdqa", "movdqu", "movq", "movd", "movzx",
        "movsx", "movsxd", "movlps", "movhps"}
NAME = {"addss": "fadd", "addsd": "fadd", "addps": "fadd", "addpd": "fadd", "mulss": "fmul", "mulsd": "fmul",
        "mulps": "fmul", "mulpd": "fmul", "subss": "fsub", "subsd": "fsub", "subps": "fsub", "subpd": "fsub",
        "divss": "fdiv", "divsd": "fdiv", "divps": "fdiv", "divpd": "fdiv", "andps": "and", "andpd": "and",
        "orps": "or", "orpd": "or", "xorps": "xor", "xorpd": "xor", "pxor": "xor", "pand": "and", "por": "or",
        "minss": "min", "maxss": "max", "minps": "min", "maxps": "max", "imul": "mul"}
NOWRITE = {"cmp", "test", "comiss", "ucomiss", "comisd", "ucomisd", "bt", "prefetcht0", "prefetcht1", "prefetcht2", "prefetchnta", "nop"}
END = {"call", "ret", "jmp", "int3"}
SUB = {}
for _i, _n in enumerate("rax rcx rdx rbx rsp rbp rsi rdi".split()):
    SUB[_n] = _n
    SUB["e" + _n[1:]] = _n
    SUB[_n[1:]] = _n
for _a, _b in (("al", "rax"), ("cl", "rcx"), ("dl", "rdx"), ("bl", "rbx"), ("spl", "rsp"), ("bpl", "rbp"),
               ("sil", "rsi"), ("dil", "rdi"), ("ah", "rax"), ("ch", "rcx"), ("dh", "rdx"), ("bh", "rbx")):
    SUB[_a] = _b
for _i in range(8, 16):
    for _s in ("", "d", "w", "b"):
        SUB["r%d%s" % (_i, _s)] = "r%d" % _i
for _i in range(16):
    SUB["xmm%d" % _i] = "xmm%d" % _i


def split_ops(s):
    out, cur, d = [], "", 0
    for ch in s:
        if ch == "[":
            d += 1
        elif ch == "]":
            d -= 1
        if ch == "," and d == 0:
            out.append(cur.strip())
            cur = ""
        else:
            cur += ch
    if cur.strip():
        out.append(cur.strip())
    return out


class Run:
    """symbolic execution of one straight-line run"""

    def __init__(self):
        self.reg = {}
        self.mem = {}
        self.stores = []                       # (cell text, tree, instruction index)
        self.comm = []                         # (op, first operand tree, second operand tree, instruction index)
        self.n = 0

    def r(self, name):
        k = SUB[name]
        if k not in self.reg:
            self.reg[k] = ("in", k)
        return self.reg[k]

    def cell(self, text):
        """memory operand -> a canonical cell key built from the VALUES of its address registers"""
        inner = text[text.index("[") + 1:text.rindex("]")]
        parts = re.split(r"\s*([+\-])\s*", inner)
        key = []
        sign = "+"
        for p in parts:
            if p in "+-":
                sign = p
                continue
            m = re.match(r"^(\w+)(?:\*(\d+))?$", p)
            if m and m.group(1) in SUB:
                key.append((sign, self.r(m.group(1)), m.group(2) or "1"))
            else:
                key.append((sign, p.lower()))
        size = text.split("[")[0].replace("ptr", "").strip().lower()
        return (size, tuple(key))

    def get(self, op):
        if op in SUB:
            return self.r(op)
        if "[" in op:
            c = self.cell(op)
            if c not in self.mem:
                self.mem[c] = ("load", c)
            return self.mem[c]
        return ("imm", op.lower())

    def put(self, op, v, i):
        if op in SUB:
            self.reg[SUB[op]] = v
        elif "[" in op:
            c = self.cell(op)
            self.mem[c] = v
            self.stores.append((c, v, i))

    def step(self, mn, ops, i):
        o = split_ops(ops)
        if mn in NOWRITE or mn.startswith("j") or mn.startswith("set") and False:
            return
        if mn == "lea":
            self.put(o[0], ("lea", self.cell(o[1])), i)
            return
        if mn in COPY and len(o) == 2:
            v = self.get(o[1])
            if mn in ("movzx", "movsx", "movsxd"):
                v = (mn, v)
            self.put(o[0], v, i)
            return
        if mn in ("xorps", "pxor", "xor", "xorpd") and len(o) == 2 and o[0] == o[1]:
            self.put(o[0], ("zero",), i)
            return
        name = NAME.get(mn, mn)
        if len(o) == 2:
            a, b = self.get(o[0]), self.get(o[1])
            if name in COMM:
                self.comm.append((name, a, b, i))
            self.put(o[0], (name, a, b), i)
        elif len(o) == 3:
            self.put(o[0], (name, self.get(o[1]), self.get(o[2])), i)
        elif len(o) == 1:
            self.put(o[0], (name, self.get(o[0])), i)


def canon(t):
    if not isinstance(t, tuple):
        return t
    if t and t[0] in COMM and len(t) == 3:
        a, b = canon(t[1]), canon(t[2])
        return (t[0],) + tuple(sorted((a, b), key=repr))
    return tuple(canon(x) for x in t)


def show(t, names):
    if not isinstance(t, tuple):
        return str(t)
    if t[0] == "in":
        return t[1] + "'"
    if t[0] == "load":
        return names(t[1])
    if t[0] == "imm":
        return t[1]
    if t[0] == "zero":
        return "0"
    if t[0] == "lea":
        return "&" + names(t[1])
    sym = {"fadd": "+", "fmul": "*", "fsub": "-", "fdiv": "/", "add": "+", "sub": "-", "mul": "*", "and": "&",
           "or": "|", "xor": "^"}.get(t[0])
    if sym and len(t) == 3:
        return "(%s %s %s)" % (show(t[1], names), sym, show(t[2], names))
    return "%s(%s)" % (t[0], ", ".join(show(x, names) for x in t[1:]))


def cellname(c):
    size, key = c
    s = ""
    for k in key:
        if len(k) == 3:
            base = k[1][1] + "'" if k[1][0] == "in" else "<%s>" % show(k[1], cellname)
            s += "%s%s%s" % (k[0] if s or k[0] == "-" else "", base, "" if k[2] == "1" else "*" + k[2])
        else:
            s += "%s%s" % (k[0], k[1])
    return "[%s]" % s


def rows_of(res):
    """the aligned listings as rows (mark, game instruction or None, our instruction or None); mark " " = equal"""
    import difflib
    G, O = res["G"], res["O"]
    bad_g, bad_o = set(), set()
    for tag, gs, os_ in res["diff"]:
        bad_g.update(id(g) for g in gs)
        bad_o.update(id(o) for o in os_)
    rows = []
    sm = difflib.SequenceMatcher(None, [g.key for g in G], [o.key for o in O], autojunk=False)
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        for k in range(max(i2 - i1, j2 - j1)):
            g = G[i1 + k] if i1 + k < i2 else None
            o = O[j1 + k] if j1 + k < j2 else None
            mark = " "
            if tag != "equal":
                mark = "!"
            elif (g is not None and id(g) in bad_g) or (o is not None and id(o) in bad_o):
                mark = "~"
            rows.append((mark, g, o))
    return rows


def regions(rows, gap=6):
    """differing regions as (lo, hi) index ranges over the rows; "~" rows (same instruction, other target) are
    not regions of their own"""
    idx = [i for i, d in enumerate(rows) if d[0] == "!"]
    if not idx:
        return []
    out = []
    lo = hi = idx[0]
    for i in idx[1:]:
        if i - hi <= gap and not any(flow(rows[k][1]) or flow(rows[k][2]) for k in range(hi, i)):
            hi = i
        else:
            out.append((lo, hi))
            lo = hi = i
    out.append((lo, hi))
    return out


def flow(ins):
    return ins is not None and (ins.mn in END or ins.mn.startswith("j"))


def analyse(diff, lo, hi):
    """grow [lo, hi] outward over equal rows to the enclosing straight-line run, execute both sides"""
    a = lo
    while a > 0 and diff[a - 1][0] != "!" and not flow(diff[a - 1][1]):
        a -= 1
    b = hi
    while b + 1 < len(diff) and diff[b + 1][0] != "!" and not flow(diff[b + 1][1]):
        b += 1
    g, o = Run(), Run()
    gi = oi = 0
    for d in diff[a:b + 1]:
        if d[1] is not None and not flow(d[1]):
            g.step(d[1].mn, d[1].ops, gi)
            gi += 1
        if d[2] is not None and not flow(d[2]):
            o.step(d[2].mn, d[2].ops, oi)
            oi += 1
    return a, b, g, o


def report(diff, lo, hi, out=print):
    a, b, g, o = analyse(diff, lo, hi)
    first = next((d[1] for d in diff[a:b + 1] if d[1] is not None), None)
    out("region rows %d..%d (run %d..%d, from game %#x): game %d instructions, ours %d" % (
        lo, hi, a, b, first.addr if first is not None else 0, g.n or sum(1 for d in diff[a:b + 1] if d[1] is not None),
        sum(1 for d in diff[a:b + 1] if d[2] is not None)))
    gs = {}
    for c, v, i in g.stores:
        gs[c] = (v, i)
    os_ = {}
    for c, v, i in o.stores:
        os_[c] = (v, i)
    res = {"same": 0, "commuted": 0, "different": 0, "only_game": 0, "only_ours": 0}
    for c in sorted(set(gs) | set(os_), key=lambda c: gs.get(c, os_.get(c))[1]):
        if c not in os_:
            res["only_game"] += 1
            out("  store %-22s ONLY IN THE GAME   %s" % (cellname(c), show(gs[c][0], cellname)))
        elif c not in gs:
            res["only_ours"] += 1
            out("  store %-22s ONLY IN OURS       %s" % (cellname(c), show(os_[c][0], cellname)))
        elif gs[c][0] == os_[c][0]:
            res["same"] += 1
            out("  store %-22s same      %s" % (cellname(c), show(gs[c][0], cellname)))
        elif canon(gs[c][0]) == canon(os_[c][0]):
            res["commuted"] += 1
            out("  store %-22s commuted  game %s" % (cellname(c), show(gs[c][0], cellname)))
            out("        %-22s           ours %s" % ("", show(os_[c][0], cellname)))
        else:
            res["different"] += 1
            out("  store %-22s DIFFERENT game %s" % (cellname(c), show(gs[c][0], cellname)))
            out("        %-22s           ours %s" % ("", show(os_[c][0], cellname)))
    regs = {"same": 0, "commuted": 0, "different": []}
    for k in sorted(set(g.reg) | set(o.reg)):
        gv, ov = g.reg.get(k, ("in", k)), o.reg.get(k, ("in", k))
        if gv == ov:
            regs["same"] += 1
        elif canon(gv) == canon(ov):
            regs["commuted"] += 1
        else:
            regs["different"].append(k)
    out("  registers left behind: %d same, %d commuted, different: %s" % (
        regs["same"], regs["commuted"], " ".join(regs["different"]) or "none"))
    for k in regs["different"]:
        out("      %-6s game %s" % (k, show(g.reg.get(k, ("in", k)), cellname)[:150]))
        out("      %-6s ours %s" % ("", show(o.reg.get(k, ("in", k)), cellname)[:150]))
    out("  store order game: %s" % " ".join(cellname(c) for c, v, i in g.stores))
    out("  store order ours: %s" % " ".join(cellname(c) for c, v, i in o.stores))
    go = [(n, canon(x), canon(y)) for n, x, y, i in g.comm]
    oo = [(n, canon(x), canon(y)) for n, x, y, i in o.comm]
    sw = sum(1 for t in go if (t[0], t[2], t[1]) in oo and t not in oo)
    out("  commutative operations: game %d, ours %d; with the two operands the other way round: %d" % (
        len(go), len(oo), sw))
    res["regs_different"] = regs["different"]
    res["swapped_ops"] = sw
    res["store_order_same"] = [c for c, v, i in g.stores] == [c for c, v, i in o.stores]
    return res


def compile_rows(addr, src=None, flags=None):
    """compile SRC (default: the pool draft) with the draft's own flags and align it with the game.
    -> (compare result with "rows", "G", "O"; aligned rows) or (None, error text)"""
    import pdbfull
    import rccmp
    import rcwhy
    import rccl
    import rccoff
    import rcbase
    addr = "0x%x" % int(addr, 16)
    va = int(addr, 16)
    fl = flags
    dsrc = None
    if fl is None or src is None:
        try:
            dsrc, dfl = rcwhy.draft_of(addr)            # the pool draft's own flag set, also for --src
            fl = fl or dfl
        except Exception:                               # noqa: BLE001
            pass
    if src is None:
        src = dsrc
    fl = fl or rcbase.flags_for(addr)
    fl = [f for f in fl if f != "/w"] + ["/w"]
    size = pdbfull.get(addr)["size"]
    c = rccl.compile_text(src, fl, want_obj=True)
    if c["rc"] or not c.get("obj"):
        return None, "compile failed: %s" % (c["out"] or "")[-300:]
    G = rccmp.game(va, size)
    nm = rcwhy.pick_target(c["funcs"], G, va)
    if nm is None or nm not in c["funcs"]:
        return None, "the target function is not in the object (%d functions)" % len(c["funcs"] or {})
    obj = rccoff.Obj(c["obj"])
    O = rccmp.ours(c["funcs"][nm], obj, nm, va)
    r = rccmp.compare(G, O, obj)
    r["G"], r["O"], r["name"] = G, O, nm
    return r, rows_of(r)


def run(addr, src=None, ctx=0, out=print):
    addr = "0x%x" % int(addr, 16)
    r, rows = compile_rows(addr, src)
    if r is None:
        out(rows)
        return None
    out("%s: %d rows differ" % (addr, r["rows"]))
    res = []
    for lo, hi in regions(rows):
        res.append(report(rows, lo, hi, out))
    return res


def main(argv):
    if not argv:
        print(__doc__)
        return
    src = None
    if "--src" in argv:
        src = open(argv[argv.index("--src") + 1], encoding="utf-8").read()
    run(argv[0], src)


if __name__ == "__main__":
    main(sys.argv[1:])
