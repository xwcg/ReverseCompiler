"""rcbatch: many texts in one run of the real compiler, each compared with the game's bytes.

A compiler start costs far more than one small function, so the candidates of a function (or the functions of a sample
with the same flags) go into one file, every text in a namespace of its own.  The code is taken from the object file
(one COMDAT section per function), no listing is written.

    run(items, flags) -> {key: result}      items = [(key, text, va, size)]; text = a file of the printer (rcil2c)
    result = {"ok", "rows", "diff", "err", "O", "G"} like rccmp.compile_and_compare

    rcbatch.py test [N]     functions known to be exact, compiled together: rows must stay 0, and the time
"""
import os
import re
import subprocess
import sys
import tempfile
from pathlib import Path

from rcpath import ROOT  # noqa: E402
import rccl  # noqa: E402
import rccmp  # noqa: E402
import rccoff  # noqa: E402

_EXT = re.compile(r'^extern "C" (?=[^\n]*\b(?:FUN_|DAT_|rt_fn))', re.M)
_ERR = re.compile(r"^c\.cpp\((\d+)\)\s*: (?:fatal )?error (C\d+): (.*)$", re.M)
_G = {}


def game(va, size):
    if (va, size) not in _G:
        if len(_G) > 400:
            _G.clear()
        _G[(va, size)] = rccmp.game(va, size)
    return _G[(va, size)]


def parts(text):
    """(lines that belong in front of every namespace, the rest)"""
    head, body = [], []
    for ln in text.split("\n"):
        if ln.startswith("#include") or ln.startswith("typedef ") and "struct" not in ln:
            head.append(ln)
        elif ln.startswith("typedef float") or ln.startswith("typedef signed") or ln.startswith("typedef unsigned"):
            head.append(ln)
        else:
            body.append(ln)
    return head, "\n".join(body)


def words(sec, at, n):
    return [int.from_bytes(sec.data[at + 4 * i:at + 4 * i + 4], "little", signed=True) for i in range(n)]


def tables(obj, name):
    """the exception tables the compiler wrote for the function: ([(next state, symbol of the piece | None)], [[symbol of the
    catch piece per handler] per try block]), found through the relocations of $cppxdata$, or None"""
    s = obj.by_name.get("$cppxdata$" + name)
    if s is None or s.sec <= 0:
        return None

    def at(sec, o):
        """the symbol an image-relative field names: (Sym, offset in its section)"""
        for r, i, _t in sec.relocs:
            if r == o:
                q = obj.syms.get(i)
                return q, q.value + words(sec, o, 1)[0]
        return None, 0
    sec, o = obj.secs[s.sec - 1], s.value
    n, nt = words(sec, o + 4, 1)[0], words(sec, o + 12, 1)[0]
    st, tr = [], []
    q, b = at(sec, o + 8)
    for i in range(n if q is not None else 0):
        z = obj.secs[q.sec - 1]
        st.append((words(z, b + 8 * i, 1)[0], at(z, b + 8 * i + 4)[0]))
    q, b = at(sec, o + 16)
    for i in range(nt if q is not None else 0):
        z = obj.secs[q.sec - 1]
        h, hb = at(z, b + 20 * i + 16)
        tr.append([at(obj.secs[h.sec - 1], hb + 20 * j + 12)[0] for j in range(words(z, b + 20 * i + 12, 1)[0])] if h is not None else [])
    return st, tr


def extent(obj, s):
    """the size of a piece from its unwind record (several pieces of a function share a section), or up to the next symbol: a
    piece that only jumps to a destructor has no record"""
    for z in obj.secs:
        if z.name.startswith(".pdata"):
            for k in range(0, len(z.data) - 11, 12):
                R = {r: i for r, i, _t in z.relocs}
                q = obj.syms.get(R.get(k))
                if q is not None and q.sec == s.sec and q.value + words(z, k, 1)[0] == s.value:
                    return words(z, k + 4, 1)[0] + obj.syms[R[k + 4]].value - s.value
    sec = obj.secs[s.sec - 1]
    n = min([q.value for q in obj.syms.values() if q.sec == s.sec and q.value > s.value] + [len(sec.data)])
    while n > s.value and sec.data[n - 1] in (0xcc, 0x90):
        n -= 1
    return n - s.value


def piece(obj, name, par):
    """the symbol of the code that corresponds to a cleanup or catch piece of the game: par = (parent va, kind, state or try
    block, number of the catch).  With the same number of states the state decides; else None and all pieces are candidates"""
    import rceh
    T = tables(obj, name)
    if T is None:
        return []
    st, tr = T
    x = rceh.info(par[0])
    if par[1] == "catch":
        A = [h for t in tr for h in t if h is not None]
        if len(tr) == len(x["tries"]) and par[3] < len(tr[par[2]]):
            A = [tr[par[2]][par[3]]]
        return A
    A = [a for _to, a in st if a is not None]
    if len(st) == len(x["states"]) and st[par[2]][1] is not None:
        A = [st[par[2]][1]]
    return A


def code(obj, name, va, size=None):
    """instructions of a function that has a section of its own, with relocations and jump tables (rccmp.ours without a
    listing); size: of a piece that shares its section with others"""
    loc = obj.func(name)
    if not loc:
        return None
    sec, base = loc
    data = sec.data[base:] if size is None else sec.data[base:base + size]
    end = len(data)
    for rva, sidx, rtyp in sec.relocs:                       # an image-relative reference to a label behind the code
        s = obj.syms.get(sidx)
        if rtyp == 3 and s is not None and s.sec == sec.index and rva >= base:
            t = s.value + int.from_bytes(sec.data[rva:rva + 4], "little", signed=True) - base
            if t > rva - base:
                end = min(end, t)

    class X:
        pass
    ins = []
    for i in rccmp.MD.disasm(data[:end], 0):
        x = X()
        x.off, x.raw, x.text, x.line = i.address, bytes(i.bytes), "", None
        ins.append(x)
    return rccmp.ours({"ins": ins}, obj, name, va)


LONG = 12000                                                  # a line beyond this is a value copied into itself again and again


def compile_file(text, flags, n=1):
    d, env = rccl.bin_dir(None, None)
    with tempfile.TemporaryDirectory(prefix="rcbatch-") as t:
        t = Path(t)
        (t / "c.cpp").write_text(text, encoding="utf-8", newline="\n")
        args = [str(d / "cl.exe"), "/nologo", "/c", "/w"] + [f for f in flags if f != "/w"] + \
               ["/I" + str(i) for i in rccl.INC] + ["/Fo" + str(t / "c.obj"), str(t / "c.cpp")]
        try:
            if os.name != "nt":
                sys.path.insert(0, str(ROOT / "local" / "f4check")) if str(ROOT / "local" / "f4check") not in sys.path else None
                import msvc11
                try:
                    rc, out = msvc11.run(args[1:], cwd=str(t))
                except SystemExit as e:
                    return -1, str(e), None
                o = t / "c.obj"
                return rc, out, o.read_bytes() if o.exists() and not rc else None
            p = subprocess.run(args, env=env, cwd=str(t), stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                               stderr=subprocess.STDOUT, timeout=15 + n // 2 + len(text) // 50000)
        except subprocess.TimeoutExpired:
            return -9, "timeout", None
        o = t / "c.obj"
        return p.returncode, p.stdout.decode("utf-8", "replace"), o.read_bytes() if o.exists() and not p.returncode else None


def objects(items, flags, res):
    """compile the texts together; texts with errors are taken out and the rest compiled again
    -> [(obj, {key: decorated name})]"""
    todo = list(items)
    out = []
    while todo:
        head, seen, buf, at = [], set(), [], []
        P = []
        for n, it in enumerate(todo):
            h, b = parts(it[1])
            for ln in h:
                if ln not in seen:
                    seen.add(ln)
                    head.append(ln)
            P.append(_EXT.sub(lambda m: "extern " if ";" in b[m.end():].split("\n", 1)[0] else "", b))
        buf.append("\n".join(head))
        line = buf[0].count("\n") + 2
        for n, b in enumerate(P):
            s = "namespace N%d_ {\n%s\n}" % (n, b)
            at.append((line, line + s.count("\n")))
            line += s.count("\n") + 1
            buf.append(s)
        rc, msg, obj = compile_file("\n".join(buf) + "\n", flags, len(todo))
        if obj is not None:
            o = rccoff.Obj(obj)
            nm = {}
            for s in o.syms.values():
                m = re.match(r"\?(?:\?[01])?rt_fn@(?:[TQ]_@)?N(\d+)_@@", s.name or "")
                if m and "rt_fn::FUN_" in todo[int(m.group(1))][1]:
                    m = None                                 # a member of a class of that name is the function there
                m = m or re.match(r"\?FUN_[0-9a-f]+@rt_fn@N(\d+)_@@[GOW]", s.name or "")
                if m and s.sec > 0:
                    nm[todo[int(m.group(1))][0]] = s.name
            for it in todo:
                if it[0] not in nm:
                    res[it[0]] = {"ok": False, "err": "function not in the object"}
            out.append((o, nm))
            break
        bad = {}
        for m in _ERR.finditer(msg):
            k = int(m.group(1))
            for n, (a, z) in enumerate(at):
                if a <= k <= z:
                    bad.setdefault(n, "%s: %s" % (m.group(2), m.group(3)[:200]))
                    break
        if not bad:                                          # no place given: halves
            if len(todo) == 1:
                res[todo[0][0]] = {"ok": False, "err": msg[-300:]}
                break
            h = len(todo) // 2
            out += objects(todo[:h], flags, res)
            todo = todo[h:]
            continue
        for n, e in bad.items():
            res[todo[n][0]] = {"ok": False, "err": e}
        todo = [it for n, it in enumerate(todo) if n not in bad]
    return out


def judge(o, name, va, size):
    """the comparison of one function of an object with the game's; a cleanup or catch piece is taken from the object by the
    parent's tables"""
    import rceh
    G = game(va, size)
    par = rceh.parent(va)
    if par is None:
        O = code(o, name, va)
        r = rccmp.compare(G, O, o)
        r.update(ok=True, O=O, G=G)
        return r
    best = None
    for s in piece(o, name, par):
        if s is None or not extent(o, s):
            continue
        O = code(o, s.name, va, extent(o, s))
        r = rccmp.compare(G, O, o)
        r.update(ok=True, O=O, G=G)
        if best is None or r["rows"] < best["rows"]:
            best = r
    return best or {"ok": False, "err": "no such piece in the object"}


def grown(x):
    """a text in which a value used many times was written out at every use, again and again: the compiler takes minutes for it"""
    return len(x) > LONG and max(map(len, x.split("\n"))) > LONG


def run(items, flags, per=60):
    """items = [(key, text, va, size)] -> {key: result}"""
    import rcobj
    res = {k: {"ok": False, "err": "text grown"} for k, x, _v, _s in items if grown(x)}
    items = [(k, rcobj.raised(x, va), va, size) for k, x, va, size in items if k not in res]
    for i in range(0, len(items), per):
        part = items[i:i + per]
        by = {it[0]: it for it in part}
        for o, nm in objects(part, flags, res):
            for k, name in nm.items():
                _k, _t, va, size = by[k]
                try:
                    r = judge(o, name, va, size)
                except Exception as e:                       # one text must not stop the others
                    r = {"ok": False, "err": "compare: %s %s" % (type(e).__name__, str(e)[:120])}
                res[k] = r
    return res


def test(n):
    import json
    import time
    import rcprint
    import rctruth
    F = {}
    d = ROOT / "runs" / "fix" / "GlobalOptimize_leave"
    for p in sorted(os.listdir(d)):
        if not p.endswith(".json"):
            continue
        j = json.load(open(d / p))
        if j.get("code") is True and j.get("text"):
            a = p[:-5]
            c = rcprint.truth_cap(a)
            F.setdefault(tuple(c["flags"]), []).append((a, j["text"], int(a, 16), rctruth.size_of(a)))
    t0, tot, bad = time.time(), 0, []
    for fl, L in F.items():
        L = L[:n]
        r = run(L, list(fl))
        tot += len(L)
        bad += [(a, r[a].get("rows"), r[a].get("err")) for a, *_ in L if r[a].get("rows") != 0]
        print(" ".join(fl), len(L), "not exact", sum(r[a].get("rows") != 0 for a, *_ in L), flush=True)
    print("%d texts, %d not exact, %.1f s" % (tot, len(bad), time.time() - t0))
    for b in bad[:20]:
        print(b)


if __name__ == "__main__":
    if sys.argv[1] == "test":
        test(int(sys.argv[2]) if len(sys.argv) > 2 else 1000)
