#!/usr/bin/env python3
"""rctrace: the real compiler under the Win32 debug API, with Python hooks at c2.dll functions.

Own instrument of the RC core (no third-party tracer, no c2scope code): a breakpoint at a function's entry (VA from
the decompile index, image base 0x10000000), an optional hook at its return, and readers for the compiler's own
records.  It OBSERVES what the real compiler decides; rules read from the decompile are checked against it.

    t = Tracer(patch=None)
    t.on("NColProcessCandidate", enter=lambda t, c: ..., leave=lambda t, c, saved: ...)
    res = t.run(source_text, ["/O2"])          # like rccl.compile_text, with the hooks fired on the way

In a hook: c.ecx / c.edx / c.eax / c.esp ... (registers), t.u32(a) / t.i32(a) / t.u16(a) / t.u8(a) / t.mem(a, n) /
t.cstr(a), t.arg(c, i) (stack argument i >= 0 of a __fastcall function, at its entry), t.tls() (c2's thread data
block of the current thread), t.va(x) (preferred VA -> address in the process).  `enter` may return a value; it is
handed to `leave` as `saved`.

CLI:  rctrace.py count FILE.cpp NAME [NAME ...]     how often each function is entered (smoke test)
"""
import ctypes
import os
import struct
import subprocess
import sys
import tempfile
import time
from ctypes import wintypes as wt
from pathlib import Path

import c2read  # noqa: E402
import rccl  # noqa: E402

PREF_BASE = 0x10000000
DEBUG_ONLY_THIS_PROCESS = 0x2
EXCEPTION_DEBUG_EVENT, CREATE_THREAD_DEBUG_EVENT, CREATE_PROCESS_DEBUG_EVENT = 1, 2, 3
EXIT_THREAD_DEBUG_EVENT, EXIT_PROCESS_DEBUG_EVENT, LOAD_DLL_DEBUG_EVENT = 4, 5, 6
DBG_CONTINUE, DBG_EXCEPTION_NOT_HANDLED = 0x00010002, 0x80010001
STATUS_BREAKPOINT, STATUS_SINGLE_STEP = 0x80000003, 0x80000004
STATUS_WX86_BREAKPOINT, STATUS_WX86_SINGLE_STEP = 0x4000001F, 0x4000001E
WOW64_CONTEXT_ALL = 0x00010007      # i386 | control | integer | segments

if os.name == "nt":
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)


    def _proto(name, res, *args):
        f = getattr(k32, name)
        f.restype = res
        f.argtypes = list(args)
        return f


    _H, _P, _SZ = wt.HANDLE, ctypes.c_void_p, ctypes.c_size_t
    WaitForDebugEvent = _proto("WaitForDebugEvent", wt.BOOL, _P, wt.DWORD)
    ContinueDebugEvent = _proto("ContinueDebugEvent", wt.BOOL, wt.DWORD, wt.DWORD, wt.DWORD)
    ReadProcessMemory = _proto("ReadProcessMemory", wt.BOOL, _H, _P, _P, _SZ, ctypes.POINTER(_SZ))
    WriteProcessMemory = _proto("WriteProcessMemory", wt.BOOL, _H, _P, _P, _SZ, ctypes.POINTER(_SZ))
    FlushInstructionCache = _proto("FlushInstructionCache", wt.BOOL, _H, _P, _SZ)
    Wow64GetThreadContext = _proto("Wow64GetThreadContext", wt.BOOL, _H, _P)
    Wow64SetThreadContext = _proto("Wow64SetThreadContext", wt.BOOL, _H, _P)
    Wow64GetThreadSelectorEntry = _proto("Wow64GetThreadSelectorEntry", wt.BOOL, _H, wt.DWORD, _P)
    GetFinalPathNameByHandleW = _proto("GetFinalPathNameByHandleW", wt.DWORD, _H, wt.LPWSTR, wt.DWORD, wt.DWORD)
    CloseHandle = _proto("CloseHandle", wt.BOOL, _H)
    TerminateProcess = _proto("TerminateProcess", wt.BOOL, _H, wt.UINT)
    SuspendThread = _proto("SuspendThread", wt.DWORD, _H)
    ResumeThread = _proto("ResumeThread", wt.DWORD, _H)


class Ctx:
    """32-bit register state of the stopped thread (a WOW64_CONTEXT)."""
    _OFF = {"fs": 144, "edi": 156, "esi": 160, "ebx": 164, "edx": 168, "ecx": 172, "eax": 176, "ebp": 180,
            "eip": 184, "eflags": 192, "esp": 196}

    def __init__(self):
        self.buf = ctypes.create_string_buffer(716)
        struct.pack_into("<I", self.buf, 0, WOW64_CONTEXT_ALL)
        self.dirty = False

    def __getattr__(self, k):
        try:
            return struct.unpack_from("<I", self.buf, Ctx._OFF[k])[0]
        except KeyError:
            raise AttributeError(k)

    def set(self, k, v):
        """change a register; a hook's change is written back to the thread when the hook returns"""
        struct.pack_into("<I", self.buf, Ctx._OFF[k], v & 0xffffffff)
        self.dirty = True


def tls_index_va(dll):
    """Preferred VA of the module's _tls_index, from its PE TLS directory."""
    pe = Path(dll).read_bytes()
    e = struct.unpack_from("<I", pe, 0x3c)[0]
    opt = e + 24
    base = struct.unpack_from("<I", pe, opt + 28)[0]
    rva = struct.unpack_from("<I", pe, opt + 96 + 9 * 8)[0]
    if not rva:
        raise ValueError("no TLS directory in %s" % dll)
    off = rccl._va2off(pe, base + rva)
    return struct.unpack_from("<I", pe, off + 8)[0]


class Tracer:
    def __init__(self, patch=None, extra=None):
        self.patch, self.extra = patch, extra
        self.hooks = {}                      # preferred VA -> [(enter, leave)]
        self.unarmed = set()                 # hooked addresses whose breakpoint waits for arm()
        self._rows = None
        self.hits = 0

    # ---- setup
    def addr(self, name):
        if isinstance(name, int):
            return name
        if self._rows is None:
            self._rows = c2read.load()[1]
        hits = [r for r in self._rows if r[2] == name] or c2read.find(self._rows, name)
        if len(hits) != 1:
            raise KeyError("%s: %d functions (%s)" % (name, len(hits), ", ".join(h[0] for h in hits[:6])))
        return int(hits[0][0], 16)

    def on(self, name, enter=None, leave=None, armed=True):
        """armed=False: the hook exists but its breakpoint is only put in by arm() (from another hook)"""
        va = self.addr(name)
        self.hooks.setdefault(va, []).append((enter, leave))
        if not armed:
            self.unarmed.add(va)

    def arm(self, name):
        """put a hook's breakpoint in; call from another address's hook (never while this address is being
        stepped over). A hit costs two debug events and a suspend / resume of every other thread, so a hook that
        matters only inside one function is armed while that function is compiled."""
        va = self.addr(name)
        a = va + self.delta
        if a not in self.bps:
            self.bps[a] = {"orig": self.mem(a, 1), "kind": "entry", "va": va}
            self.ever.add(a)
            self._write(a, b"\xcc")

    def disarm(self, name):
        va = self.addr(name)
        a = va + self.delta
        bp = self.bps.get(a)
        if bp is not None and bp["kind"] == "entry":
            if a not in self.pending.values():
                self._write(a, bp["orig"])
            del self.bps[a]

    # ---- memory of the compiler process
    def mem(self, a, n):
        buf = ctypes.create_string_buffer(n)
        got = _SZ()
        if not ReadProcessMemory(self.hproc, _P(a), buf, n, ctypes.byref(got)) or got.value != n:
            raise MemoryError("read %#x + %d" % (a, n))
        return buf.raw

    def u32(self, a):
        return struct.unpack("<I", self.mem(a, 4))[0]

    def i32(self, a):
        return struct.unpack("<i", self.mem(a, 4))[0]

    def u16(self, a):
        return struct.unpack("<H", self.mem(a, 2))[0]

    def u8(self, a):
        return self.mem(a, 1)[0]

    def cstr(self, a, maxlen=200):
        try:
            b = self.mem(a, maxlen)
        except MemoryError:
            b = b""
            for i in range(maxlen):
                try:
                    ch = self.mem(a + i, 1)
                except MemoryError:
                    break
                b += ch
                if ch == b"\0":
                    break
        return b.split(b"\0", 1)[0].decode("latin-1")

    def _write(self, a, b):
        got = _SZ()
        if not WriteProcessMemory(self.hproc, _P(a), b, len(b), ctypes.byref(got)) or got.value != len(b):
            raise MemoryError("write %#x" % a)
        FlushInstructionCache(self.hproc, _P(a), len(b))

    def poke(self, a, b):
        """write bytes into the compiler's memory (data, not code under a breakpoint)"""
        self._write(a, bytes(b))

    def poke32(self, a, v):
        self._write(a, struct.pack("<I", v & 0xffffffff))

    def va(self, x):
        return x + self.delta

    def arg(self, c, i):
        return self.u32(c.esp + 4 + 4 * i)

    def tls(self, tid=None):
        tid = tid or self.tid
        if tid not in self._tls:
            c = self._getctx(tid)
            ldt = ctypes.create_string_buffer(8)
            if not Wow64GetThreadSelectorEntry(self.threads[tid], c.fs, ldt):
                raise OSError("selector entry")
            _lim, blo, bmid, _f1, _f2, bhi = struct.unpack("<HHBBBB", ldt.raw)
            teb = blo | bmid << 16 | bhi << 24
            self._tls[tid] = self.u32(self.u32(teb + 0x2c) + 4 * self.u32(self.va(self._tlsidx)))
        return self._tls[tid]

    # ---- the run
    def run(self, text, flags, inc=None, timeout=300, want_obj=False):
        d, env = rccl.bin_dir(self.patch, self.extra)
        self._tlsidx = tls_index_va(d / "c2.dll")
        with tempfile.TemporaryDirectory(prefix="rctr-") as t:
            t = Path(t)
            (t / "c.cpp").write_text(text, encoding="utf-8", newline="\n")
            args = [str(d / "cl.exe"), "/nologo", "/c", "/W3"] + list(flags) + \
                   ["/I" + str(i) for i in (inc or rccl.INC)] + \
                   ["/FAsc", "/Fa" + str(t / "c.asm"), "/Fo" + str(t / "c.obj"), str(t / "c.cpp")]
            with open(t / "out.txt", "wb") as fo:
                p = subprocess.Popen(args, env=env, cwd=str(t), stdin=subprocess.DEVNULL, stdout=fo,
                                     stderr=subprocess.STDOUT, creationflags=DEBUG_ONLY_THIS_PROCESS)
                try:
                    rc = self._loop(p, timeout)
                finally:
                    if p.poll() is None:
                        p.kill()
                        # a hook that raised leaves the compiler stopped inside a debug event: it cannot die until
                        # the debugger lets go, and p.wait() would block for ever (seen 2026-12-22)
                        k32.DebugActiveProcessStop(p.pid)
                    try:
                        p.wait(timeout=20)
                    except subprocess.TimeoutExpired:
                        pass
            out = (t / "out.txt").read_text("utf-8", "replace")
            lst = (t / "c.asm").read_text(encoding="latin-1") if (t / "c.asm").exists() else None
            r = {"rc": rc, "out": out, "listing": lst, "funcs": rccl.parse_listing(lst) if lst else {}}
            if want_obj and (t / "c.obj").exists():
                r["obj"] = (t / "c.obj").read_bytes()
            return r

    def _getctx(self, tid):
        c = Ctx()
        if not Wow64GetThreadContext(self.threads[tid], c.buf):
            raise OSError("get context: %d" % ctypes.get_last_error())
        return c

    def _loop(self, p, timeout):
        self.passed, self.tids = [], set()
        self.step, self.ever, self.deferred = None, set(), 0
        self.hproc, self.threads, self.bps, self.pending, self.frames = None, {}, {}, {}, {}
        self._tls, self.delta, self.c2base = {}, 0, None
        ev = ctypes.create_string_buffer(176)
        deadline = time.time() + timeout
        rc = None
        while True:
            if not WaitForDebugEvent(ev, 500):
                if time.time() > deadline and self.hproc:
                    TerminateProcess(self.hproc, 9)
                    rc = -9
                if p.poll() is not None and self.hproc is None:
                    return p.returncode
                continue
            code, pid, tid = struct.unpack_from("<III", ev, 0)
            self.tid = tid
            cont = DBG_CONTINUE
            if code == CREATE_PROCESS_DEBUG_EVENT:
                hfile, self.hproc, hthread = struct.unpack_from("<QQQ", ev, 16)
                self.threads[tid] = hthread
                if hfile:
                    CloseHandle(hfile)
            elif code == CREATE_THREAD_DEBUG_EVENT:
                self.threads[tid] = struct.unpack_from("<Q", ev, 16)[0]
                if self.step is not None and SuspendThread(self.threads[tid]) != 0xffffffff:
                    self.step["susp"].append(tid)
            elif code == EXIT_THREAD_DEBUG_EVENT:
                self.threads.pop(tid, None)
            elif code == LOAD_DLL_DEBUG_EVENT:
                hfile, base = struct.unpack_from("<QQ", ev, 16)
                name = ""
                if hfile:
                    buf = ctypes.create_unicode_buffer(600)
                    if GetFinalPathNameByHandleW(hfile, buf, 600, 0):
                        name = buf.value
                    CloseHandle(hfile)
                if name.lower().endswith("\\c2.dll"):
                    self.c2base, self.delta = base, base - PREF_BASE
                    for va in self.hooks:
                        if va in self.unarmed:
                            continue
                        a = va + self.delta
                        self.bps[a] = {"orig": self.mem(a, 1), "kind": "entry", "va": va}
                        self.ever.add(a)
                        self._write(a, b"\xcc")
            elif code == EXCEPTION_DEBUG_EVENT:
                xcode, _xflags, _xrec, xaddr = struct.unpack_from("<IIQQ", ev, 16)
                if xcode == STATUS_WX86_BREAKPOINT and xaddr in self.bps:
                    self._hit(tid, xaddr)
                elif xcode == STATUS_WX86_BREAKPOINT and xaddr in self.ever:
                    # our breakpoint was removed after this thread had already run into it: run the real byte
                    c = self._getctx(tid)
                    c.set("eip", xaddr)
                    Wow64SetThreadContext(self.threads[tid], c.buf)
                    self.deferred += 1
                elif xcode in (STATUS_WX86_BREAKPOINT, STATUS_BREAKPOINT):
                    pass                                   # the loader's own breakpoints
                elif xcode in (STATUS_WX86_SINGLE_STEP, STATUS_SINGLE_STEP) and tid in self.pending:
                    a = self.pending.pop(tid)
                    if a in self.bps:
                        self._write(a, b"\xcc")
                    st, self.step = self.step, None
                    for t2 in (st["susp"] if st else ()):
                        if t2 in self.threads:
                            ResumeThread(self.threads[t2])
                else:
                    cont = DBG_EXCEPTION_NOT_HANDLED
                    if len(self.passed) < 50:               # exceptions handed back to the compiler (diagnosis)
                        self.passed.append((xcode, xaddr, tid, self.hits))
            elif code == EXIT_PROCESS_DEBUG_EVENT:
                if rc is None:
                    rc = struct.unpack_from("<I", ev, 16)[0]
                ContinueDebugEvent(pid, tid, DBG_CONTINUE)
                return rc
            ContinueDebugEvent(pid, tid, cont)

    def _hit(self, tid, addr):
        c = self._getctx(tid)
        c.set("eip", addr)
        if self.step is not None:
            # another thread is between "byte restored" and "byte put back": this one waits and hits again
            if not Wow64SetThreadContext(self.threads[tid], c.buf):
                raise OSError("set context: %d" % ctypes.get_last_error())
            if tid not in self.step["susp"] and SuspendThread(self.threads[tid]) != 0xffffffff:
                self.step["susp"].append(tid)
            self.deferred += 1
            return
        self.hits += 1
        self.tids.add(tid)
        bp = self.bps[addr]
        self.step = {"tid": tid, "addr": addr,
                     "susp": [t2 for t2, h in self.threads.items() if t2 != tid and SuspendThread(h) != 0xffffffff]}
        self._write(addr, bp["orig"])
        c.set("eflags", c.eflags | 0x100)
        self.pending[tid] = addr
        if not Wow64SetThreadContext(self.threads[tid], c.buf):
            raise OSError("set context: %d" % ctypes.get_last_error())
        c.dirty = False
        fr = self.frames.setdefault(tid, [])
        if bp["kind"] == "entry":
            for enter, leave in self.hooks[bp["va"]]:
                saved = enter(self, c) if enter else None
                if leave:
                    ret = self.u32(c.esp)
                    fr.append((c.esp, ret, leave, saved))
                    b = self.bps.get(ret)
                    if b is None:
                        self.bps[ret] = {"orig": self.mem(ret, 1), "kind": "ret", "n": 1}
                        self.ever.add(ret)
                        self._write(ret, b"\xcc")
                    elif b["kind"] == "ret":
                        b["n"] += 1
        else:
            while fr and fr[-1][0] < c.esp:
                _esp, ret, leave, saved = fr.pop()
                b = self.bps.get(ret)
                if b is not None and b["kind"] == "ret":
                    b["n"] -= 1
                    if b["n"] <= 0:
                        if ret != addr:
                            self._write(ret, b["orig"])
                        del self.bps[ret]
                if ret == addr:
                    leave(self, c, saved)
        if c.dirty and not Wow64SetThreadContext(self.threads[tid], c.buf):
            raise OSError("set context: %d" % ctypes.get_last_error())


def main(argv):
    if len(argv) >= 3 and argv[0] == "count":
        t = Tracer()
        n = {}
        for name in argv[2:]:
            n[name] = 0
            t.on(name, enter=lambda t, c, k=name: n.__setitem__(k, n[k] + 1))
        t0 = time.time()
        r = t.run(Path(argv[1]).read_text(encoding="utf-8"), ["/O2"])
        print("rc", r["rc"], "functions", len(r["funcs"]), "hits", t.hits, "%.2f s" % (time.time() - t0))
        for k, v in n.items():
            print("  %-36s %d" % (k, v))
        if r["rc"]:
            print(r["out"][:600])
        return 0
    print(__doc__)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
