/// <summary>Signatures for the reverse compiler: which argument registers a callee takes.
/// 
/// Sources, in this order (the first that answers):
///   1. devcalls: the callee's real prototype from the dev build's PDB (functions with an instruction-identical
///      dev twin),
///   2. pdbfull get(callee): the callee's own skeleton,
///   3. own analysis of the callee's bytes in the game image: the argument registers it reads before writing them and
///      the stack parameters it reads (a lower bound; never guessed from names).</summary>
public static partial class rcsig {
    public static readonly Cs MD = new(64);
    public static readonly Lst<string> _ARGS = rcfn.ARG_G + rcfn.ARG_X;
    /// <summary>(address, depth) -> what live_in found</summary>
    public sealed class Live : Dict<(long, long), (Set<string>, long, bool)> {
        public static implicit operator Val(Live d) => Val.Of(d);
    }
    public static readonly Live _LIVE = new();

    // rcsig.py:25
    public static string? _canon(CsInsn i, long r) {
        var n = i.reg_name(r);
        return n is not null && rcfn.REG.TryGet(n, out var c) ? c.Item1 : null;
    }

    /// <summary>where the jump through a table at `at` goes in the function va (LoSwitch 10155030 writes it); null when it is no such jump.  A parameter that only the cases of a switch read was not seen without
    /// this, and what stands in its register then counted as 0</summary>
    // probe: runs/low/claude/pr/B_sw3.cpp t1, t2 (k is read behind the table only)
    internal static Set<long>? tables(long va, long at) {
        try {
            if (rctruth.size_of(Fmt.F("0x%x", va)) is not long size || at < va || at >= va + size) return null;
            var f = new rcfn.Fn(va, size);
            return f.at.TryGet(at, out long j) && f.switches.TryGet(j, out var s) ? new(s.targets.Select(k => f.ins[(int)k].addr)) : null;
        } catch (Exception e) when (e is rcfn.Unsupported or ValueError or KeyError or IndexError) { return null; }
    }

    /// <summary>a function with `...` stores the registers of its open parameters to their home cells in front of everything else (MdmGenProlog 10092c80; r_j..r9 in the bytes), whatever it was handed: only the
    /// fixed parameters are known to be read.  A caller that leaves r8 and r9 alone in front of it hands on nothing, or its own third and fourth parameter; the bytes of the call are the same (live_in with
    /// `handing`).  RC_VARLIVE=0: always handed on</summary>
    static readonly bool VARLIVE = env("RC_VARLIVE") != "0";
    static long? fixedof(long va) => rcdec.variadic().TryGet(va, out long n) ? n : null;

    /// <summary>(set of argument registers read before written, number of stack parameters read, complete) for the code at
    /// va. complete is False when an indirect jump / call hides further reads.  handing: see VARLIVE</summary>
    // rcsig.py:31
    public static (Set<string>, long, bool) live_in(long va, long depth = 0, bool handing = false) {
        if (_LIVE.Count == 0 && rcpe.EXT is not null) rcext.seed_live(_LIVE);
        if (!VARLIVE) handing = true;
        var question = (va, handing ? ~depth : depth);
        if (_LIVE.TryGet(question, out var known)) return known;                                                    // the depth cuts the way into further calls, so it is part of the question
        var im = rcpe.image();
        Set<string> reads = new(); long nstack = 0; bool complete = true;
        Dict<long, Set<string>> seen = new();                  // address: the argument registers written on every way that led there so far
        Lst<(long, Set<string>, long, Dict<string, long>)> work = [(va, new(), 0, new())];
        long budget = 500, again = env("RC_WAYS") == "0" ? 0 : 1500;
        while (on(work) && budget > 0) {
            var (addr, written, rsp, alias) = work.Pop();
            alias = alias.Copy();
            written = written.Copy();
            long probe = 0;
            while (budget > 0) {
                if (seen.TryGet(addr, out var before)) {       // a way on which fewer of them were written: what is read from here on may be a parameter all the same
                    if (again <= 0 || (before - written).Count == 0) break;
                    seen[addr] = before & written; again -= 1;
                } else {
                    seen[addr] = written.Copy();
                    budget -= 1;
                }
                Bytes code;
                try {
                    code = im.read(addr, 16);
                } catch (ValueError) {
                    complete = false;
                    break;
                }
                var ins = next(MD.disasm(code, addr, 1), null!);
                if (ins is null) {
                    complete = false;
                    break;
                }
                string mn = ins.mnemonic;
                var ops = ins.operands;
                Lst<long> r0, w0;
                try { (r0, w0) = ins.regs_access(); } catch (CsError) { (r0, w0) = ([], []); }
                Set<string?> rr = new(r0.Select(r => _canon(ins, r)));
                Set<string?> rw = new(w0.Select(r => _canon(ins, r)));
                bool same = ops.Count == 2 && ops[0].type == capstone.X86_OP_REG && ops[1].type == capstone.X86_OP_REG &&
                    ops[0].reg == ops[1].reg && mn is "xor" or "sub" or "pxor" or "xorps" or "xorpd" or "sbb";
                if (same || mn == "or" && ops.Count == 2 && ops[0].type == capstone.X86_OP_REG && ops[1].type == capstone.X86_OP_IMM &&
                        ops[1].imm is -1 or 0xffffffff)                                                                // `or r, -1` sets a constant
                    rr.Discard(_canon(ins, ops[0].reg));
                if (mn.StartsWith("cmov")) rr.Add(_canon(ins, ops[0].reg));      // the target keeps its value where the condition does not hold: a read, which capstone does not say
                // stack parameters
                foreach (var (n, o) in enumerate(ops)) {
                    if (o.type != capstone.X86_OP_MEM || o.mem.index != 0) continue;
                    var b = o.mem.@base != 0 ? ins.reg_name(o.mem.@base) : null;
                    long? @base = b == "rsp" ? rsp : b is not null && alias.TryGet(b, out long at) ? at : null;
                    if (@base is null || mn == "lea") continue;
                    long slot = @base.Value + o.mem.disp;
                    bool wr = n == 0 && (mn is "mov" or "movss" or "movsd" or "movaps" or "movups" or "movdqa" or "movdqu" or "movq" or "movd" || mn is "and" or "or" && ops[1].type == capstone.X86_OP_IMM && ops[1].imm == (mn == "or" ? -1 : 0));
                    if (slot >= 0x28 && !wr) nstack = max(nstack, fdiv(slot - 0x28, 8) + 1);
                }
                if (mn is "call" or "jmp" || ins.group(capstone.CS_GRP_JUMP)) rr.Discard("rsp");
                foreach (var r in rr)
                    if (r is not null && _ARGS.Contains(r) && !written.Has(r)) reads.Add(r);
                // control
                if (mn == "ret" || mn == "int3") break;
                if (mn == "mov" && ops[0].type == capstone.X86_OP_REG && ins.reg_name(ops[0].reg) == "eax" && ops[1].type == capstone.X86_OP_IMM) probe = ops[1].imm;
                if (mn == "call" && probe != 0 && im.read(addr + ins.size, 3) == new Bytes([0x48, 0x2b, 0xe0])) {
                    rsp -= probe;                                                                                      // frame over one page: __chkstk leaves the arguments alone
                    addr += ins.size + 3;
                    continue;
                }
                if (mn is "call" or "jmp" && imported(ins) is { } known_as) {                                              // an import whose name tells its parameters reads those that nothing has set
                    foreach (var (i, (kind, _)) in enumerate(from_pdb(known_as, on(known_as.Get("cls")) && !known_as.Bool("static")))) {
                        if (known_as.List("params").Count > 0 && known_as.List("params")[-1L] == "void" && i >= known_as.List("params").Count - 1) break;      // `...`
                        if (i >= 4) { if (mn == "jmp") nstack = max(nstack, i - 3); continue; }
                        var r = kind == "x" ? rcfn.ARG_X[i] : rcfn.ARG_G[i]; if (!written.Has(r)) reads.Add(r);
                    }
                    if (mn == "jmp") break;
                    written.Update(_ARGS); addr += ins.size; continue;
                }
                if (mn == "call") {
                    // what a callee reads counts only in front of the first call: behind a call the registers a later callee reads may be kept across a known callee, but the scan of
                    // that later callee is not exact enough to name parameters of this function (c891: a function of 1,107 bytes got two made-up parameters); "@call" marks the way
                    if (on(ops) && ops[0].type == capstone.X86_OP_IMM && depth < 2) {
                        var (cr, _, _) = live_in(ops[0].imm, depth + 1, handing);
                        if (!handing && fixedof(ops[0].imm) is long fix) cr = new(cr.Where(r => rcfn.ARG_G.Cut(0, fix).Contains(r)));
                        if (!written.Has("@call")) reads.Update(new Lst<string>(cr.Where(r => !written.Has(r))));
                    } else if (on(ops) && ops[0].type == capstone.X86_OP_IMM) complete = false;
                    else complete = false;                                                                             // an indirect call may take any register still unwritten
                    // a callee of this binary destroys only the registers its code writes (LoAddCallScratchRegs 100be5f0, 13.53): a parameter read behind it is still the caller's own (review 13)
                    if (on(ops) && ops[0].type == capstone.X86_OP_IMM && rcfn.kills(ops[0].imm) is { } KS) written.Update(new Lst<string>(_ARGS.Where(r => KS.Contains(rcfn.full(r)))));
                    else written.Update(_ARGS);
                    written.Add("@call");
                    addr += ins.size;
                    continue;
                }
                if (mn == "jmp") {
                    if (on(ops) && ops[0].type == capstone.X86_OP_IMM) {
                        // a tail call (the frame is gone) or a jump inside the function: follow it either way.  Behind a call, the code of another function counts as a callee's (above)
                        if (written.Has("@call") && (ops[0].imm < va || rctruth.size_of(Fmt.F("0x%x", va)) is not long fsz || ops[0].imm >= va + fsz)) written.Update(_ARGS);
                        if (!handing && ops[0].imm != va && fixedof(ops[0].imm) is long fix) { reads.Update(new Lst<string>(rcfn.ARG_G.Cut(0, fix).Where(r => !written.Has(r)))); break; }
                        addr = ops[0].imm;
                        continue;
                    }
                    if (tables(va, addr) is { } T) {                                                                   // the cases of a switch are ways like any other
                        foreach (long to in T) work.Add((to, written.Copy(), rsp, alias.Copy()));
                        break;
                    }
                    complete = false;
                    break;
                }
                if (ins.group(capstone.CS_GRP_JUMP) && on(ops) && ops[0].type == capstone.X86_OP_IMM) work.Add((ops[0].imm, written.Copy(), rsp, alias.Copy()));
                // effects on the tracked state
                if (mn == "push") rsp -= 8;
                else if (mn == "pop") rsp += 8;
                else if (mn is "sub" or "add" && ops[0].type == capstone.X86_OP_REG && ins.reg_name(ops[0].reg) == "rsp" && ops[1].type == capstone.X86_OP_IMM)
                    rsp += mn == "sub" ? -ops[1].imm : ops[1].imm;
                else if (mn == "mov" && ops.Count == 2 && ops[0].type == capstone.X86_OP_REG && ops[1].type == capstone.X86_OP_REG && ins.reg_name(ops[1].reg) == "rsp")
                    alias[ins.reg_name(ops[0].reg)!] = rsp;
                else if (mn == "lea" && ops[1].mem.@base != 0 && ops[1].mem.index == 0 && (ins.reg_name(ops[1].mem.@base) == "rsp" || alias.Has(ins.reg_name(ops[1].mem.@base)!))) {
                    var b = ins.reg_name(ops[1].mem.@base)!;
                    var d = ins.reg_name(ops[0].reg)!;
                    long v = (b == "rsp" ? rsp : alias[b]) + ops[1].mem.disp;
                    if (d == "rsp") rsp = v;
                    else alias[d] = v;
                } else
                    foreach (var r in rw)
                        if (r is not null) alias.Pop(r, 0);
                foreach (var r in rw)
                    if (r is not null && _ARGS.Contains(r)) written.Add(r);
                addr += ins.size;
            }
        }
        if (budget <= 0) complete = false;
        _LIVE[question] = (reads, nstack, complete);
        return _LIVE[question];
    }

    /// <summary>the signature of the import a call or jump goes to, through its slot or the linker's jump to it; null: no import, or its name tells nothing</summary>
    static Obj? imported(CsInsn ins) {
        if (!on(ins.operands)) return null; var o = ins.operands[0];
        long to = o.type == capstone.X86_OP_IMM ? o.imm : o.type == capstone.X86_OP_MEM && o.mem.index == 0 && o.mem.@base != 0 && ins.reg_name(o.mem.@base) == "rip" ? ins.address + ins.size + o.mem.disp : 0;
        return to != 0 && rcpe.called(to) is { } n ? named(n) : null;
    }
    /// <summary>['r' | 'x' | '?'] per argument position from a live-in set</summary>
    // rcsig.py:159
    public static Lst<string> kinds_from_live(Set<string> reads, long nstack) {
        long n = 0;
        foreach (var i in range(4))
            if (reads.Has(rcfn.ARG_G[i]) || reads.Has(rcfn.ARG_X[i])) n = i + 1;
        Lst<string> @out = [];
        foreach (var i in range(n)) {
            var (g, x) = (reads.Has(rcfn.ARG_G[i]), reads.Has(rcfn.ARG_X[i]));
            @out.Add(x && !g ? "x" : g && !x ? "r" : "?");
        }
        if (nstack != 0) @out.Extend(new Lst<string> { "?" } * (4 - @out.Count) + new Lst<string> { "s" } * nstack);
        return @out;
    }

    static readonly Dict<string, Tup> TYPES = new([("bool", new("i", 8, false)), ("char", new("i", 8, true)), ("signed char", new("i", 8, true)),
        ("unsigned char", new("i", 8, false)), ("short", new("i", 16, true)), ("unsigned short", new("i", 16, false)),
        ("wchar_t", new("i", 16, false)), ("int", new("i", 32, true)), ("long", new("i", 32, true)),
        ("unsigned int", new("i", 32, false)), ("unsigned long", new("i", 32, false)), ("unsigned", new("i", 32, false)),
        ("__int64", new("i", 64, true)), ("unsigned __int64", new("i", 64, false)), ("long long", new("i", 64, true)),
        ("unsigned long long", new("i", 64, false)), ("float", new("f", 32)), ("double", new("f", 64)),
        ("HRESULT", new("i", 32, true))]);

    /// <summary>PDB type text -> ('i', bits, signed) | ('f', bits) | ('p',) pointer | None (void) | ('?',) class by value</summary>
    // rcsig.py:174
    public static Tup? parse_type(string? t) {
        if (t is null) return new("?");
        t = t.Strip();
        foreach (var q in new[] { "const ", "volatile " })
            while (t.StartsWith(q)) t = t.Cut(q.Length);
        if (t.EndsWith(" const")) t = t.Cut(null, -6);
        if (t.Contains('*') || t.Contains('&') || t.Contains('(')) return new("p");
        if (t is "void" or "") return null;
        return TYPES.Get(t) ?? new("?");
    }

    /// <summary>arg descriptors [(kind 'r'|'x', parsed type)] from a devcalls / pdbfull signature</summary>
    // rcsig.py:198
    public static Lst<(string, Tup)> from_pdb(Obj s, bool has_this) {
        Lst<(string, Tup)> @out = [];
        if (has_this) @out.Add(("r", new("p")));
        if (on(s.Get("hidden"))) @out.Add(("r", new("p")));
        foreach (var t in s.Get("params").As<Lst<Val>>() ?? []) {
            var p = parse_type(t.IsNone ? null : (string)t);
            @out.Add((p is not null && p[0] == "f" ? "x" : "r", p!));
        }
        return @out;
    }

    static readonly Rx BYVALUE = re.compile(@"\b(?:class|struct|union) [^*&]*$");
    static readonly Dict<string, Obj?> _NAMED = new();
    /// <summary>the parameters and the return type of an imported C++ function: its decorated name holds them.  A C name is looked up in the list of the runtime library (rccrt).  Null for another C name, for data, and for a function that returns a class by value
    /// (whether the caller hands over a place for the result depends on the class)</summary>
    public static Obj? named(string n) {
        lock (_NAMED) if (_NAMED.TryGet(n, out var known)) return known;
        var r = n.StartsWith("?") ? rcext.prototype(n) : env("RC_CRT") == "0" ? null : rccrt.of(n);
        if (r is not null && n.StartsWith("?") && BYVALUE.search(rcext.undecorate(n).Partition("__cdecl").Item1.Strip()) is not null) r = null;
        lock (_NAMED) return _NAMED[n] = r;
    }

    static readonly Set<string> VOIDS = ["free", "_aligned_free", "qsort", "srand", "longjmp", "exit", "_exit", "abort"];
    /// <summary>is the function at va an import that returns nothing, by its decorated name or as a runtime function?</summary>
    public static bool novalue(long va) => rcpe.called(va) is { } n && (VOIDS.Has(n) || named(n) is { } s && s.StrOr("ret") == "void");

    /// <summary>{address: number of fixed parameters} of the functions declared with `...`, read from their own bodies
    /// 
    /// A variadic function stores its register arguments r_j..r9 to their home cells in the prologue and takes the address of
    /// home cell j (va_start); j is the number of fixed parameters.  The call sites do not show it.</summary>
    // rcsig.py:211
    public static Dict<long, long> variadic() {
        var im = rcpe.image();
        Lst<(long, long)> F;
        if (rcpe.EXT is not null) F = sorted(rcpe.EXT.sizes.Items);
        else {
            var D = Json.obj(path(rcpath.ROOT, "local", "f4check", "function_index.json")).List("functions").Select(d => d.As<Obj>()!);
            F = sorted(D.Select(d => (d["address"].IsStr ? int64((string)d["address"], 16) : (long)d["address"], (long)d["size"])));
        }
        var s = next(im.secs.Where(x => x.Item1.StartsWith(".text")));
        long @base = im.@base + s.Item2;
        var B = im.read(@base, s.Item3);
        Dict<string, long> G = new([("rcx", 0), ("rdx", 1), ("r8", 2), ("r9", 3)]);
        var cell = re.compile(@"(?:qword ptr )?\[rsp \+ (0x[0-9a-f]+|\d+)\]");
        Dict<long, long> @out = new();
        foreach (var (a, n) in F) {
            if (B.Cut(a - @base, a - @base + min(n, 48)).Find([0x4c, 0x89, 0x4c, 0x24, 0x20]) < 0) continue;             // mov [rsp+20h],r9
            Lst<rccmp.GI> I;
            try { I = rccmp.game(a, min(n, 400)); } catch (Exception) { continue; }
            long sp = 0; Set<long> home = new(); long? got = null;
            foreach (var x in I.Cut(null, 60)) {
                Lst<string> o = new(x.ops.SplitBy(",").Select(p => p.Strip())); M? m;
                if (x.mn == "push") sp += 8;
                else if (x.mn == "sub" && o[0] == "rsp" && o[1].StartsWith("0x")) sp += int64(o[1], 16);
                else if (x.mn == "mov" && G.Has(o[1]) && (m = cell.match(o[0])) is not null && int64(m.g(1), 0) - sp == 8 * (G[o[1]] + 1)) home.Add(G[o[1]]);
                else if (x.mn == "lea" && (m = cell.match(o[1])) is not null) {
                    long q = fdiv(int64(m.g(1), 0) - sp, 8) - 1;
                    if (0 <= q && q <= 3 && all(range(q, 4), k => home.Has(k))) {
                        got = q;
                        break;
                    }
                }
            }
            if (got is not null) @out[a] = got.Value;
        }
        return @out;
    }

    public static void main(Lst<string> argv) {
        if (argv.Cut(0, 1) == new Lst<string> { "live" }) foreach (string x in argv.Cut(1)) { var (R, n, all) = live_in(int64(x, 16)); print(x, " ".Join(sorted(R)), n, all); }
        if (argv.Cut(0, 1) == new Lst<string> { "variadic" }) {
            var V = variadic();
            string p = path(rcpath.ROOT, "data", "variadic.json");
            Json.dump(new Obj(sorted(V.Items).Select(e => (hex(e.k), (Val)e.v))), p);
            print(V.Count, "variadic functions ->", p.Replace('/', '\\'));
        }
    }
}
