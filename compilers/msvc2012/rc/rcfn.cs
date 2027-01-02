/// <summary>Game function as data for the reverse compiler: instructions (own operand records over capstone), basic blocks,
/// stack-pointer offsets and the frame's memory objects. No third-party lifter.
/// 
/// Offsets of stack locations are relative to the stack pointer at function entry (E): [E+0] = return address,
/// [E+8 .. E+0x28) = the four home slots, [E+0x28 ..) = stack parameters, negative = this function's frame.</summary>
public static partial class rcfn {
    public static readonly Cs MD = new(64);

    public static readonly Lst<string> G64 = "rax rcx rdx rbx rsp rbp rsi rdi r8 r9 r10 r11 r12 r13 r14 r15".Words();
    /// <summary>capstone register name -> (canonical 64-bit name, bits, high byte)</summary>
    public static readonly Dict<string, (string, long, bool)> REG = registers();
    // rcfn.py:20
    static Dict<string, (string, long, bool)> registers() {
        Dict<string, (string, long, bool)> REG = new();
        foreach (var _n in G64) REG[_n] = (_n, 64, false);
        foreach (var (_n64, _n) in zip(G64, "eax ecx edx ebx esp ebp esi edi r8d r9d r10d r11d r12d r13d r14d r15d".Words())) REG[_n] = (_n64, 32, false);
        foreach (var (_n64, _n) in zip(G64, "ax cx dx bx sp bp si di r8w r9w r10w r11w r12w r13w r14w r15w".Words())) REG[_n] = (_n64, 16, false);
        foreach (var (_n64, _n) in zip(G64, "al cl dl bl spl bpl sil dil r8b r9b r10b r11b r12b r13b r14b r15b".Words())) REG[_n] = (_n64, 8, false);
        foreach (var (_n64, _n) in zip(G64, "ah ch dh bh".Words())) REG[_n] = (_n64, 8, true);
        foreach (var _i in range(16)) REG[$"xmm{_i}"] = ($"xmm{_i}", 128, false);
        return REG;
    }

    public static readonly Lst<string> ARG_G = ["rcx", "rdx", "r8", "r9"];
    public static readonly Lst<string> ARG_X = ["xmm0", "xmm1", "xmm2", "xmm3"];
    public static readonly Lst<string> VOLATILE = ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11", .. range(6).Select(i => $"xmm{i}")];
    public static readonly Lst<string> SAVED = ["rbx", "rbp", "rsi", "rdi", "r12", "r13", "r14", "r15", .. range(6, 16).Select(i => $"xmm{i}")];
    public static readonly Dict<string, string> CC = new([("o", "o"), ("no", "no"), ("b", "b"), ("c", "b"), ("nae", "b"), ("ae", "ae"), ("nb", "ae"), ("nc", "ae"), ("e", "e"), ("z", "e"),
        ("ne", "ne"), ("nz", "ne"), ("be", "be"), ("na", "be"), ("a", "a"), ("nbe", "a"), ("s", "s"), ("ns", "ns"), ("p", "p"), ("pe", "p"),
        ("np", "np"), ("po", "np"), ("l", "l"), ("nge", "l"), ("ge", "ge"), ("nl", "ge"), ("le", "le"), ("ng", "le"), ("g", "g"),
        ("nle", "g")]);
    public static readonly Dict<string, string> NEG = new([("o", "no"), ("no", "o"), ("b", "ae"), ("ae", "b"), ("e", "ne"), ("ne", "e"), ("be", "a"), ("a", "be"), ("s", "ns"), ("ns", "s"),
        ("p", "np"), ("np", "p"), ("l", "ge"), ("ge", "l"), ("le", "g"), ("g", "le")]);

    /// <summary>/GS: the security cookie and the function that tests it</summary>
    public static long COOKIE => rcpe.guard().cookie;
    public static long CHECK => rcpe.guard().check;

    /// <summary>the runtime functions the headers of Visual C++ 2012 declare `__declspec(noreturn)`</summary>
    static readonly Rx GONE = re.compile(@"^(?:_CxxThrowException|_?exit|abort|longjmp|_invoke_watson|_invalid_parameter_noinfo_noreturn|_com_(?:issue|raise)_error|\?(?:terminate|unexpected|_X(?:bad_alloc|bad_function_call|invalid_argument|length_error|out_of_range|overflow_error|regex_error|runtime_error)|_Rethrow_future_exception|_Rng_abort|_Throw_future_error|_com_(?:issue|raise)_error)@.*)$");
    /// <summary>is `f` (FUN_ and an address: a slot of the import table, a jump to one or a runtime function known by name) declared without return by the headers?  The declaration alone changes the
    /// caller: RdrFunction 1014a5a0 puts the jump 0x54e behind the call, so a value set in front of it does not live on into the code behind, and the cells ColorStackElements 100e1b40 hands out change</summary>
    public static bool vanishes(string f) {
        if (re.match(@"^FUN_([0-9a-f]+)$", f) is not { } m) return GONE.match(f) is not null;
        return rcpe.called(int64(m.g(1), 16)) is { } n && GONE.match(n) is not null;
    }
    /// <summary>callers and the callees whose calls left a scratch register standing that the caller reads behind the call: the compiler knew those callees as static functions of the same file
    /// compiled before the caller (LoAddCallScratchRegs 100be5f0 asks for a function symbol of class 4 with call-graph information: probes runs/low/claude/pa/kx/k1.cpp, k2.cpp, only `static` callees)</summary>
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<long, HashSet<long>> KNOWNBY = new();
    public static void knownby(long caller, long callee) { var S = KNOWNBY.GetOrAdd(caller, _ => new()); lock (S) S.Add(callee); }
    /// <summary>does the code behind the call at ins[k] read a scratch register the callee leaves alone before writing it?  Only then did the compiler rely on the callee's register set (13.53): a
    /// register no one reads behind the call is of no meaning there, and leaving it standing would only tie unrelated values together (partial writes, arguments of later calls).  The ways on: both
    /// sides of a conditional jump (review 13: a read on the taken side only), at most 96 instructions, up to `ret`, a jump through a register, or the next call or tail jump, which read a kept
    /// argument register when the callee's own scan says it reads it (review 13: a kept register handed on as an argument)</summary>
    public static bool carries(Lst<Ins> ins, long k, HashSet<string> kept) {
        if (kept.Count == 0) return false;
        var at = new Dictionary<long, int>(); for (int q = 0; q < ins.Count; q++) at[ins[q].addr] = q;
        var work = new Stack<(long j, HashSet<string> done)>(); work.Push((k + 1, new HashSet<string>()));
        var seen = new HashSet<long>(); int steps = 0;
        bool hands(long tgt, HashSet<string> done) {                          // a later call or tail jump takes a kept register as an argument
            try { var (R, _, _) = rcsig.live_in(tgt); return R.Any(r => kept.Contains(r) && !done.Contains(r)); } catch (Exception) { return false; }
        }
        while (work.Count > 0) {
            var (j0, done) = work.Pop();
            for (long j = j0; j < ins.Count && steps < 96; j++, steps++) {
                if (!seen.Add(j)) break;
                var x = ins[(int)j]; string mn = x.rep ? x.mn.Words()[-1] : x.mn;
                if (mn == "ret") break;      // rax at the return: of meaning only when the function has a result, which is decided later; not taken as a reason
                if (mn is "call" or "jmp") {
                    bool direct = x.ops.Count == 1 && x.ops[0].k == "i";
                    if (direct && (mn == "call" || !at.ContainsKey(x.ops[0].val)) && hands(x.ops[0].val, done)) return true;
                    if (mn == "jmp" && direct && at.TryGetValue(x.ops[0].val, out int to)) { j = to - 1; continue; }
                    break;
                }
                bool pure = mn is "mov" or "movzx" or "movsx" or "movsxd" or "lea" or "movss" or "movsd" or "movaps" or "movups" or "movd" or "movq" or "cvtsi2ss" or "cvtsi2sd" || mn.StartsWith("set");
                // `xor r, r` and its kin read nothing: they write a zero (k12 of review 13 was taken for a read of ecx)
                if (mn is "xor" or "sub" or "pxor" or "xorps" or "xorpd" && x.ops.Count == 2 && x.ops[0].k == "r" && x.ops[1].k == "r" && full(x.ops[0].reg!) == full(x.ops[1].reg!)) { done.Add(full(x.ops[0].reg!)); continue; }
                for (int q = 0; q < x.ops.Count; q++) {
                    var o = x.ops[q];
                    if (o.k == "m") { foreach (var r in new[] { o.@base, o.index }) if (r is not null && full(r) is var fr && kept.Contains(fr) && !done.Contains(fr)) return true; continue; }
                    if (o.k != "r") continue; string f = full(o.reg!);
                    if ((q > 0 || !pure) && kept.Contains(f) && !done.Contains(f)) return true;
                }
                if (mn[0] == 'j' && x.ops.Count == 1 && x.ops[0].k == "i" && at.TryGetValue(x.ops[0].val, out int t2)) work.Push((t2, new HashSet<string>(done)));
                if (x.ops.Count > 0 && x.ops[0].k == "r" && (x.ops[0].w >= 32 || x.ops[0].reg!.StartsWith("xmm"))) done.Add(full(x.ops[0].reg!));
            }
        }
        return false;
    }
    /// <summary>the scratch registers that keep their value across the call at ins[k] to tgt: those the callee's code does not write (kills), and only when the code behind the call reads
    /// one of them (carries); null: all are destroyed.  rax and xmm0 are never kept: a read of them behind a call is its result, no sign that the caller relied on the callee's set, and a
    /// callee whose code the decode does not see whole (a part elsewhere, a shared end) would lose its result (c890: 46 of the 400 big look functions further, a test of a call's bool
    /// result read as `0 != 0`).  The compiler keeps a value in rax across a callee without result (review 13, cs2): not reversed, noted</summary>
    public static HashSet<string>? kept(Lst<Ins> ins, long k, long? tgt) {
        if (tgt is not long t || t <= 0xffff) return null;
        var K = kills(t); var S = VOLATILE.Where(r => r != "rax" && r != "xmm0" && !K.Contains(r)).ToHashSet();
        return S.Count > 0 && carries(ins, k, S) ? S : null;
    }
    static (object im, Dict<long, HashSet<string>> D)? _KILLS;
    internal static string full(string r) => r switch {
        "eax" or "ax" or "al" or "ah" => "rax", "ecx" or "cx" or "cl" or "ch" => "rcx", "edx" or "dx" or "dl" or "dh" => "rdx",
        "r8d" or "r8w" or "r8b" => "r8", "r9d" or "r9w" or "r9b" => "r9", "r10d" or "r10w" or "r10b" => "r10", "r11d" or "r11w" or "r11b" => "r11",
        _ when r.StartsWith("ymm") => "xmm" + r[3..], _ => r };
    /// <summary>the scratch registers (VOLATILE) the function at va may change, its own callees included; all of them when it cannot be read (an import, a jump through memory, code it cannot decode).
    /// LoAddCallScratchRegs 100be5f0 (ch13 13.53): when the callee is known to the compiler (its code made earlier in the same file), the call's register set names only the registers the callee really
    /// changes, so a value stays in rcx, rdx, r8 .. across the call (probe runs/low/claude/leafold/cs.cpp cs1: `mov ecx, [rcx]; call pure3; add eax, ecx`).  A caller that did not know the callee reads no
    /// scratch register behind the call, so the set read from the callee's bytes only serves the reads the code has</summary>
    public static HashSet<string> kills(long va, int depth = 0) {
        var im = rcpe.image(); if (_KILLS is not { } t || !ReferenceEquals(t.im, im)) _KILLS = t = (im, new());
        if (t.D.TryGet(va, out var known)) return known; var ALL = VOLATILE.ToHashSet();
        if (depth > 4 || env("RC_KILLS") == "0") return ALL;
        t.D[va] = new HashSet<string>();                              // a call back into the function adds nothing to what its own code writes (review 13: a recursive callee)
        var got = kills_of(va, depth, im, ALL); t.D[va] = got; if (env("RC_WHY") == "kills") Console.Error.WriteLine($"kills {va:x}: {string.Join(" ", got)}"); return got;
    }
    static HashSet<string> kills_of(long va, int depth, rcpe.Image im, HashSet<string> ALL) {
        try {
            long rva = va - im.@base; if (rva <= 0 || rcpe.imports().Has(va)) return ALL;
            long i = im.rf_begin.IndexOf(rva); long size = i >= 0 ? im.rf[(int)i].Item2 - rva : rcprog.size($"0x{va:x}") ?? 512;
            var W = new HashSet<string>(); long far = va;
            foreach (var x in MD.disasm(im.read(va, size), va)) {
                Ins y; try { y = _ins(x, 0); } catch (Exception) { return ALL; }
                string mn = y.rep ? y.mn.Words()[-1] : y.mn;
                if (mn == "call") { if (y.ops.Count == 1 && y.ops[0].k == "i") W.UnionWith(kills(y.ops[0].val, depth + 1)); else return ALL; continue; }
                if (mn[0] == 'j' && y.ops.Count == 1 && y.ops[0].k == "i") {
                    long g = y.ops[0].val;
                    if (mn == "jmp" && (g < va || g >= va + size)) { W.UnionWith(kills(g, depth + 1)); if (x.address + x.size > far) break; continue; }      // a tail jump, forward or back
                    if (g > far) far = g;
                    if (mn == "jmp" && x.address + x.size > far) break;        // a jump back with nothing ahead: the function ends here (review 13: a leaf without unwind record)
                    continue;
                }
                if (mn == "jmp") { if (rcsig.tables(va, x.address) is not null) continue; return ALL; }     // a switch: its cases lie in the function's own bytes; other jumps through a register: unknown
                if (mn == "ret") { if (x.address + x.size > far) break; continue; }
                if (mn is "cmp" or "test" or "push" or "bt" or "nop" or "int3" || mn.StartsWith("comis") || mn.StartsWith("ucomis")) continue;
                if (mn is "cdq" or "cqo") W.Add("rdx"); else if (mn is "cdqe" or "cwde") W.Add("rax");
                else if (mn is "mul" or "div" or "idiv" || mn == "imul" && y.ops.Count == 1) W.UnionWith(["rax", "rdx"]);
                else if (mn is "movs" or "stos" or "movsb" or "movsd" or "movsq" or "stosb" or "stosd" or "stosq" && y.rep) W.UnionWith(["rcx", "rsi", "rdi", "rax"]);
                else if (mn is "cpuid" or "rdtsc" or "rdtscp" or "syscall" or "xgetbv") return ALL;
                if (y.ops.Count > 0 && y.ops[0].k == "r") W.Add(full(y.ops[0].reg!));
                if (mn is "xchg" or "xadd" && y.ops.Count > 1 && y.ops[1].k == "r") W.Add(full(y.ops[1].reg!));
                if (mn == "cmpxchg") W.Add("rax");
            }
            W.IntersectWith(ALL); return W;
        } catch (Exception) { return ALL; }
    }
    static (object im, Dict<long, bool> D)? _NEVER;
    /// <summary>does the function at va never come back?  No `ret` of it can be reached: every way ends in a call that does not come back itself (`throw`, a runtime function declared so), or a loop.
    /// The compiler knows it from the declaration (symbol +0x20 bit 7) or from the body it has compiled before (BottomUpInformation::get_ipIsNoReturn), and RdrFunction 1014a5a0 puts the jump 0x54e behind
    /// such a call: what follows is dead, also the destructors of the objects alive.  That a function never comes back does not say that the caller knew it: ask for a trace of it in the caller</summary>
    public static bool never(long va, long depth = 0) {
        var im = rcpe.image(); if (_NEVER is not { } t || !ReferenceEquals(t.im, im)) _NEVER = t = (im, new());
        if (t.D.TryGet(va, out bool known)) return known;
        if (rcpe.throwers().Has(va) || rcpe.imports().TryGet(va, out string? name) && GONE.match(name) is not null || rcpe.EXT is { } x && x.stubs.TryGet(va, out string? stub) && GONE.match(stub) is not null) return t.D[va] = true;
        if (depth > 5) return false;
        t.D[va] = false;                                      // a function that calls itself: no answer from there
        try {
            long rva = va - im.@base, i = im.rf_begin.IndexOf(rva);
            if (i < 0) {                                          // a jump to an import
                long o = im.off(rva);
                return t.D[va] = im.b.U8(o) == 0xff && im.b.U8(o + 1) == 0x25 && never(va + 6 + unchecked((int)im.b.U32(o + 2)), depth + 1);
            }
            var f = new Fn(va, im.rf[(int)i].Item2 - rva); var by = f.all_blocks.ToDict(b => b.idx, b => b);
            var seen = new Set<long> { 0 }; var work = new Lst<long> { 0 };
            long goal(Ins y) => y.ops.Count > 0 ? y.ops[0].k == "i" ? y.ops[0].val : y.ops[0].target ?? 0 : 0;
            while (on(work)) {
                var b = by[work.Pop()];
                if (range(b.start, b.end).Any(k => f.ins[k].mn == "call" && goal(f.ins[k]) is long g && g != 0 && never(g, depth + 1))) continue;
                if (b.term == "ret" || b.term == "tail" && !(goal(f.ins[b.end - 1]) is long h && h != 0 && never(h, depth + 1))) return false;
                foreach (var s in b.succ) if (!seen.Has(s)) { seen.Add(s); work.Add(s); }
            }
            return t.D[va] = true;
        }
        catch (Exception e) when (e is Unsupported or ValueError or StructError or KeyError) { return false; }
    }

    // rcfn.py:49
    public partial class Unsupported(string m = "") : PyError(m) { }

    // rcfn.py:53
    public partial class Op : IRepr {
        public string k;
        public string? reg, @base, index, seg;
        public long? target;
        public long w;
        public bool hi;
        public long val, disp;
        public long scale = 1;

        // rcfn.py:56
        public Op(string k) => this.k = k;

        // rcfn.py:64
        public string Repr() {
            if (k == "r") return F("%s:%d", reg, w);
            if (k == "i") return F("#%x", val);
            return F("[%s%s%s%+#x]:%d", on(@base) ? @base : "", on(index) ? "+" : "", on(index) ? F("%s*%d", index, scale) : "", disp, w);
        }
    }

    // rcfn.py:73
    public partial class Ins : IRepr {
        public long idx, addr, size;
        public string mn = null!;
        public Lst<Op> ops = null!;
        public Bytes raw = null!;
        public bool @lock, rep;
        public string text = null!;
        public bool rexw;
        /// <summary>why the reader has no record for an operand of it</summary>
        public string? bad;

        // rcfn.py:76
        public string Repr() => F("%x %s", addr, text);
    }

    // rcfn.py:80
    public partial class Block : IRepr {
        public long idx, start, end;
        public Lst<long> succ = null!, pred = null!;
        public string term = null!;
        public long addr;

        // rcfn.py:83
        public string Repr() => F("B%d[%d:%d %s -> %s]", idx, start, end, term, succ);
    }

    // rcfn.py:87
    public static Ins _ins(CsInsn i, long idx) {
        var x = new Ins();
        (x.idx, x.addr, x.size, x.raw) = (idx, i.address, i.size, i.bytes);
        x.bad = null;
        string mn = i.mnemonic;
        x.@lock = mn.StartsWith("lock ");
        x.rep = mn.StartsWith("rep ", "repne ", "repe ");
        if (x.@lock) mn = mn.Cut(5);
        if (mn is "repz ret" or "rep ret") mn = "ret";        // the two-byte return (branch predictor padding)
        x.mn = mn;
        x.text = F("%s %s", i.mnemonic, i.op_str);
        x.rexw = (i.rex & 8) != 0;
        x.ops = [];
        foreach (var o in i.operands) {
            Op p;
            if (o.type == capstone.X86_OP_REG) {
                string? n = i.reg_name(o.reg);
                if (n is null || !REG.Has(n)) throw new Unsupported(F("register %s", n));
                p = new Op("r");
                (p.reg, p.w, p.hi) = REG[n];
                if (p.w == 128) p.w = 128;
            } else if (o.type == capstone.X86_OP_IMM) {
                p = new Op("i");
                p.val = o.imm;
                p.w = o.size * 8;
            } else {
                p = new Op("m");
                p.w = o.size * 8;
                if (o.mem.segment != 0) p.seg = i.reg_name(o.mem.segment);
                string? b = o.mem.@base != 0 ? i.reg_name(o.mem.@base) : null;
                if (b == "rip") {
                    p.@base = "rip";
                    p.target = i.address + i.size + o.mem.disp;
                } else if (on(b)) {
                    if (!REG.Has(b) || REG[b].Item2 != 64) throw new Unsupported(F("address register %s", b));
                    p.@base = b;
                }
                if (o.mem.index != 0) {
                    string? n = i.reg_name(o.mem.index);
                    if (n is null || !REG.Has(n) || REG[n].Item2 != 64) throw new Unsupported(F("index register %s", n));
                    p.index = n;
                    p.scale = o.mem.scale;
                }
                p.disp = o.mem.disp;
            }
            x.ops.Add(p);
        }
        // `and [m], 0`, `or [m], -1`: a plain store of 0 or -1 in code optimized for size (PpSsaMovZero 10076230, PpSsaMovMinusOne 100762b0; only where nothing reads the flags)
        if (!x.@lock && mn is "and" or "or" && x.ops.Count == 2 && x.ops[0].k == "m" && x.ops[0].w > 8 && x.ops[1].k == "i" && x.ops[1].val == (mn == "or" ? -1 : 0)) x.mn = "mov";
        return x;
    }

    // rcfn.py:139
    public partial class Fn {
        public long va, size;
        public rcpe.Image im;
        public Lst<Ins> ins;
        /// <summary>address -> index of the instruction</summary>
        public Dict<long, long> at;
        public rcpe.Unwind unwind;
        /// <summary>the `__try` blocks of a function whose handler is __C_specific_handler: (first, behind the last instruction of the body, filter: 1, a filter piece or the
        /// __finally piece, the place behind __except or 0 for __finally), from the scope table behind the unwind record (the layout rctab.cs compares).  Read only; not printed yet</summary>
        public Lst<(long begin, long end, long filter, long target)> scopes = [];
        /// <summary>block in front of a `__try` body -> the block of the body behind `__except` (RC_SEH=0: off)</summary>
        public Dict<long, long> sehbr = new();
        /// <summary>block in front of a `__try` body -> the number of its scope in the table (the mark FUN_ed1N names it; rcread.sehtry takes the filter from it)</summary>
        public Dict<long, long> sehsi = new();
        /// <summary>`__try { } __finally { }` (RC_SEH=0: off): instruction index -> marks 1 (the body begins), 0x20+N or 0x30+N (the inline copy of scope N's __finally body begins; 0x30: it is short), 3 (it ends), 4 (an __except body ends)</summary>
        public Dict<long, Lst<long>> sehmark = new();
        /// <summary>marks of an empty block made in front of a `__try` body (its block index -> marks)</summary>
        public Dict<long, Lst<long>> emark = new();
        /// <summary>several marks on one instruction: the ends (3, 4) before the copy's start (2) before a body's start (1)</summary>
        void mark(long k, long m) { var L = sehmark.SetDefault(k, () => []); if (!L.Contains(m)) { L.Add(m); var O = L.OrderBy(ord).ToList(); L.Clear(); foreach (var q in O) L.Add(q); } static int ord(long q) => q is 3 or 4 ? 0 : q >= 0x20 ? 1 : 2; }
        /// <summary>the `__try` constructs are read (RC_SEH=0: not), unless rcread found one it cannot write and reads the function again without them</summary>
        [ThreadStatic] public static bool SEHOFF;
        public static bool SEHON => env("RC_SEH") != "0" && !SEHOFF;
        /// <summary>The compiler leaves the __finally body twice: as the piece of its own that the scope table names, and inline behind the `__try` body on the normal way.
        /// The inline copy makes the same calls in the same order as the piece: it ends behind the last of them, then behind as many stores as the piece makes after
        /// its last call.  The copy is SehCloneFinally 10225950's (model/SetupSeh.cs DuplicateFinallyBody: the body cloned behind the `__try` before the optimizer, AbnormalTermination() made 0 in it); where it ends is
        /// found by the piece's calls and stores, not read from the code; probe runs/low/claude/leafold/sj.cpp sj2</summary>
        void fincopy((long begin, long end, long filter, long target) sc, long si) {
            if (im.runtime_function(sc.filter) is not { } rf || im.@base + rf.Item1 != sc.filter) return;
            Fn pf; try { pf = new Fn(sc.filter, rf.Item2 - rf.Item1); } catch (Exception) { return; }
            long lo = sc.filter, hi = sc.filter + rf.Item2 - rf.Item1;
            static long key(Ins x) => x.ops.Count == 0 ? -1 : x.ops[0].k == "i" ? x.ops[0].val : x.ops[0].target ?? -1;
            Lst<long> T = []; long last = -1;
            foreach (var x in pf.ins)
                if (x.mn == "call" || x.mn == "jmp" && x.ops.Count > 0 && x.ops[0].k == "i" && (x.ops[0].val < lo || x.ops[0].val >= hi)) { T.Add(key(x)); last = x.idx; }
            // the piece's stores behind its last call, with their value: a constant, or any other value (review 24: a store behind the construct must not pass for one of the copy, sr4, sr5)
            var PS = pf.ins.Where(x => x.idx > last && x.mn.StartsWith("mov") && x.ops.Count == 2 && x.ops[0].k == "m" && x.ops[0].@base is not ("rsp" or null)).Select(x => (imm: x.ops[1].k == "i" ? (long?)x.ops[1].val : null, rip: x.ops[0].@base == "rip" ? x.ops[0].target : null)).ToList();
            long ns = PS.Count;
            if (!at.TryGet(sc.begin, out long b0) || !at.TryGet(sc.end, out long e)) return;
            long k = e, m = 0, n = ins.Count;
            if (T.Count > 0) {
                for (; k < n; k++) {
                    var x = ins[k];
                    if (x.mn is "ret" or "retf") return;
                    bool cl = x.mn == "call" || x.mn == "jmp" && x.ops.Count > 0 && x.ops[0].k == "i" && (x.ops[0].val < va || x.ops[0].val >= va + size);
                    if (!cl) continue;
                    if (key(x) != T[m]) return;
                    if (x.mn == "jmp") return;                    // the copy ends in a tail jump: the function ends inside it (review 24, sr14); not written
                    if (++m == T.Count) { k++; break; }
                }
                if (m < T.Count) return;
            }
            // the stores behind the last call: the copy may lack one the compiler found dead in place (review 24, sr4: `g = n` under `g = 3`), so the copy ends at the first store that
            // is not the piece's next one (mark 0x30+N: the copy is short, rcread.sehfin must write the piece's own body)
            bool whole = true;
            for (int q = 0; q < ns; ) {
                if (k >= n || ins[k].mn is "ret" or "retf" or "call" || ins[k].mn.StartsWith("j")) { whole = false; break; }
                if (ins[k].ops.Count == 2 && ins[k].ops[0].k == "m" && ins[k].mn.StartsWith("mov")) {
                    var (imm, rip) = PS[q];
                    if ((imm is long iv ? ins[k].ops[1] is not { k: "i" } o || o.val != iv : ins[k].ops[1].k == "i") ||           // the same constant, or both no constant
                        rip is long rt && ins[k].ops[0].target != rt) { whole = false; break; }                                         // a global: the same one
                    q++;
                }
                k++;
            }
            if (!whole) while (k > e && !(ins[k - 1].mn is "call" || ins[k - 1].ops.Count == 2 && ins[k - 1].ops[0].k == "m" && ins[k - 1].mn.StartsWith("mov"))) k--;       // back to the last matched one
            if (k == e && T.Count == 0 && ns == 0 || k >= n) return;
            if (k == e) { if (whole) return; mark(b0, 1); mark(e, 0x40 + si); return; }          // nothing of the copy is left in place: one mark for its start and end (0x40+N)
            mark(b0, 1); mark(e, (whole ? 0x20 : 0x30) + si); mark(k, 3);
        }
        public rceh.Info? eh;
        /// <summary>frame cells that belong to the compiler</summary>
        public Set<long> wall;
        /// <summary>those that hold copies for the cleanup code (8 bytes) or a flag</summary>
        public Set<long> copies;
        public Dict<long, Dict<string, long>> alias;
        public Dict<long, Switch> switches = null!;
        public Set<long> sw_ins = null!;
        public Dict<long, long> sw_at = null!;
        public long code_end;
        public Lst<Block> all_blocks = null!, blocks = null!;
        public Dict<long, long> first = null!;
        public Set<long> reach = null!;
        public Set<long> rsp_lost = null!;
        public Dict<long, long> chkstk = null!;
        public Dict<long, long?> rsp = null!;
        public long frame, prolog_end;

        // rcfn.py:140
        public Fn(long va, long size) {
            (this.va, this.size) = (va, size);
            var im = rcpe.image();
            this.im = im;
            var code = im.read(va, size);
            ins = [];
            try {
                foreach (var i in MD.disasm(code, va)) {
                    try {
                        ins.Add(_ins(i, ins.Count));
                    } catch (Unsupported ex) {
                        // an operand this reader has no record for: an error only when the instruction is reachable
                        // (the bytes behind the code are jump tables, decoded as whatever they look like)
                        var x = new Ins();
                        (x.idx, x.addr, x.size, x.raw) = (ins.Count, i.address, i.size, i.bytes);
                        (x.mn, x.ops, x.@lock, x.rep, x.rexw) = ("(bad)", [], false, false, false);
                        (x.text, x.bad) = (F("%s %s", i.mnemonic, i.op_str), ex.Message);
                        ins.Add(x);
                    }
                }
            } catch (CsError ex) {
                throw new Unsupported(F("decode %s", ex.Message));
            }
            _conditional();
            at = ins.ToDict(x => x.addr, x => x.idx);
            unwind = im.unwind(va) ?? new();
            if (unwind.handler_rva is long hr && unwind.lsda_rva is long lr && rcpe.sehhandlers().Has(im.@base + hr))
                try {
                    long at = im.@base + lr, nsc = im.read(at, 4).U32(0);
                    if (nsc is > 0 and < 256) foreach (var i in range(nsc)) { var q = im.read(at + 4 + 16 * i, 16); scopes.Add((im.@base + q.U32(0), im.@base + q.U32(4), q.U32(8) > 1 ? im.@base + q.U32(8) : q.U32(8), q.U32(12) == 0 ? 0 : im.@base + q.U32(12))); }
                } catch (Exception e) when (e is ValueError or StructError) { scopes = []; }
            if (SEHON) foreach (var (si, sc) in enumerate(scopes)) if (sc.target == 0 && sc.filter > 1 && si < 16) fincopy(sc, si);
            _switches();
            _blocks();
            _stack();
            eh = null;
            wall = [];
            copies = [];
            bool cxx = unwind.handler_rva is long h && rcpe.cxx_handlers().Has(h);
            bool gs = env("RCOBJ_gs") != "0" && any(ins, x => any(x.ops, o => o.target == COOKIE));
            alias = cxx || gs ? _aliases() : new();
            if (gs) _cookie();
            if (env("RC_SJMP") == "1" && rcpe.setjmps().Count > 0) _setjmpframe();       // off: the lifter would split the cells wanted behind setjmp (05.4.9) and drop their stores
            if (cxx) _states();
        }

        /// <summary>`jcc F` to another function is `if (..) return F(..);` with the arguments in place and no frame: LoFinalTryCallRetToJmp
        /// 1016cba0 makes the call a jump, and a branch around nothing but a jump is turned round and goes to F itself.  The jump
        /// gets its block back, directly behind the branch (the six bytes of the branch hold both)</summary>
        // rcfn.py:177
        public void _conditional() {
            long lo = va, hi = va + size; Lst<Ins> @out = [];
            foreach (var x in ins) {
                @out.Add(x);
                if (x.mn[0] == 'j' && CC.Has(x.mn.Cut(1)) && on(x.ops) && x.ops[0].k == "i" && x.size == 6 && !(lo <= x.ops[0].val && x.ops[0].val < hi)) {
                    var raw = new Bytes([0xe9]) + U32((x.ops[0].val - (x.addr + 6)) & 0xffffffff);
                    var y = next(MD.disasm(raw, x.addr + 1));
                    (x.mn, x.ops[0].val, x.size) = ("j" + NEG[CC[x.mn.Cut(1)]], x.addr + 6, 1);
                    x.text = F("%s 0x%x", x.mn, x.addr + 6);
                    @out.Add(_ins(y, 0));
                }
            }
            foreach (var (n, x) in enumerate(@out)) x.idx = n;
            ins = @out;
        }

        // ---- frame cells the compiler made
        static long? has(Dict<string, long> d, string? r) => r is not null && d.TryGet(r, out long e) ? e : null;

        /// <summary>{instruction index: {register: distance of its value from the entry stack pointer}}: a copy of rsp the prologue makes,
        /// rbp of a large frame, r11 of the epilogue</summary>
        // rcfn.py:195
        public Dict<long, Dict<string, long>> _aliases() {
            Dict<long, Dict<string, long>> @out = new(), at = new(); Lst<long> work = [];
            var bl = blocks.ToDict(b => b.idx, b => b);
            long? first = on(bl) ? min(bl, i => bl[i].start) : null;
            if (first is long f) {
                at[f] = new();
                work = [f];
            }
            long turns = 0;
            while (on(work) && turns < 40 * bl.Count) {
                turns += 1;
                var b = bl[work.Pop()];
                Dict<string, long> fr = new(at[b.idx]);
                foreach (var k in range(b.start, b.end)) {
                    var x = ins[k];
                    @out[k] = new(fr);
                    if (x.mn == "call") {
                        fr = new(fr.Items.Where(q => !VOLATILE.Contains(q.k)));
                        continue;
                    }
                    if (x.mn is "mul" or "imul" or "div" or "idiv" or "cdq" or "cqo" or "cdqe" or "xchg" or "cmpxchg")
                        foreach (var q in new[] { "rax", "rdx" }) fr.Pop(q, 0);
                    if (!on(x.ops) || x.ops[0].k != "r" || x.mn is "cmp" or "test" or "push") continue;
                    var (r, o) = (x.ops[0], x.ops.Count > 1 ? x.ops[1] : null); long? e = null;
                    if (r.w == 64 && o is not null && rsp.Get(k) is not null) {
                        if (x.mn == "mov" && o.k == "r") e = o.reg == "rsp" ? rsp[k] : has(fr, o.reg);
                        else if (x.mn == "lea" && !on(o.index)) {
                            long? a = o.@base == "rsp" ? rsp[k] : has(fr, o.@base);
                            e = a is null ? null : a + o.disp;
                        }
                    }
                    if (e is not long v || r.reg == "rsp") fr.Pop(r.reg!, 0);
                    else fr[r.reg!] = v;
                }
                foreach (var s in b.succ) {
                    if (!bl.Has(s)) continue;
                    var now = !at.Has(s) ? fr : new(at[s].Items.Where(q => has(fr, q.k) == q.v));
                    if (!at.Has(s) || now != at[s]) {
                        at[s] = new(now);
                        work.Add(s);
                    }
                }
            }
            return @out;
        }

        /// <summary>distance of a memory operand from the entry stack pointer, None when it is no plain frame cell</summary>
        // rcfn.py:240
        public long? incell(Ins x, Op o) {
            if (o.k != "m" || on(o.index) || !on(o.@base) || rsp.Get(x.idx) is null) return null;
            long? a = o.@base == "rsp" ? rsp[x.idx] : alias.TryGet(x.idx, out var d) ? has(d, o.@base) : null;
            return a is null ? null : a + o.disp;
        }

        /// <summary>`_setjmp(jb)` (intrinsic 0xdb, 05.4.9): the code generator gives it the frame as a second argument, `mov rdx, rsp` (or the frame register) in front of the call.  That is no address
        /// of a local the source took: the instruction goes, the lifter writes the intrinsic with its one argument (rclow.b.cs i_call).  Probe runs/low/claude/leafold/sj.cpp sj3</summary>
        public void _setjmpframe() {
            var S = rcpe.setjmps();
            foreach (var (k, x) in enumerate(ins)) {
                if (x.mn != "call" || x.ops.Count != 1) continue;
                var o = x.ops[0]; long? t = o.k == "i" ? o.val : o.k == "m" && o.@base == "rip" ? o.target : null;
                if (t is not long tv || !S.Has(tv)) continue;         // S: address -> name
                for (long q = k - 1; q >= 0 && q >= k - 8; q--) {
                    var y = ins[(int)q]; if (y.mn is "call" or "ret" || y.mn[0] == 'j') break;
                    if (y.ops.Count == 2 && y.ops[0] is { k: "r", reg: "rdx" }) {
                        if (y.mn == "mov" && y.ops[1] is { k: "r", reg: "rsp" or "rbp" } || y.mn == "lea" && y.ops[1] is { k: "m", @base: "rsp" or "rbp", index: null, disp: 0 }) (y.mn, y.ops) = ("nop", []);
                        break;
                    }
                }
            }
        }

        /// <summary>/GS: the copy of the cookie in the frame and its test in front of a return</summary>
        // rcfn.py:247
        /// <summary>the frame cell of the security cookie, or null</summary>
        public long? cookiecell;
        public void _cookie() {
            var ins = this.ins;
            static bool uses(Ins y, string? r) => any(y.ops, o => o.k == "r" && o.reg == r || o.k == "m" && (o.@base == r || o.index == r));
            foreach (var (k, x) in enumerate(ins)) {
                if (x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == "r" && x.ops[1].k == "m" && x.ops[1].target == COOKIE) {
                    string? r = x.ops[0].reg;
                    Lst<Ins> U = new(ins.Cut(k + 1, k + 24).Where(y => uses(y, r)).Take(2));
                    if (U.Count == 2 && U[0].mn == "xor" && U[0].ops[1].k == "r" && U[0].ops[1].reg == "rsp" && U[1].mn == "mov" && incell(U[1], U[1].ops[0]) is long c) {
                        wall.Add(c); cookiecell = c;
                        foreach (var y in new Lst<Ins> { x } + U) (y.mn, y.ops) = ("nop", []);
                    }
                } else if (x.mn == "call" && x.ops[0].k == "i" && x.ops[0].val == CHECK) {
                    Lst<Ins> U = new(reversed(ins.Cut(max(0, k - 24), k)).Where(y => uses(y, "rcx")).Take(2));
                    if (U.Count == 2 && U[0].mn == "xor" && U[0].ops[1].k == "r" && U[0].ops[1].reg == "rsp" && U[1].mn == "mov" && incell(U[1], U[1].ops[1]) is long c && wall.Has(c))
                        foreach (var y in new Lst<Ins> { x } + U) (y.mn, y.ops) = ("nop", []);
                }
            }
        }

        static readonly Dict<long, string> arg = new([(8, "rcx"), (16, "rdx"), (24, "r8"), (32, "r9")]);

        // ---- C++ exception states
        /// <summary>what the compiler adds for its exception tables is taken out: the state word (-2 stored once) and the copies of
        /// variables it keeps in the frame for the cleanup code only</summary>
        // rcfn.py:270
        public void _states() {
            eh = rceh.info(va);
            if (eh is null) return;
            var (R, _) = rceh.cells(va);
            Dict<long, Lst<(Ins, bool)>> use = new(); long word = eh.help - rceh.depth(va);
            foreach (var x in ins)
                foreach (var (i, o) in enumerate(x.ops))
                    if (incell(x, o) is long e) {
                        bool plain = x.mn == "mov" && i == 0;
                        if (plain && x.ops[1].k == "i" && (x.ops[1].val & 0xffffffff) == 0xfffffffe && e == word) {
                            (x.mn, x.ops) = ("nop", []);
                            wall.Add(e);
                            break;
                        }
                        use.SetDefault(e, () => []).Add((x, plain));
                    }
            eh.flag = [];                                     // the result of the function is built: its flag is set
            foreach (var e in rceh.flagcells(va)) {
                var U = use.Get(e, []);
                if (U.Count > 1 && all(U, q => q.Item2)) eh.flag.Update(U.Cut(1).Select(q => q.Item1.idx));
            }
            Lst<long> P = env("RCOBJ_pin") != "0" ? rceh.pins(va) : [];
            eh.pin = new();                                   // instruction -> (number of the cell, register): address of an object
            foreach (var e in R) {
                var U = use.Get(e, []);
                if (on(U) && all(U, q => q.Item2)) {
                    if (e < 0) {
                        wall.Add(e);
                        copies.Add(e);
                    }
                    foreach (var (x, _) in U) {
                        if (x.ops[1].k == "r" && x.ops[1].reg == arg.Get(e) && rsp.Get(x.idx) == 0) continue;       // the parameter itself, stored in front of the prologue
                        if (P.Contains(e) && x.ops[1].k == "r") eh.pin[x.idx] = (P.Index(e), x.ops[1].reg!);
                        if (x.ops[1].k == "r") (eh.cell ??= new())[x.idx] = (x.ops[1].reg!, fdiv(x.ops[1].w, 8));
                        (x.mn, x.ops) = ("nop", []);
                    }
                }
            }
        }

        // ---- jump tables
        /// <summary>The dispatch of a `switch` through a jump table. The compiler puts the tables behind the function's code
        /// and addresses them from the image base:
        ///     cmp I, N / ja default                      (absent when the default cannot be reached)
        ///     lea R, [__ImageBase]
        ///   [ movzx I, byte ptr [R + J + bytes] ]         two levels: case value -> entry number
        ///     mov T, dword ptr [R + I*4 + table]          entry: RVA of the case's code
        ///     add T, R / jmp T
        /// self.switches: index of the `jmp T` -> {reg (register that holds the switch value at instruction `at`),
        /// targets (instruction index per value 0..N), default (instruction index or None), guard (index of the ja)}</summary>
        // rcfn.py:313
        public void _switches() {
            var (ins, im) = (this.ins, this.im);
            long lo = va, hi = va + size;
            switches = new();
            sw_ins = [];                                      // instructions that only compute the jump
            sw_at = new();                                    // instruction that reads the switch value -> index of the jmp
            Lst<Switch> found = [];

            static bool flow(Ins y) => on(y.bad) || y.mn is "call" or "ret" or "jmp" or "int3" || y.mn[0] == 'j' && CC.Has(y.mn.Cut(1));
            static bool writes(Ins y, string? reg) => on(y.ops) && y.ops[0].k == "r" && y.ops[0].reg == reg && y.mn is not ("cmp" or "test" or "push");
            bool within(long t) => lo <= t && t < hi;
            // The base of the image is a constant for the register allocator (GrgIdentifyCandidates 100de7e0): when its register is needed for the entry, it is loaded a second time in front of the `add`
            bool based(Ins y) => y.mn == "lea" && y.ops.Count == 2 && y.ops[1].k == "m" && y.ops[1].@base == "rip" && y.ops[1].target == im.@base;
            bool holds(long k, string? reg) { for (k--; k >= 0 && reg is not null; k--) if (writes(ins[k], reg)) return based(ins[k]); return false; }

            foreach (var x in ins) {
                if (on(x.bad) || x.mn != "jmp" || x.ops[0].k != "r" || x.rexw) continue;
                string? T = x.ops[0].reg; long j = x.idx;
                long? add = null, mov = null, mz = null;
                string? R = null, I = null, J = null;
                long D = 0, D2 = 0;
                long k = j - 1;
                while (k >= max(0, j - 24)) {
                    var y = ins[k];
                    if (flow(y)) break;
                    if (add is null) {
                        if (y.mn == "add" && y.ops.Count == 2 && y.ops[0].k == "r" && y.ops[0].reg == T && y.ops[0].w == 64 && y.ops[1].k == "r") (add, R) = (k, y.ops[1].reg);
                        else if (writes(y, T)) break;
                    } else if (mov is null) {
                        var o = y.ops.Count == 2 ? y.ops[1] : null;
                        if (y.mn == "mov" && y.ops[0].k == "r" && y.ops[0].reg == T && y.ops[0].w == 32 && o!.k == "m" && (R is null ? holds(k, o.@base) : o.@base == R) && on(o.index) && o.scale == 4 && within(im.@base + o.disp))
                            (mov, I, D, R) = (k, o.index, o.disp, o.@base);
                        else if (R is not null && writes(y, R) && based(y)) R = null;
                        else if (writes(y, T) || R is not null && writes(y, R)) break;
                    } else {
                        var o = y.ops.Count == 2 ? y.ops[1] : null;
                        if (y.mn == "movzx" && y.ops[0].k == "r" && y.ops[0].reg == I && o!.k == "m" && o.w == 8 && on(o.index) && o.scale == 1 && (R == o.@base || R == o.index) && within(im.@base + o.disp)) {
                            (mz, J, D2) = (k, o.@base == R ? o.index : o.@base, o.disp);
                            break;
                        }
                        if (writes(y, I)) break;
                    }
                    k -= 1;
                }
                if (mov is null) continue;
                long first = mz ?? mov.Value;
                string? reg = mz is not null ? J : I;
                // the bound: `cmp reg, N` + `ja default` ahead of the lookup (the value may be widened in between)
                long? N = null, @default = null, guard = null;
                string? creg = reg;
                k = first - 1;
                while (k >= max(0, first - 16)) {
                    var y = ins[k];
                    if (on(y.bad)) break;
                    if (y.mn[0] == 'j' && CC.Get(y.mn.Cut(1)) == "a") {
                        long q = k - 1;
                        while (q >= max(0, k - 4) && ins[q].mn is "mov" or "lea" or "movzx" or "movsxd" or "movsx" or "movaps" or "movss" or "movsd" or "movups") q -= 1;
                        var c = ins[q];
                        if (q >= 0 && c.mn == "cmp" && c.ops[0].k == "r" && c.ops[0].reg == creg && c.ops[1].k == "i") {
                            (N, guard) = (c.ops[1].val, k);
                            @default = y.ops[0].val;
                        }
                        break;
                    }
                    if (flow(y)) break;
                    if (writes(y, creg)) {
                        if (y.mn is "mov" or "movsxd" or "movzx" or "movsx" && y.ops[1].k == "r") creg = y.ops[1].reg;
                        else break;
                    }
                    k -= 1;
                }
                found.Add(new Switch {
                    jmp = j, reg = reg!, at = first, N = N, @default = @default, guard = guard,
                    table = im.@base + D, bytes = mz is not null ? im.@base + D2 : null,
                    ins = new(new[] { add, mov, mz }.Where(q => q is not null).Select(q => q!.Value))
                });
            }
            if (!on(found)) return;
            var starts = sorted(new Set<long>(found.Select(f => f.table)) | new Set<long>(found.Where(f => f.bytes is not null).Select(f => f.bytes!.Value)));
            long data = starts[0];
            Set<long> code = new(ins.Where(y => y.addr < data && !on(y.bad)).Select(y => y.addr));

            long room(long a) => next(starts.Where(q => q > a), hi) - a;
            long entry(long tab, long n) => im.@base + (long)im.read(tab + 4 * n, 4).ToInt();

            foreach (var f in found) {
                long tab = f.table; Lst<long> tg;
                if (f.bytes is long bytes) {
                    long n = f.N is not null ? f.N.Value + 1 : room(bytes);
                    if (n > room(bytes)) throw new Unsupported("switch table bound");
                    Lst<long> sel = new(im.read(bytes, n).b.Select(q => (long)q));
                    if (max(sel) * 4 + 4 > room(tab)) throw new Unsupported("switch table bound");
                    tg = new(sel.Select(q => entry(tab, q)));
                } else {
                    long lim = fdiv(room(tab), 4);
                    if (f.N is long N) {
                        if (N + 1 > lim) throw new Unsupported("switch table bound");
                        tg = new(range(N + 1).Select(q => entry(tab, q)));
                    } else {
                        tg = [];
                        foreach (var q in range(lim)) {
                            long t = entry(tab, q);
                            if (!code.Has(t)) break;
                            tg.Add(t);
                        }
                    }
                }
                if (!on(tg) || any(tg, t => !code.Has(t))) throw new Unsupported("switch table entry outside the function's code");
                if (f.@default is long d && !code.Has(d)) throw new Unsupported("switch default outside the function's code");
                f.targets = new(tg.Select(t => at[t]));
                f.@default = f.@default is long d2 ? at[d2] : null;
                switches[f.jmp] = f;
                sw_ins.Update(f.ins);
                sw_at[f.at] = f.jmp;
            }
            this.ins = new(ins.Where(y => y.addr < data));
            at = this.ins.ToDict(y => y.addr, y => y.idx);
            code_end = data;
        }

        // ---- control flow
        // rcfn.py:453
        public void _blocks() {
            var ins = this.ins; long lo = va, hi = va + size;
            long n = ins.Count;
            if (n == 0) throw new Unsupported("no instructions");
            Set<long> heads = [0];
            Dict<long, (string, long, Lst<long>?)> kind = new();
            foreach (var x in ins) {
                string mn = x.mn;
                if (mn == "jmp") {
                    var o = x.ops[0];
                    if (o.k == "i" && lo <= o.val && o.val < hi) {
                        if (!at.Has(o.val)) throw new Unsupported("jump into an instruction");
                        kind[x.idx] = ("jmp", at[o.val], null);
                        heads.Add(at[o.val]);
                    } else if (o.k == "r" && !x.rexw) {
                        var sw = switches.Get(x.idx);
                        if (sw is null) throw new Unsupported(F("switch (jmp %s)", o.reg));
                        kind[x.idx] = ("switch", 0, sw.targets);
                        heads.Update(sw.targets);
                    } else kind[x.idx] = ("tail", 0, null);
                    heads.Add(x.idx + 1);
                } else if (mn[0] == 'j' && CC.Has(mn.Cut(1))) {
                    var o = x.ops[0];
                    if (!(lo <= o.val && o.val < hi) || !at.Has(o.val)) throw new Unsupported("conditional jump out of the function");
                    kind[x.idx] = ("jcc", at[o.val], null);
                    heads.Add(at[o.val]);
                    heads.Add(x.idx + 1);
                } else if (mn is "jrcxz" or "jecxz" or "loop" or "loope" or "loopne") throw new Unsupported(mn);
                else if (mn is "ret" or "retf") {
                    kind[x.idx] = ("ret", 0, null);
                    heads.Add(x.idx + 1);
                } else if (mn == "int3" && x.idx > 0 && ins[x.idx - 1].mn != "call" && x.idx + 1 < n && ins[x.idx + 1].mn != "int3") {      // __debugbreak() of the source: control goes on behind it
                } else if (mn is "int3" or "ud2") {                                                              // behind a call that does not come back the compiler writes one as well
                    kind[x.idx] = ("stop", 0, null);
                    heads.Add(x.idx + 1);
                }
            }
            // `__try`: its body and the body behind `__except` begin blocks of their own
            if (SEHON)
                foreach (var sc in scopes.Where(q => q.target != 0))
                    foreach (long a in new[] { sc.begin, sc.end, sc.target })
                        if (a != 0 && range(n).FirstOrDefault(q => ins[q].addr == a, -1) is long qa and >= 0) heads.Add(qa);
            foreach (var qm in sehmark.Keys) heads.Add(qm);
            var leaders = sorted(heads.Where(l => l < n));
            Lst<Block> blocks = [];
            foreach (var (k, s) in enumerate(leaders)) {
                var b = new Block();
                (b.idx, b.start, b.end) = (k, s, k + 1 < leaders.Count ? leaders[k + 1] : n);
                (b.succ, b.pred, b.addr) = ([], [], ins[s].addr);
                blocks.Add(b);
            }
            var first = blocks.ToDict(b => b.start, b => b.idx);
            Set<long> cut = [];
            foreach (var b in blocks) {
                long last = b.end - 1;
                if (!kind.TryGet(last, out var k)) {
                    b.term = "fall";
                    if (b.end < n) b.succ = [first[b.end]];
                    else {
                        b.term = "stop";                      // runs off the end: after a call that does not return
                        while (last > b.start && ins[last].mn is "nop" or "int3") last -= 1;
                        if (ins[last].mn != "call") cut.Add(b.idx);                                                  // anything else: the size given is not the function's
                    }
                } else if (k.Item1 == "jmp") (b.term, b.succ) = ("jmp", [first[k.Item2]]);
                else if (k.Item1 == "jcc") {
                    if (b.end >= n) throw new Unsupported("conditional jump at the end");
                    (b.term, b.succ) = ("jcc", [first[k.Item2], first[b.end]]);
                } else if (k.Item1 == "switch") {
                    b.term = "switch";
                    foreach (var t in k.Item3!)
                        if (!b.succ.Contains(first[t])) b.succ.Add(first[t]);
                } else b.term = k.Item1;
            }
            // `__try` (RC_SEH=0: off): the block in front of the body gets the body behind `__except` as a second way, taken on a marker (FUN_ed1N, N the scope's number; rclow build); the text step makes it __try / __except
            if (SEHON)
                // the table names inner scopes before outer ones: the outer mark goes in first, so the inner one stands between it and the body
                foreach (var (si, sc) in enumerate(scopes).Reverse()) {
                    if (sc.target == 0 || si > 15) continue;
                    long bi = range(n).FirstOrDefault(q => ins[q].addr == sc.begin, -1), ti = range(n).FirstOrDefault(q => ins[q].addr == sc.target, -1);
                    if (bi < 0 || ti < 0 || !first.TryGet(bi, out long bb) || !first.TryGet(ti, out long tb)) continue;
                    var preds = blocks.Where(q => q.succ.Contains(bb)).ToList();
                    var p = preds.Count == 1 && preds[0].end == bi && preds[0].term == "fall" && preds[0].succ.Count == 1 ? preds[0] : null;
                    // the end of a construct in front (a __finally copy's end) must stand before this mark's way: an empty block then too (review 24, sz11)
                    if (sehmark.TryGet(bi, out var mk0) && mk0.Any(q => q is 3 or 4)) p = null;
                    if (p is null) {
                        // the body has more ways in (a jump from an earlier `__try` to its join, or an outer mark in front): an empty block in front of it takes them all
                        if (preds.Count == 0) continue;
                        var E = new Block(); (E.idx, E.start, E.end, E.addr, E.term) = (blocks.Count, bi, bi, ins[bi].addr, "fall"); (E.succ, E.pred) = ([bb], []);
                        foreach (var q in preds) q.succ = new(q.succ.Select(x => x == bb ? E.idx : x));
                        blocks.Add(E); p = E;
                        // the ends of constructs in front stand in this block, the starts stay with the body (the lifter writes the marks of a block at its start)
                        if (sehmark.TryGet(bi, out var mk1) && !emark.Values.Any(v => ReferenceEquals(v, mk1))) { var ends = mk1.Where(q => q is 3 or 4).ToLst(); if (ends.Count > 0 && !emark.Keys.Any(x => blocks[(int)x].start == bi)) { emark[E.idx] = ends; foreach (var q in ends) mk1.Remove(q); } }
                    }
                    (p.term, p.succ) = ("jcc", [tb, bb]); sehbr[p.idx] = tb; sehsi[p.idx] = si;
                    if (sc.end != sc.target && at.TryGet(sc.end, out long ei)) mark(ei, 4);                  // the body ends here, not at the handler (FUN_ed04; rcread.sehtry)
                }
            // reachable part only (padding and data behind the code are not blocks)
            Set<long> seen = [0]; Lst<long> work = [0];
            while (on(work))
                foreach (var s in blocks[work.Pop()].succ)
                    if (!seen.Has(s)) {
                        seen.Add(s);
                        work.Add(s);
                    }
            if (on(cut & seen)) throw new Unsupported("code runs past the function's size");
            all_blocks = blocks;
            this.blocks = new(blocks.Where(b => seen.Has(b.idx)));
            this.first = first;                               // index of a block's first instruction -> block index
            foreach (var b in this.blocks)
                foreach (var k in range(b.start, b.end))
                    if (on(ins[k].bad)) throw new Unsupported(ins[k].bad!);
            foreach (var b in this.blocks)
                foreach (var s in b.succ) blocks[s].pred.Add(b.idx);
            reach = seen;
        }

        /// <summary>registers a call destroys and does not give a value back in</summary>
        static readonly Lst<string> SPENT = ["rcx", "rdx", "r8", "r9", "r10", "r11", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5"];
        /// <summary>of these registers, the ones the code from block i on reads before anything writes them</summary>
        Set<string> asked(long i, Set<string> of) {
            Set<string> @out = []; var by = blocks.ToDict(b => b.idx, b => b); Lst<(long, Set<string>)> todo = [(i, of.Copy())]; Dict<long, Set<string>> met = new();
            while (todo.Count > 0) {
                var (at, L) = todo.Pop();
                if (met.TryGet(at, out var old)) { L = L - old; if (L.Count == 0) continue; met[at] = old | L; } else met[at] = L.Copy();
                var b = by[at]; bool end = false;
                for (long k = b.start; k < b.end && L.Count > 0; k++) {
                    var x = ins[k]; string mn = x.rep ? x.mn.Words()[-1] : x.mn;
                    long goal = x.ops.Count > 0 ? x.ops[0].k == "i" ? x.ops[0].val : x.ops[0].target ?? 0 : 0;
                    bool same = x.ops.Count == 2 && mn is "xor" or "xorps" or "pxor" or "xorpd" or "sub" && x.ops[0].k == "r" && x.ops[1].k == "r" && x.ops[0].reg == x.ops[1].reg;
                    foreach (var (j, o) in enumerate(x.ops)) {
                        if (o.k == "m") { if (o.@base is { } B && L.Has(B)) @out.Add(B); if (o.index is { } X && L.Has(X)) @out.Add(X); }
                        else if (o.k == "r" && !same && L.Has(o.reg!) && (j != 0 || !(mn.StartsWith("mov") || mn.StartsWith("set") || mn.StartsWith("cvt") || mn.StartsWith("sqrt") || mn is "lea" or "pop"))) @out.Add(o.reg!);
                    }
                    if (x.rep && L.Has("rcx")) @out.Add("rcx");
                    if (mn == "call" || mn == "jmp" && b.term == "tail") {
                        if (goal != 0) @out.Update(rcsig.live_in(goal).Item1.Where(r => L.Has(r)));
                        end = true; break;
                    }
                    if (x.ops.Count > 0 && x.ops[0].k == "r" && mn is not ("cmp" or "test" or "push" or "bt" or "comiss" or "ucomiss" or "comisd" or "ucomisd")) L.Discard(x.ops[0].reg!);
                    if (mn is "cdq" or "cqo" or "div" or "idiv" or "mul" || mn == "imul" && x.ops.Count == 1) L.Discard("rdx");
                }
                if (!end && L.Count > 0) foreach (long t in b.succ) todo.Add((t, L.Copy()));
            }
            return @out;
        }
        /// <summary>is an object that is alive at the address a gone at the address b, the code behind it, without its destructor?  a is the last call in front of b: with a way back from it the destructor
        /// would stand between them (the state's end, OPPOPSTATE, comes behind the destructor's call; in front of a jump 0x54e there is none)</summary>
        bool undone(long a, long b) {
            if (env("RC_UNDONE") == "0" || rceh.info(va) is not { } x) return false;
            long st(long p) => x.ip.Where(q => q.va <= p).Select(q => q.st).LastOrDefault(-1);
            long s = st(a), t = st(b); bool obj = false; var I = x.states;
            for (int go = 0; s != t && s >= 0 && s < I.Count && go < 200; go++) { obj |= new rcobj.State(I[s].to, I[s].act, rceh.depth(va)).kind == "obj"; s = I[s].to; }
            return s == t && obj;
        }
        /// <summary>calls that do not come back, seen in the function's own code: the compiler knew it (from the declaration, or from the body it had compiled before: get_ipIsNoReturn) and RdrFunction
        /// 1014a5a0 put the jump 0x54e behind the call, so nothing flows from there into the code behind.  Its trace: a register that every call destroys is read behind the join as if the call were not
        /// there.  Only for functions that never come back by their own code (never).  The addresses of these functions</summary>
        public Lst<long> stops() {
            Lst<long> @out = [];
            foreach (var b in blocks) {
                if (b.term is not ("fall" or "jmp") || b.succ.Count != 1 || blocks.First(q => q.idx == b.succ[0]).pred.Count < 2) continue;
                long k = b.end - 1; while (k > b.start && ins[k].mn is "nop" or "jmp") k--;
                if (ins[k].mn != "call" || ins[k].ops.Count == 0) continue;
                long goal = ins[k].ops[0].k == "i" ? ins[k].ops[0].val : ins[k].ops[0].target ?? 0;
                if (goal == 0 || !never(goal) || !undone(ins[k].addr, ins[blocks.First(q => q.idx == b.succ[0]).start].addr) && asked(b.succ[0], new Set<string>(SPENT)).Count == 0) continue;
                blocks.First(q => q.idx == b.succ[0]).pred.Remove(b.idx);
                (b.term, b.succ) = ("stop", []); @out.Add(goal);
            }
            return @out;
        }

        static readonly bool WHY = env("RC_UNRWHY") == "1";
        /// <summary>RC_UNRWHY=1: why regions that could be a main loop were not taken</summary>
        public Lst<string> refused = [];
        /// <summary>how many unrolled or vectorized loops unroll() finds</summary>
        public long unrolls;
        /// <summary>does a rest loop take its pointer over from the main loop?  Then the source steps a pointer, else it has `a[i]`</summary>
        public bool stepped;
        /// <summary>is the main loop vectorized (Vectorize 101637f0)?  Then no address of an element was a variable in the source: VECT_LoopIsGoodCandidate 10163320 refuses such a loop (probe unr/addv.cpp)</summary>
        public bool packed;
        /// <summary>blocks whose test is asked again by the rest test of an unrolled loop</summary>
        public Set<long> twice = [];
        /// <summary>LurUnroll 100866b0 and Vectorize make two loops of one: a main loop with several copies of the body (or packed instructions) behind guards (`n >= 4`, the arrays do not overlap), and the loop of the source for
        /// the rest, which every guard jumps to and the main loop falls into.  The rest loop alone is the loop of the source: the first guard goes there always, and what only the guards led to falls away.
        /// A main loop is a region without a call or a return that is entered at the first guard only and left to the rest only, with a compare against a constant from 2 to 64 among its guards and a loop inside;
        /// the rest must have a loop of its own (LurDetermineDoUnrollAmount 10086ac0: 4 copies when the number of rounds is unknown)</summary>
        public void unroll(bool act) {
            bool counts(Block b, long T) => b.term == "jcc" && b.succ.Contains(T) && ins[(int)b.end - 1].mn is "jl" or "jb" or "jle" or "jbe" && range(max(b.start, b.end - 4), b.end - 1).Any(k => ins[(int)k] is { mn: "cmp" } x && x.ops[1] is { k: "i" } i && 2 <= i.val && i.val <= 64);
            unrolls = 0;
            for (bool again = true; again;) {
                again = false;
                var L = blocks; var at = L.ToDict(b => b.idx, b => b);
                bool loops(long lo, long hi) => L.Any(b => lo <= b.idx && b.idx <= hi && b.succ.Any(t => lo <= t && t <= b.idx));
                foreach (var g in L) {
                    if (g.term != "jcc" || g.succ[0] <= g.idx + 1) continue;
                    long T = g.succ[0]; var M = L.Where(b => g.idx < b.idx && b.idx < T).ToLst();
                    if (WHY && M.Count > 0 && loops(g.idx + 1, T - 1) && (counts(g, T) || M.Any(b => counts(b, T)))) refused.Add($"{hex(ins[(int)g.start].addr)} " + (M.Any(b => b.term is not ("jcc" or "jmp" or "fall")) ? "a return or switch inside" : M.Any(b => b.succ.Any(t => t != T && t > T)) ? "a way out behind the rest"
                        : M.Any(b => b.succ.Any(t => t <= g.idx)) ? "a way back in front of the guard" : M.Any(b => b.pred.Any(q => q < g.idx || q >= T)) ? "entered from elsewhere" : M.Any(b => range(b.start, b.end).Any(k => ins[(int)k].mn is "call")) ? "a call inside" : "passed so far"));
                    if (M.Count == 0 || !loops(g.idx + 1, T - 1) || M.Any(b => b.term is not ("jcc" or "jmp" or "fall") || b.succ.Any(t => t != T && (t <= g.idx || t > T)) || b.pred.Any(q => q < g.idx || q >= T))) continue;
                    if (M.Any(b => range(b.start, b.end).Any(k => ins[(int)k].mn is "call"))) continue;
                    // the count guard as LurCreatePeelGuard writes it (11.273 step 6: `if (count < k) goto R`; the vectorizer's count guard `n < 4` likewise): only a less-than relation to the rest.  A test
                    // `i >= n` to behind the loop is a zero-trip test, not a count guard (review 20: the rest of a known count behind `cmp rdx, 27; jge` was taken for a main region)
                    bool guard(Block b) => b.term == "jcc" && b.succ.Contains(T) && ins[(int)b.end - 1].mn is "jl" or "jb" or "jle" or "jbe" && range(max(b.start, b.end - 4), b.end - 1).Any(k => ins[(int)k] is { mn: "cmp" } x && x.ops[1] is { k: "i" } i && 2 <= i.val && i.val <= 64);
                    // VECT_IsaRuntimeChecks 101b1280 (09B, read): in front of a packed loop that needs SSE4.1 the compiler compares the library's processor level variable with 2 and jumps to the scalar loop when
                    // it is lower; the scheduler may put moves between the compare and the jump.  Only that compare of that variable (its address from the debug file or the library, rcpe.isalevel: a source's own
                    // `if (g >= 2)` has the same bytes, review 19; in the game a static-init fence is compared with 2 28,421 times), and only in front of packed instructions (probe leafold/ur2.cpp u9).
                    // Other levels than 2: not verified in the code
                    bool packedM = M.Any(b => range(b.start, b.end).Any(k => ins[(int)k].mn is "movups" or "movdqu" or "movupd" or "movdqa" or "addps" or "mulps" or "subps" or "paddd" or "pmulld" or "unpcklps" or "shufps"));
                    bool isa(Block b) {
                        if (!packedM || b.term != "jcc" || !b.succ.Contains(T) || ins[(int)b.end - 1].mn != "jl") return false;
                        for (long k = b.end - 2; k >= b.start; k--) {
                            var x = ins[(int)k];
                            if (x.mn is "mov" or "lea" or "movsxd" or "movzx" or "movdqa" or "movaps" or "xorps" or "nop") continue;
                            return x.mn == "cmp" && x.ops.Count == 2 && x.ops[0] is { k: "m", @base: "rip", w: 32 } m0 && x.ops[1] is { k: "i", val: 2 } && rcpe.isalevel() is long lv && m0.target == lv;
                        }
                        return false;
                    }
                    if (!guard(g) && !isa(g) && !M.Any(b => (guard(b) || isa(b)) && !loops(g.idx + 1, b.idx) && !L.Any(c => b.idx <= c.idx && c.idx < T && c.succ.Any(t => g.idx < t && t <= b.idx)))) continue;
                    // the rest: a test and a loop, no call in front of the loop
                    long h = -1; foreach (var b in L) if (b.idx >= T && b.succ.Any(t => T <= t && t <= b.idx)) { h = b.succ.Where(t => T <= t && t <= b.idx).Min(); break; }
                    if (h < 0 || L.Count(b => T <= b.idx && b.idx < h) > 3) continue;
                    // the rest loop goes on from where the main region stopped (LurUnroll 100866b0; ch11b 11.273, the result of LurUnrollModuloDoLoop: the rest test and the old loop ask the same i the copies stepped;
                    // LOOP_StripMine 101a6a10 likewise for the packed loop): an operand of the rest loop's test comes
                    // from a register the region writes, through copies, extensions and sums in front of the loop; the source's next loop starts anew (review 19, finding 2: a vectorized loop of a known count
                    // whose 2-copy rest was taken for a main region, with the source's next loop as its rest)
                    if (env("RC_GOESON") != "0" && !goeson(L, M, T, h)) continue;
                    unrolls += 1;
                    if (!act) continue;
                    // the pointer of the rest loop: taken from a pointer that went on through the main loop, or made anew from the index
                    foreach (var k in L.Where(b => T <= b.idx && b.idx < h).SelectMany(b => range(b.start, b.end)))
                        if (ins[(int)k] is { mn: "lea" } q && q.ops[1] is { k: "m" } m && m.@base is not (null or "rip" or "rsp")) stepped = m.index is null;
                    if (M.Any(b => range(b.start, b.end).Any(k => ins[(int)k].mn is "movups" or "movdqu" or "movupd" or "movdqa" or "addps" or "mulps" or "subps" or "paddd" or "unpcklps" or "shufps"))) packed = true;
                    // LurHoistConverts 10049d40 took the extensions of the index and of its limit out of the loop: `movsxd a, i; movsxd b, n; cmp a, b` was `i < n` of 4 bytes
                    var t0 = at[T]; bool inM(long k) => M[0].start <= k && k < M[^1].end;
                    // is the register the extension of a 4-byte value (or one that needs none) where instruction k reads it?
                    bool four(Op o, long k) {
                        for (long q = k - 1; q >= 0; q--) if (!inM(q) && ins[(int)q] is { ops.Count: > 0 } x && x.ops[0].k == "r" && x.ops[0].reg == o.reg && x.mn is not ("cmp" or "test" or "comiss" or "ucomiss" or "push" or "nop")) return x.mn == "movsxd" || x.ops[0].w == 32;
                        return false;
                    }
                    var cm = t0.end - 2 >= t0.start && ins[(int)t0.end - 1].mn[0] == 'j' && ins[(int)t0.end - 2] is { mn: "cmp" } cm0 && cm0.ops.All(o => o.k == "r" && o.w == 64) ? cm0 : null;
                    // the tests in front of it all that the rest test asks again: `n > 0`, the zero-trip test of the loop (LgZtripTest1), or the rest test of a vectorized loop whose rest was unrolled in turn
                    if (g.pred.Count == 1 && at[g.pred[0]] is { term: "jcc" } p0 && t0.term == "jcc" && p0.succ[0] == t0.succ[0] && p0.succ[0] > T && p0.end - 2 >= p0.start && ins[(int)p0.end - 2] is var z &&
                        (z.mn == "test" && z.ops[0].k == "r" && z.ops[1].k == "r" && z.ops[0].reg == z.ops[1].reg && ins[(int)p0.end - 1].mn is "jle" or "je" or "jbe" ||
                         cm is not null && z.mn == "cmp" && ins[(int)p0.end - 1].mn == ins[(int)t0.end - 1].mn && z.ops[0].k == "r" && z.ops[1].k == "r" && z.ops[0].reg == cm.ops[0].reg && z.ops[1].reg == cm.ops[1].reg)) {
                        twice.Add(p0.idx);                    // the lifter drops it: whether every way to the end sets rax is asked with this way in place
                    }
                    if (cm is not null && cm.ops.All(o => four(o, t0.end - 2))) cm.ops = new(cm.ops.Select(o => new Op("r") { reg = o.reg, w = 32 }));      // the low halves: the 4-byte registers themselves may be gone by now
                    var j = ins[(int)g.end - 1];
                    (j.mn, j.text) = ("jmp", F("jmp 0x%x", at[T].addr)); j.ops[0].val = at[T].addr;
                    (g.term, g.succ) = ("jmp", [T]);
                    foreach (var b in M) foreach (var k in range(b.start, b.end)) (ins[(int)k].mn, ins[(int)k].ops, ins[(int)k].text) = ("nop", [], "nop");
                    blocks = new(L.Where(b => !(g.idx < b.idx && b.idx < T)));
                    foreach (var b in blocks) b.pred = [];
                    foreach (var b in blocks) foreach (var t in b.succ) all_blocks[(int)t].pred.Add(b.idx);
                    reach = new(blocks.Select(b => b.idx));
                    again = true;
                    break;
                }
            }
        }

        bool goeson(Lst<Block> L, Lst<Block> M, long T, long h) {
            var latch = L.FirstOrDefault(b => b.idx >= h && b.succ.Contains(h)); if (latch is null || latch.term != "jcc") return true;
            var front = L.Where(b => T <= b.idx && b.idx < h).SelectMany(b => range(b.start, b.end)).ToList();
            if (front.Any(k => ins[(int)k].mn == "call")) return false;          // a call in front of the loop: its registers are the callee's (review 20, g18)
            Set<string> inM = new(M.SelectMany(b => range(b.start, b.end)).Select(k => ins[(int)k]).Where(x => x.ops.Count > 0 && x.ops[0].k == "r" && x.mn is not ("cmp" or "test" or "push")).Select(x => full(x.ops[0].reg!)));
            bool from(string r, int at, int depth) {
                if (depth > 6) return false;
                for (int q = at - 1; q >= 0; q--) {
                    var x = ins[(int)front[q]];
                    if (x.ops.Count == 0 || x.ops[0].k != "r" || full(x.ops[0].reg!) != r || x.mn is "cmp" or "test" or "push") continue;
                    if (x.mn == "xor" && x.ops.Count == 2 && x.ops[1].k == "r" && full(x.ops[1].reg!) == r) return false;
                    var src = x.ops.Skip(x.mn is "mov" or "movsxd" or "movzx" or "lea" ? 1 : 0).ToList();
                    if (src.Any(o => o.k == "m" && x.mn != "lea")) return false;
                    var regs = src.SelectMany(o => o.k == "r" ? new[] { o.reg! } : o.k == "m" ? new[] { o.@base, o.index }.Where(z => z is not null && z != "rip").Select(z => z!) : []).Select(full).Distinct().ToList();
                    return regs.Any(z => from(z, q, depth + 1));          // the same register (`movsxd rcx, ecx`) is followed further back
                }
                return inM.Has(r);
            }
            // the flag producer of the latch's jump and the registers it reads
            for (long k = latch.end - 2; k >= latch.start; k--) {
                var x = ins[(int)k];
                if (x.mn is "cmp" or "test" or "dec" or "inc" or "sub" or "add" or "and" or "or" or "xor" or "comiss" or "comisd" or "ucomiss" or "ucomisd") {
                    var regs = x.ops.Where(o => o.k == "r").Select(o => full(o.reg!)).Distinct().ToList();
                    // each register as it stands at the loop's entry: written inside the loop as a step of itself, so look in front of the loop
                    return regs.Any(r => from(r, front.Count, 0));
                }
                if (x.mn is not ("mov" or "lea" or "movsxd" or "movzx" or "nop")) break;
            }
            return false;                                                        // no test read: no proof that the rest goes on (review 20)
        }

        // ---- stack pointer
        /// <summary>rsp offset (relative to the entry value) before each instruction; the frame size; the frame register</summary>
        // rcfn.py:550
        public void _stack() {
            var ins = this.ins;
            Dict<long, long?> off = new();
            Dict<long, long?> entry = new([(0, 0)]);
            Lst<long> work = [0];
            var bl = blocks.ToDict(b => b.idx, b => b);
            Set<long> done = [];
            rsp_lost = [];
            chkstk = new();                                   // instruction index of the stack probe call / sub -> size
            again:
            while (on(work)) {
                long bi = work.Pop();
                if (done.Has(bi)) continue;
                done.Add(bi);
                var b = bl[bi];
                long? cur = entry[bi];
                foreach (var k in range(b.start, b.end)) {
                    var x = ins[k];
                    off[k] = cur;
                    if (cur is null) continue;
                    string mn = x.mn;
                    if (mn == "push") cur -= 8;
                    else if (mn == "pop") cur += 8;
                    else if (mn is "sub" or "add" && x.ops[0].k == "r" && x.ops[0].reg == "rsp") {
                        if (x.ops[1].k != "i") {
                            // frames over one page: `mov eax, SIZE; call __chkstk; sub rsp, rax` (the probe touches
                            // every page and returns with rax unchanged)
                            var (y, z) = k >= 2 ? (ins[k - 1], ins[k - 2]) : (null, null);
                            if (!(mn == "sub" && x.ops[1].k == "r" && x.ops[1].reg == "rax" && y!.mn == "call" && y.ops[0].k == "i" && z!.mn == "mov" && z.ops[0].k == "r" && z.ops[0].reg == "rax"
                                    && z.ops[1].k == "i")) throw new Unsupported("dynamic stack (alloca)");
                            chkstk[k - 1] = z.ops[1].val;
                            chkstk[k] = z.ops[1].val;
                            cur -= z.ops[1].val;
                            continue;
                        }
                        cur += mn == "sub" ? -x.ops[1].val : x.ops[1].val;
                    } else if (mn is "lea" or "mov" && x.ops[0].k == "r" && x.ops[0].reg == "rsp") {
                        // epilogue through a frame register; resolved by the executor
                        // after `mov rsp, r11` / `lea rsp, [rbp+k]` only pops and ret follow
                        cur = null;
                        rsp_lost.Add(k);
                    } else if (on(x.ops) && x.ops[0].k == "r" && x.ops[0].reg == "rsp" && mn is not ("cmp" or "test")) throw new Unsupported(F("rsp written by %s", mn));
                }
                foreach (var s in b.succ)
                    if (entry.TryGet(s, out var e)) {
                        if (e != cur && cur is not null && e is not null) throw new Unsupported("stack offsets disagree at a join");
                    } else {
                        entry[s] = cur;
                        work.Add(s);
                    }
            }
            // the body behind `__except` runs in the same frame as the `__try` body: its stack offset is that of the body's first instruction
            bool more = false;
            foreach (var sc in scopes) {
                if (sc.target == 0) continue;
                long tk = range(ins.Count).FirstOrDefault(k => ins[k].addr == sc.target, -1), bk = range(ins.Count).FirstOrDefault(k => ins[k].addr == sc.begin, -1);
                if (tk < 0 || bk < 0 || !first.TryGet(tk, out long tb) || done.Has(tb) || !bl.Has(tb) || !off.TryGet(bk, out var ob) || ob is null) continue;
                entry[tb] = ob; work.Add(tb); more = true;
            }
            if (more) goto again;
            rsp = off;
            Lst<long> vals = new(off.Values.Where(v => v is not null).Select(v => v!.Value));
            frame = on(vals) ? -min(vals) : 0;
            prolog_end = va + unwind.prolog;
        }

        // rcfn.py:610
        public long body_rsp() => -frame;

        // rcfn.py:613
        public string dump() {
            Lst<string> @out = [];
            foreach (var b in blocks) {
                @out.Add(F("B%d %s succ %s pred %s", b.idx, b.term, b.succ, b.pred));
                foreach (var k in range(b.start, b.end)) @out.Add(F("   %3d %x %-40s rsp%s", k, ins[k].addr, ins[k].text, rsp.Get(k)));
            }
            return "\n".Join(@out);
        }
    }

    // rcfn.py:622
    public static void main(Lst<string> argv) {
        string a = argv[0];
        var sk = pdbfull.get(a)!;
        var f = new Fn(int64(a, 16), (long)sk["size"]);
        print(f.dump());
        var u = f.im.unwind(f.va);
        print(F("frame %x prolog_end %x unwind %s", f.frame, f.prolog_end, u is null ? "{}" : F("{'flags': %d, 'prolog': %d, 'codes': %d, 'frame_reg': %d, 'handler_rva': %s, 'begin': %d, 'end': %d, 'lsda_rva': %s}",
            u.flags, u.prolog, u.codes, u.frame_reg, u.handler_rva, u.begin, u.end, u.lsda_rva)));
        if (f.scopes.Count > 0) print("scopes " + string.Join(" ", f.scopes.Select(q => F("%x-%x filter %x target %x", q.begin, q.end, q.filter, q.target))));
    }
}
