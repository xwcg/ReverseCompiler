"""The real compiler as an oracle, stock or with single passes switched off by a byte patch of c2.dll.

Nothing here models the compiler: it runs cl.exe 17.00.61030 (local/vs2012) and reads its own /FAsc listing.
A patch set is a copy of the compiler's bin directory (17 MB) under local/patched/bin/<key>/ with bytes of c2.dll
replaced at given virtual addresses (image base 0x10000000, the addresses of local/c2decomp).

  python rc/rccl.py FILE.cpp [--flags "/O2 /GS- ..."] [--patch nosched] [--func NAME]   listing of one function

PATCHES (each from the decompiled code, named in docs/compiler/rc_passes.md):
  nosched   Schedule (100bf7e0, called only from dop2_PreEncode) returns at once: the emitted order is the
            order the instructions had after register allocation and the late optimizer.
  nolgo / nopeeps / nocodemotion / nolabels / noprolog / nofoldcheap / nosubsume: the pass named in PATCHES
            returns at once (measured effect per pass: docs/compiler/rc_passes.md section 4).
"""
import hashlib
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

from rcpath import ROOT  # noqa: E402
sys.path.insert(0, str(ROOT / "local" / "f4check"))
import rcpath  # noqa: E402,F401  (says where the compiler is)
import msvc11  # noqa: E402

BIN = ROOT / "local" / "patched" / "bin"
INC = [ROOT / "local" / "f4check" / "include"]
PATCHES = {
    "nosched": [(0x100bf7e0, b"\xc3")],          # Schedule(func, int)
    "nolgo": [(0x1007bac0, b"\xc2\x08\x00")],    # LateGlobalOptimize(func, int, int, int): two stack arguments
    "nopeeps": [(0x100805c0, b"\xc3")],          # Peeps(func): the post-lowering peepholes
    "nocodemotion": [(0x10048d90, b"\xc3")],     # FgCodeMotion(func)
    "nolabels": [(0x100b2c30, b"\xc3")],         # FgCoalesceLabels(func)
    "noprolog": [(0x100487a0, b"\xc3")],         # MdmOptimizeProlog(func)
    "nofoldcheap": [(0x10066040, b"\xc3")],      # NColFoldTooCheap(n): register allocator's cheap-fold step
    "nosubsume": [(0x1009ab40, b"\xc3")],        # NColSubsumption(n)
}


def _va2off(pe, va):
    e_lfanew = struct.unpack_from("<I", pe, 0x3c)[0]
    nsec = struct.unpack_from("<H", pe, e_lfanew + 6)[0]
    opt = struct.unpack_from("<H", pe, e_lfanew + 20)[0]
    base = struct.unpack_from("<I", pe, e_lfanew + 24 + 28)[0]
    sec = e_lfanew + 24 + opt
    for i in range(nsec):
        vsz, rva, rsz, raw = struct.unpack_from("<IIII", pe, sec + i * 40 + 8)
        if rva <= va - base < rva + max(vsz, rsz):
            return va - base - rva + raw
    raise ValueError("va %x not in a section" % va)


def stock():
    cl, env = msvc11.environment()
    return Path(str(cl)).parent, env


def bin_dir(patch=None, extra=None):
    """Directory holding cl.exe: the stock one, or a patched copy (patch = a PATCHES key, or several joined by +;
    extra = [(va, bytes)] for an ad hoc patch, keyed by its hash)."""
    sdir, env = stock()
    edits = []
    for k in (patch.split("+") if patch else []):
        edits += PATCHES[k]
    edits += list(extra or [])
    if not edits:
        return sdir, env
    key = (patch or "x") + ("" if not extra else "_" + hashlib.sha1(repr(extra).encode()).hexdigest()[:8])
    d = BIN / key
    mark = d / ".patched"
    want = repr(sorted(edits))
    if not mark.exists() or mark.read_text() != want:
        if d.exists():
            shutil.rmtree(d)
        shutil.copytree(sdir, d)
        pe = bytearray((d / "c2.dll").read_bytes())
        for va, b in edits:
            o = _va2off(pe, va)
            pe[o:o + len(b)] = b
        (d / "c2.dll").write_bytes(bytes(pe))
        mark.write_text(want)
    env = dict(env)
    env["PATH"] = str(d) + os.pathsep + env.get("PATH", "")
    return d, env


class Ins:
    __slots__ = ("off", "raw", "text", "line", "label", "file")

    def __init__(self, off, raw, text, line, label=None, file=None):
        self.off, self.raw, self.text, self.line, self.label, self.file = off, raw, text, line, label, file

    def __repr__(self):
        return "%04x L%s %s" % (self.off, self.line, self.text)


_INS = re.compile(r"^  ([0-9a-f]{5})\t((?:[0-9a-f]{2} ?)+?)\s*(?:\t ?(\S.*))?$")
_CONT = re.compile(r"^\t((?:[0-9a-f]{2} ?)+?)\s*(?:\t+ ?(\S.*))?$")
_LINE = re.compile(r"^; (\d+)\s+:")
_LINE2 = re.compile(r"^; Line (\d+)")
_FILE = re.compile(r"^; File (.*)$")
_PROC = re.compile(r"^(\S+)\s+PROC\b")
_ENDP = re.compile(r"^(\S+)\s+ENDP\b")
_LAB = re.compile(r"^(\$\S+):")
_SLOT = re.compile(r"^(\S+) = (-?\d+)")


def _clean(t):
    return re.sub(r"\s+", " ", (t or "").split(";")[0].replace("\t", " ")).strip()


def parse_listing(txt):
    """{decorated name: {"ins": [Ins], "slots": {name: frame offset}, "labels": {name: off}}} from a /FAsc listing.
    A long instruction is split over two lines (bytes, then the rest of the bytes with the text); a source line is
    announced as `; N : text` and holds for the instructions after it (several announced in a row: the last one,
    which is what the line table says; the earlier ones own no instruction)."""
    out = {}
    cur = None
    line = None
    file = None
    slots = {}
    pend_label = None
    for raw in txt.split("\n"):
        raw = raw.rstrip("\r")
        if not raw.startswith(";"):
            m = _PROC.match(raw)
            if m:
                cur = {"ins": [], "slots": slots, "labels": {}}
                out[m.group(1)] = cur
                slots = {}
                line = None
                continue
            if _ENDP.match(raw):
                cur = None
                continue
        if cur is None:
            m = _SLOT.match(raw)
            if m:
                slots[m.group(1)] = int(m.group(2))
            elif "SEGMENT" in raw and not raw.startswith(";"):
                slots = {}
            m = _FILE.match(raw)
            if m:
                file = m.group(1).strip()
            continue
        m = _LINE.match(raw) or _LINE2.match(raw)
        if m:
            line = int(m.group(1))
            continue
        m = _FILE.match(raw)
        if m:
            file = m.group(1).strip()
            continue
        m = _LAB.match(raw)
        if m:
            pend_label = m.group(1)
            continue
        m = _INS.match(raw)
        if m:
            off = int(m.group(1), 16)
            b = bytes.fromhex(m.group(2).replace(" ", ""))
            if pend_label:
                cur["labels"][pend_label] = off
            cur["ins"].append(Ins(off, b, _clean(m.group(3)), line, pend_label, file))
            pend_label = None
            continue
        m = _CONT.match(raw)
        if m and cur["ins"]:
            x = cur["ins"][-1]
            x.raw += bytes.fromhex(m.group(1).replace(" ", ""))
            if m.group(2) and not x.text:
                x.text = _clean(m.group(2))
    return out


def compile_text(text, flags, patch=None, extra=None, inc=None, want_obj=False, timeout=300):
    """-> {"rc", "out", "listing" (text or None), "funcs" (parse_listing), "obj" (bytes, when want_obj)}"""
    d, env = bin_dir(patch, extra)
    with tempfile.TemporaryDirectory(prefix="rccl-") as t:
        t = Path(t)
        (t / "c.cpp").write_text(text, encoding="utf-8", newline="\n")
        args = [str(d / "cl.exe"), "/nologo", "/c", "/W3"] + list(flags) + ["/I" + str(i) for i in (inc or INC)] + \
               ["/FAsc", "/Fa" + str(t / "c.asm"), "/Fo" + str(t / "c.obj"), str(t / "c.cpp")]
        try:
            if os.name != "nt":
                rc, out = msvc11.run(args[1:], cwd=str(t))
            else:
                p = subprocess.run(args, env=env, cwd=str(t), stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                   stderr=subprocess.STDOUT, timeout=timeout)
                rc, out = p.returncode, p.stdout.decode("utf-8", "replace")
        except subprocess.TimeoutExpired:
            return {"rc": -9, "out": "timeout", "listing": None, "funcs": {}}
        lst = (t / "c.asm").read_text(encoding="latin-1") if (t / "c.asm").exists() else None
        res = {"rc": rc, "out": out, "listing": lst, "funcs": parse_listing(lst) if lst else {}}
        if want_obj and (t / "c.obj").exists():
            res["obj"] = (t / "c.obj").read_bytes()
        return res


def pick(funcs, name):
    """the function whose decorated name contains `name` (longest body on ties)"""
    c = [(len(v["ins"]), k) for k, v in funcs.items() if name in k]
    return max(c)[1] if c else None


def main(argv):
    f = argv[0]
    flags = ["/O2", "/GS-", "/MD", "/EHsc", "/GR"]
    patch = func = None
    i = 1
    while i < len(argv):
        if argv[i] == "--flags":
            flags = argv[i + 1].split()
            i += 2
        elif argv[i] == "--patch":
            patch = argv[i + 1]
            i += 2
        elif argv[i] == "--func":
            func = argv[i + 1]
            i += 2
        else:
            i += 1
    r = compile_text(Path(f).read_text(encoding="utf-8", errors="replace"), flags, patch)
    if r["rc"]:
        print(r["out"][-2000:])
        return
    names = [func and pick(r["funcs"], func)] if func else sorted(r["funcs"], key=lambda k: -len(r["funcs"][k]["ins"]))[:1]
    for n in names:
        if not n:
            continue
        print("== %s: %d instructions" % (n, len(r["funcs"][n]["ins"])))
        for x in r["funcs"][n]["ins"]:
            print("%05x L%-5s %-22s %s%s" % (x.off, x.line, x.raw.hex()[:22], (x.label + ": ") if x.label else "", x.text))


if __name__ == "__main__":
    main(sys.argv[1:])
