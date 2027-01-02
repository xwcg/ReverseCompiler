using static rcfn;
using static rcsem;
using V = rcsem.V;

/// <summary>rcdec: own decompiler from the game's bytes to compilable C++, built on VALUES (rcsem), for the
/// reverse compiler. No third-party lifter.
///
///   rc rcdec ADDR [--cand N] [--dump] [--opt key=value ...]     print candidate N (default 0)
///   rc rcdec ADDR --check [--all]                                compile candidate(s), diff with the game
///
/// Pipeline: rcfn (decode, blocks, stack) -> rcsem (symbolic execution per block: registers, flags, stack slots) ->
/// here: phi placement on demand, normalisation of reads (widths), call / return signatures, symbols (phi webs),
/// expression trees (a value with one use folds into its user, a multi-use value becomes a local), statements in the
/// game's instruction order of their roots, structured control flow from the block layout, C++ text.
///
/// candidates(addr) yields variants along the explicit decision dimensions in DIMENSIONS.</summary>
public static partial class rcdec {
    /// <summary>values that stand for a whole location: read at a width, they keep a node that says so</summary>
    public static readonly Lst<string> NOMINAL = ["phi", "init", "ret", "undef"];
    public static readonly Lst<string> LEAF = ["const", "fconst", "ga", "stk", "init", "phi", "undef"];
    /// <summary>the value under transfer-free wrappers (a narrower read, the implicit zero extension of a 32-bit write)</summary>
    // rcemit.py:29
    public static V core(V v) {
        while (v.op == "trunc" || v.op == "zext" && v.x == "imp" || v.op is "asf" or "vlow") v = v.a[0];
        return v;
    }

    /// <summary>operations whose low n bits depend on the low n bits of their operands only</summary>
    public static readonly Lst<string> SLICED = ["select", "and", "or", "xor", "add", "sub"];

    /// <summary>decision dimensions of the candidate generator: name -> choices (the first is the canonical reading)</summary>
    public static readonly Dict<string, Lst<string>> DIMENSIONS = new([
        ("multiuse", ["named", "repeat"]),      // a multi-use pure value: a named local, or the expression repeated
        ("loops", ["dowhile", "while"]),        // a rotated loop: do-while under its guard, or while
        ("flow", ["structured", "goto"]),       // structured if / loops, or labels and gotos in block order
        // one return per path; a result variable at a shared return block; or every path that ends in the epilogue and
        // `ret` joined at one synthetic exit (the compiler duplicated the return tail): a result variable, one return
        ("returns", ["multi", "single", "merged"]),
        ("sign", ["signed", "unsigned"]),       // integer variables without a signedness fingerprint
        ("commute", ["asm", "swap"]),           // operand order of commutative operations
        ("cmpzero", ["explicit", "plain"]),     // `if (x != 0)` or `if (x)`
        ("shift", ["shl", "mul"]),              // `x << n` or `x * 2^n` (same shl, different schedule)
        ("memform", ["direct", "element"]),     // `*(T *)(p + c)` or `((T *)(p + c))[0]` (alias information)
        ("ilockname", ["frame", "never"]),      // interlocked result kept in a named local (by the frame fingerprint)
        ("order", ["asm", "offset"]),           // adjacent stores to one object: game order or ascending offsets
        ("imm16", ["bytes", "word"]),           // `mov word ptr [m], imm16`: two merged byte stores or a word store
        ("wrap", ["scalar", "struct"]),         // a local in a callee-saved register: scalar or one-member class object
        ("tails", ["merge", "asm"]),            // equal tails of an `if` arm and the code behind it: written once, or twice
        // address-taken frame objects of a function that leaves through a tail jump: declared in a block that closes
        // ahead of the jump (the compiler makes no tail jump while such an object is in scope), or at function level
        ("scope", ["block", "flat"]),
        // two condition blocks that share a target (the second entered only from the first, no statement of its own):
        // nested `if`s with gotos where the layout does not nest, or one compound condition `a && b` / `a || b`
        ("conds", ["nested", "compound"]),
    ]);

    public static Dict<string, long> _KIT_SIZE = new();

    /// <summary>size of a function the PDB skeleton does not cover: the kit's function index</summary>
    // rcdec.py:66
    public static long? _kit_size(string addr) {
        if (rcprog.USE is not null) return rcprog.size(addr);            // the whole binary as input (RC_PROG): the size the binary gives, not the debug data's
        if (rcpe.EXT is not null) return rcpe.EXT.size(addr);
        if (!on(_KIT_SIZE)) {
            string p = path(rcpath.ROOT, "local", "f4check", "function_index.json");
            if (File.Exists(p))
                foreach (var f in Json.obj(p).List("functions").Select(x => x.As<Obj>()!)) _KIT_SIZE[f.Str("address").ToLowerInvariant()] = f.Long("size");
            _KIT_SIZE[""] = 0;
        }
        return _KIT_SIZE.TryGet(addr.ToLowerInvariant(), out long n) ? n : null;
    }

    /// <summary>True: a constant reaching a variable over several edges is written once. Measured
    /// 2026-12-22 on 50 functions with such a site: no difference in rows (2946 / 2941)</summary>
    public static bool ASG_ONCE = false;

    public static Dict<long, long>? _VARIADIC = null;

    /// <summary>functions with `...` by their own code (rcsig variadic): address -> number of the parameters in front of it</summary>
    // rcdec.py:87
    public static Dict<long, long> variadic() {
        if (rcpe.EXT is not null) return rcpe.EXT.variadic();
        if (_VARIADIC is null)
            try {
                _VARIADIC = dict(Json.obj(path(rcpath.ROOT, "data", "variadic.json")).Items.Select(q => (int64(q.k, 16), (long)q.v)));
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                _VARIADIC = new();
            }
        return _VARIADIC;
    }
    // rcdec.py:100
    public partial class Dec {
        public long va; public string addr;
        public Obj sk;
        /// <summary>the choices of this reading: dimension -> choice, flip, join, xleft</summary>
        public Obj opt;
        /// <summary>number of floats left in an argument register that may lie there by chance (_call_args)</summary>
        public long xlefts;
        /// <summary>per-site flips: ("multiuse", value index) ...</summary>
        public Set<(string, Val)> flip;
        public rcfn.Fn fn; public rcsem.Sem sem;
        public Dict<long, Block> B;
        public Lst<string> notes;
        /// <summary>instruction -> index of its block</summary>
        public Dict<long, long> blk_of;
        /// <summary>decision sites found: (dimension, key) -> description</summary>
        public Dict<(string, Val), string> sites;
        /// <summary>site -> instruction indexes where its effect shows (statement positions between two instructions are floats)</summary>
        public Dict<(string, Val), Lst<Val>> site_pos;
        /// <summary>the synthetic exit block of returns=merged</summary>
        public long? xret;
        /// <summary>switch block -> block of its bound check</summary>
        public Dict<long, long> sw_fold = null!;
        public Set<long> sw_guard = null!;
        /// <summary>values at the entry of a block, the phis among them, replaced phi -> value, values at the function's entry</summary>
        public Dict<(long, Val), V> _ev = null!; public Lst<V> phis = null!; public Dict<long, V> _rep = null!; public Dict<Val, V> _inits = null!;
        public Dict<Tup, V> _tr = null!; public Dict<long, V> _vec = null!;
        /// <summary>addresses of thread-local variables; instructions that read the thread's block index</summary>
        public Set<long> tls_vars = null!; public Set<Val> _tls_idx = null!;
        public Dict<long, V> _n = null!;
        public Dict<long, long>? _idom; public Dict<long, Dict<Tup, long>>? _zf;
        public bool own_hidden;
        /// <summary>our parameters: [kind, parsed type (Tup) or None, name or None]; the emitter changes them in place</summary>
        public Lst<Lst<Val>> @params = null!;
        public Tup? own_ret;
        /// <summary>address of a called function -> its signature in the debug records (devcalls)</summary>
        public Dict<long, Obj> dev = null!;
        public Lst<V> calls = null!, rets = null!;
        public Tup? ret_ty; public bool ret_zeroed;
        /// <summary>width and float kind of the full-register values</summary>
        public Dict<long, long> W = null!; public Dict<long, string> K = null!;
        public Func<long, long> _webroot = null!;
        public Dict<long, V> _f = null!, live = null!;
        public Set<long> _force_named = null!;
        // from _analyze on
        public Dict<long, bool> _resl = null!; public Dict<long, Lst<V>> _users = null!;
        /// <summary>return block -> the joined value it only returns</summary>
        public Dict<long, V> retphi = null!;
        /// <summary>phi -> root of its web; root -> the phis that are one variable</summary>
        public Dict<long, long> web = null!; public Dict<long, Lst<V>> webs = null!;
        /// <summary>ids of values that get their own local, of values written out at each use across blocks (site xrepeat), of joins kept as temporaries</summary>
        public Set<long> named = null!, _lcopy = null!, xrep = null!, temp_phi = null!;
        /// <summary>value id -> web root: the value's definition is an assignment to the web</summary>
        public Dict<long, long> bound = null!;
        public Set<long>? _nulltest, _ringmask;
        /// <summary>value id of a load -> its statement position</summary>
        public Dict<long, double> _lpos = null!;
        public Item? ret_init; public Dict<long, Lst<Item>>? ret_init_blocks;
        /// <summary>value id -> [(user node, block idx, position)]</summary>
        public Dict<long, Lst<(V, long?, Val)>> uses = null!;
        /// <summary>block -> its statements</summary>
        public Dict<long, Lst<Item>> items = null!;

        public static readonly Dict<string, string> _CC_SWAP = new([("e", "e"), ("ne", "ne"), ("l", "g"), ("g", "l"), ("le", "ge"), ("ge", "le"), ("b", "a"), ("a", "b"),
            ("be", "ae"), ("ae", "be")]);
        public static readonly Lst<string> _RAX_IMPLICIT = ["cmpxchg", "mul", "div", "idiv", "cdq", "cqo", "cdqe", "cwde", "cbw", "xadd", "stosd", "stosq", "stosb", "stosw", "scasb"];
        public static readonly Lst<string> _VOLATILE = ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11"];
        public static readonly Lst<string> _INPLACE = ["add", "sub", "and", "or", "xor", "btr", "bts", "btc", "shl", "shr", "sar", "inc", "dec", "neg", "not", "imul", "rol", "ror"];
        public static readonly Lst<string> _RMW_MN = ["inc", "dec", "add", "sub", "and", "or", "xor", "shl", "shr", "sar", "neg", "not"];

        /// <summary>functions that do not come back, and the compiler of this function knew it (Fn.stops)</summary>
        public Lst<long> stops = [];
        // rcdec.py:101
        public Dec(string addr, Obj? opts = null, Obj? sk = null) {
            va = int64(addr, 16);
            this.addr = Fmt.F("0x%x", va);
            this.sk = sk ?? (pdbfull.get(this.addr) is Obj r && on(r) ? r : new());
            // the kit's function index describes the game; a PDB record of another size is another function
            // (a low-tier pairing), so nothing of it is used then
            long? size = _kit_size(this.addr);
            if (!on(size) && rcprog.USE is not null) throw new Unsupported("not a function start of the program table " + rcprog.USE);       // whole-binary input: no size from the debug data (review 7)
            if (!on(size)) size = this.sk.Opt("size");
            if (!on(size)) throw new Unsupported("no size");
            if (sk is null && this.sk.Opt("size") is long z && z != size) this.sk = new();
            opt = new(DIMENSIONS.Items.Select(q => (q.k, (Val)q.v[0])));
            if (opts is not null) opt.Update(opts);
            xlefts = 0;
            flip = new((opt.Get("flip").Obj as IEnumerable<Val> ?? []).Select(f => ((string)f[0], f[1])));
            fn = new Fn(va, (long)size!);
            if (opt.Has("unr")) fn.unroll(opt.Get("unr") != "0");
            if (env("RC_STOPS") != "0") stops = fn.stops();
            Dict<long, long> osz = new();
            Set<long> novol = [];
            Set<long> fglob = [];
            long num(Val key) => key.IsStr ? int64((string)key) : (long)key;
            foreach (var (kind, key) in sorted(flip, f => str(f))) {
                if (kind == "objsize") {                         // ("objsize", "<frame offset>:<bytes>")
                    var (off, _, n) = str(key).Partition(":");
                    osz.SetDefault(int64(off), int64(n));
                } else if (kind == "volslot")                    // ("volslot", frame offset): read as a plain scalar
                    novol.Add(num(key));
                else if (kind == "fglob")                        // ("fglob", address): a float global, not a literal
                    fglob.Add(num(key));
            }
            LAX = opt.Bool("join");
            sem = new Sem(fn, this.sk, objsize: osz, novol: novol, fglob: fglob);
            B = fn.blocks.ToDict(b => b.idx, b => b);
            notes = [];
            var thr = _thread_find();                            // tests the compiler threaded away on some edges
            if (any(thr, t => flip.Has(t.key))) {
                _rethread(new(thr.Where(t => flip.Has(t.key))));
                sem = new Sem(fn, this.sk, objsize: osz, novol: novol, fglob: fglob);
            }
            _idom = null;                                        // the graph changes again (returns=merged)
            blk_of = new();
            foreach (var b in fn.blocks)
                foreach (var k in range(b.start, b.end)) blk_of[k] = b.idx;
            B = fn.blocks.ToDict(b => b.idx, b => b);
            sites = new();
            site_pos = new();
            foreach (var (off, (_, alts, pos)) in sorted(sem.obj_alt.Items, q => q.k))
                foreach (var n in alts) {                        // the size of a frame object the bytes do not settle
                    (string, Val) key = ("objsize", Fmt.F("%d:%d", off, n));
                    sites[key] = Fmt.F("frame object at %+#x: %d bytes (canonical: see rcsem)", off, n);
                    site_pos[key] = pos;
                }
            foreach (var (off, (n, ks, kl)) in sorted(sem.vol_seen.Items, q => q.k)) {
                (string, Val) key = ("volslot", off);            // a scalar slot stored and read back: volatile, or not
                sites[key] = Fmt.F("frame slot at %+#x (%d bytes) is stored at ins %d and read back at ins %d", off, n, ks, kl);
                site_pos[key] = [ks, kl];
            }
            foreach (var (key, desc, pos, _, _, _) in thr) {
                sites[key] = desc;
                site_pos[key] = pos;
            }
            Dict<long, bool> cyc = new();
            // block b0 lies on a cycle of the flow graph
            bool in_cycle(long b0) {
                if (!cyc.Has(b0)) {
                    Set<long> seen = []; Lst<long> work = new(B[b0].succ);
                    while (on(work)) {
                        long q = work.Pop();
                        if (seen.Has(q) || !B.Has(q)) continue;
                        seen.Add(q);
                        work.Extend(B[q].succ);
                    }
                    cyc[b0] = seen.Has(b0);
                }
                return cyc[b0];
            }
            foreach (var (va, ks) in sorted(sem.fconst_reads.Items, q => q.k))
                // agent 6 (site fglob, probe a6/pr5.cpp): a float read from read-only data at two or more places, or
                // inside a loop, is a literal (the compiler hoists it into a register before a loop, folds it as a
                // memory operand) or a const global variable (read again after every call, inside the loop): the bytes
                // alone do not tell
                if (ks.Count >= 2 || any(ks, k => blk_of.Has(k) && in_cycle(blk_of[k]))) {
                    (string, Val) key = ("fglob", va);
                    sites[key] = Fmt.F("float constant at %#x read at %d places: a literal, or a global variable", va, ks.Count);
                    site_pos[key] = new(sorted(ks).Select(k => (Val)k));
                }
            _merge_rets();
            _own_sig();
            _switch_folds();
            _resolve();
            _calls();
            _returns();
            _dead_loads();
            _widths();
            if (!opt.Bool("join")) _analyze();                   // rclow needs the signature and the calls only
        }

        // ================================================================== one exit (returns=merged)
        /// <summary>returns=merged: the source had one return statement and the compiler duplicated the return tail (each
        /// path loads its value, tears the frame down and returns). Every block that ends in `ret` (tail jumps and
        /// stops aside) keeps its instructions and effects but now jumps to one synthetic exit block behind the code;
        /// only the `retn` moves there. rax and xmm0 are read at the exit, so they join there: the per-path values,
        /// constants included, become assignments of one result variable and the function has one `return r;`.
        /// The epilogue (stack release, callee-saved restores) has no effect node, so nothing else moves.</summary>
        // rcdec.py:194
        public void _merge_rets() {
            xret = null;
            if (opt["returns"] != "merged") return;
            var (fn, sem) = (this.fn, this.sem);
            Lst<Block> own = [];
            foreach (var b in fn.blocks) {
                if (b.term != "ret") continue;
                Lst<V> rs = new(sem.eff[b.idx].Where(e => e.op == "retn"));
                if (rs.Count != 1 || rs[0].retn.tail is not null || !ReferenceEquals(rs[0], sem.eff[b.idx][-1]))
                    throw new Unsupported("returns=merged: return block without one plain retn at its end");
                own.Add(b);
            }
            // one shared return block reached by two or more jumps prints a return at every jump site: it is the exit
            if (own.Count < 2 && !(on(own) && own[0].pred.Count >= 2 && sem.eff[own[0].idx] is [{ op: "retn" }])) throw new Unsupported("returns=merged: fewer than two returns");
            long n = fn.ins.Count;
            var X = new Block();
            X.idx = fn.all_blocks.Count;
            X.start = X.end = n;                                 // no instructions: the joined teardown and `ret`
            (X.succ, X.pred, X.term, X.addr) = ([], [], "ret", fn.va + fn.size);
            foreach (var b in own) {
                (b.term, b.succ) = ("jmp", [X.idx]);
                X.pred.Add(b.idx);
                sem.eff[b.idx] = sem.eff[b.idx].Cut(null, -1);
            }
            Dict<Val, V> ent = new();
            foreach (var loc in (Lst<string>)["rax", "xmm0"]) {
                V v = new("ent", null, 64, "i", new Tup(X.idx, loc), null, blk: X.idx);
                sem.entry[(X.idx, loc)] = v;
                ent[loc] = v;
            }
            V e = new("retn", null, 0, "e", new RetX { rax = ent["rax"], xmm0 = ent["xmm0"], tail = null }, n, true);
            e.blk = X.idx;
            sem.eff[X.idx] = [e];
            sem.@out[X.idx] = ent.Copy();
            sem.writers[X.idx] = new();
            fn.all_blocks.Add(X);
            fn.blocks.Add(X);
            B[X.idx] = X;
            blk_of[n] = X.idx;
            xret = X.idx;
            notes.Add(Fmt.F("returns=merged: %d return paths joined at one exit", own.Count));
        }

        // ================================================================== threaded tests (site "rethread")
        /// <summary>Tests the compiler removed on some edges (jump threading: GoptConstantFoldCompareBlk 101119f0 walks
        /// from an outgoing edge of a block through labels and unconditional jumps to the next compare and, when the
        /// block's own compare has the same operands (also swapped) and an equal or inverse condition, lets
        /// GoptRedirectConstantCompareJump 10162520 send the edge on to where that later test goes). Conditions as
        /// confirmed with compiled probes (docs/history/notes/goto_notes.md, scratch thrprobe.py):
        /// - the edge P -> T and a test block J with T among J's successors; in the source the edge entered J's test
        ///   with nothing in between (the redirected text sends it to J's compare, which then stands alone);
        /// - a fact holds at the end of P that decides J's test towards T: P's own branch condition on that edge, or
        ///   the condition of an edge above P on a chain of blocks with one predecessor each;
        /// - J's compare stands directly in front of its branch and reads values that enter J, constants, or memory
        ///   (read by the compare itself or by the load right in front of it);
        /// - a value in a register survives calls and stores (only a new definition ends it: SSA identity); a fact
        ///   held in memory dies at any store, call or other memory effect after the load / store it came from;
        /// - P lies before J in the layout and both are in the same innermost loop.
        /// One site per J: ("rethread", index of J's compare); the flip re-inserts the test on all its edges.
        /// -> [(key, description, instruction indexes, J, first index of J's test, [(P idx, T idx)])]</summary>
        // rcdec.py:246
        public Lst<((string, Val) key, string desc, Lst<Val> pos, Block J, long s, Lst<(long, long)> edges)> _thread_find() {
            var (fn, sem) = (this.fn, this.sem);
            var B = this.B;
            var pos = dict(enumerate(fn.blocks).Select(q => (q.x.idx, q.i)));
            long first = fn.blocks[0].idx;
            var (SWAP, NEG) = (_CC_SWAP, rcfn.NEG);
            Lst<string> KILL = ["jcc", "retn", "switch"];

            V @base(V v) {
                while (v.op is "rd" or "trunc" or "zext" or "sext" && on(v.a)) v = v.a[0];
                return v;
            }

            bool entry(V w, long b, Val loc) => w.op == "ent" && w.x == new Tup(b, loc);

            Tup ek(long b, Val loc, (long J, long P)? sub, long depth) {
                if (sub is not null && b == sub.Value.J) {
                    V? w = sem.@out[sub.Value.P].Get(loc);
                    if (w is not null && !entry(w, sub.Value.P, loc)) return vk(w, null, depth + 1);
                    b = sub.Value.P;
                }
                Set<long> seen = [];
                while (true) {
                    var blk = B.Get(b);
                    if (blk is null || b == first || blk.pred.Count != 1 || seen.Has(b)) return new("in", b, loc);
                    seen.Add(b);
                    long p = blk.pred[0];
                    V? w = sem.@out.Get(p)?.Get(loc);
                    if (w is not null && !entry(w, p, loc)) return vk(w, null, depth + 1);
                    b = p;
                }
            }

            // canonical key of a value; sub = (J, P): what enters J is read at the end of P
            Tup vk(V v, (long J, long P)? sub, long depth = 0) {
                v = @base(v);
                if (depth > 8) return new("v", v.id);
                if (v.op == "const") return new("k", v.x);
                if (v.op == "ent") return ek((long)v.x[0], v.x[1], sub, depth);
                if (v.op == "load") return new("ld", vk(v.a[0], sub, depth + 1), v.w);
                if (v.op is "ea" or "add" or "sub" or "and" or "or" or "xor" or "shl" or "shr" or "sar" or "mul" or "stk" or "ga" or "init") {
                    Val x = v.x.IsNone || v.x.IsInt || v.x.IsBool || v.x.IsStr ? v.x : repr(v.x);
                    return new(v.op, x, new Tup([.. v.a.Select(a => (Val)vk(a, sub, depth + 1))]));
                }
                return new("v", v.id);
            }

            void loads(V v, Lst<long> @out, long depth = 0) {
                v = @base(v);
                if (depth > 8) return;
                if (v.op == "load" && v.ins is long at) @out.Add(at);
                foreach (var a in v.a)
                    if (a is not null) loads(a, @out, depth + 1);
            }

            (V, V)? jcc_flags(Block b) {
                Lst<V> jc = new((sem.eff.Get(b.idx) ?? []).Where(e => e.op == "jcc"));
                if (b.term != "jcc" || jc.Count != 1 || b.succ[0] == b.succ[1]) return null;
                V c = jc[0].a[0];
                if (c.op != "cond" || !(c.x.As<string>() is string cc && SWAP.Has(cc)) || !on(c.a)) return null;
                V f = c.a[0];
                if (f.op != "flags" || !(f.x == "cmp" || f.x == "test") || f.a.Count < 2) return null;
                return (c, f);
            }

            // [(kind, width, key, key, cc, first instruction its memory keys depend on)] of the branch of b:
            // the plain test and, for an operand that b also stored (the last memory effect in front of the branch),
            // the same test on the stored location
            Lst<(string, long, Tup, Tup, string, long?)> test_of(Block b, (long J, long P)? sub) {
                if (jcc_flags(b) is not (V c, V f)) return [];
                V a0 = f.a[0], a1 = f.a[1];
                string kind; Lst<V?> ops;
                if (f.x == "test" && ReferenceEquals(@base(a0), @base(a1))) (kind, ops) = ("cmp", [a0, null]);
                else (kind, ops) = ((string)f.x, [a0, a1]);
                Lst<Tup> keys = new(ops.Select(a => a is not null ? vk(a, sub) : new Tup("k", 0)));
                Lst<long> ld = [];
                foreach (var a in ops)
                    if (a is not null) loads(a, ld);
                Lst<(string, long, Tup, Tup, string, long?)> @out = [(kind, f.w, keys[0], keys[1], (string)c.x, on(ld) ? min(ld) : null)];
                Lst<V> effs = new(sem.eff[b.idx].Where(e => !KILL.Contains(e.op)));
                if (on(effs) && effs[-1].op == "store" && effs[-1].a.Count == 2) {
                    V st = effs[-1];
                    foreach (var (i, a) in enumerate(ops))
                        if (a is not null && ReferenceEquals(@base(st.a[1]), @base(a))) {
                            var k2 = list(keys);
                            k2[i] = new("ld", vk(st.a[0], sub), st.w);
                            @out.Add((kind, f.w, k2[0], k2[1], (string)c.x, st.ins));
                        }
                }
                return @out;
            }

            // J's outcome under the fact (test ft has outcome o), or None
            bool? decide((string, long, Tup, Tup, string, long?) ft, bool o, (string, long, Tup, Tup, string, long?) jt) {
                if (ft.Item1 != jt.Item1 || ft.Item2 != jt.Item2) return null;
                string cc = ft.Item5;
                if ((ft.Item3, ft.Item4) != (jt.Item3, jt.Item4)) {
                    if (ft.Item1 == "cmp" && (ft.Item3, ft.Item4) == (jt.Item4, jt.Item3)) cc = SWAP[cc];
                    else return null;
                }
                if (ft.Item1 == "test" && cc is not ("e" or "ne")) return null;
                if (cc == jt.Item5) return o;
                if (NEG.Get(cc) == jt.Item5) return !o;
                return null;
            }

            bool memkey(Tup k) => k.Count > 0 && (k[0] == "ld" || k[0] == "in" && k.Count > 2 && k[2].IsTup || any(k.Cut(1), x => x.IsTup && memkey((Tup)x)));

            bool kills(long b, long? after) => any(sem.eff.Get(b) ?? [], e => !KILL.Contains(e.op) && (after is null || e.ins is not null && e.ins > after));

            // innermost natural loop of every block
            var idom = _idoms();

            bool dom(long a, long b) {
                while (true) {
                    if (a == b) return true;
                    if (!idom.TryGet(b, out long p) || p == b) return false;
                    b = p;
                }
            }
            Dict<long, long> inner = new();
            Lst<(long, long, Set<long>)> bodies = [];
            foreach (var b in fn.blocks)
                foreach (var h in b.succ)
                    if (B.Has(h) && idom.Has(b.idx) && dom(h, b.idx)) {
                        Set<long> body = [h, b.idx];
                        Lst<long> st = [b.idx];
                        while (on(st)) {
                            long q = st.Pop();
                            if (q == h) continue;
                            foreach (var p in B[q].pred)
                                if (!body.Has(p)) {
                                    body.Add(p);
                                    st.Add(p);
                                }
                        }
                        bodies.Add((body.Count, h, body));
                    }
            foreach (var (_, h, body) in sorted(bodies, t => -t.Item1))
                foreach (var q in body) inner[q] = h;                // smaller bodies come later and win
            long? inner_(long q) => inner.TryGet(q, out long h) ? h : null;
            Lst<((string, Val) key, string desc, Lst<Val> pos, Block J, long s, Lst<(long, long)> edges)> res = [];
            foreach (var J in fn.blocks) {
                if (J.idx == first || !on(J.pred)) continue;
                if (jcc_flags(J) is not (V c, V f)) continue;
                if (f.ins is not long ci || ci != J.end - 2 || ci < J.start) continue;      // the compare directly in front of its branch
                long s = ci;
                bool ok = true;
                foreach (var a in f.a.Cut(null, 2)) {
                    V v = @base(a);
                    if (v.op == "const" || v.op == "ent" && v.x[0] == J.idx) continue;
                    if (v.op == "load" && v.ins is long at && (at == ci || at == ci - 1) && at >= J.start) {
                        Lst<long> lv = [];
                        loads(v.a[0], lv);
                        if (on(lv)) {
                            ok = false;
                            break;
                        }
                        s = min(s, at);
                        continue;
                    }
                    ok = false;
                    break;
                }
                if (!ok) continue;
                Lst<(long, long)> edges = [];
                foreach (var T in sorted(set(J.succ)))
                    foreach (var P in list(B[T].pred)) {
                        var Pb = B.Get(P);
                        if (Pb is null || P == J.idx || pos.Get(P, 1 << 30) >= pos[J.idx] || Pb.succ.CountOf(T) != 1) continue;
                        if (s == J.start && Pb.succ.Contains(J.idx)) continue;                   // both edges of P would enter J
                        if (inner_(P) != inner_(J.idx)) continue;
                        var jts = test_of(J, (J.idx, P));
                        if (!on(jts)) continue;
                        var jt = jts[0];
                        bool jmem = memkey(jt.Item3) || memkey(jt.Item4);
                        Lst<(long, bool, Lst<long>)> facts = [];
                        if (Pb.term == "jcc") facts.Add((P, Pb.succ[0] == T, []));
                        long cur = P; Lst<long> below = [P]; Set<long> seen = [P];
                        foreach (var _ in range(10)) {
                            var cb = B[cur];
                            if (cb.pred.Count != 1 || seen.Has(cb.pred[0]) || cur == first) break;
                            long D = cb.pred[0];
                            seen.Add(D);
                            var Db = B[D];
                            if (Db.term == "jcc" && Db.succ[0] != Db.succ[1]) facts.Add((D, Db.succ[0] == cur, list(below)));
                            below.Add(D);
                            cur = D;
                        }
                        bool hit = false;
                        foreach (var (D, o, blw) in facts) {
                            foreach (var ft in test_of(B[D], null)) {
                                bool? r = decide(ft, o, jt);
                                if (r is null || (r.Value ? J.succ[0] : J.succ[1]) != T) continue;
                                if (jmem && (ft.Item6 is null || kills(D, ft.Item6) || any(blw, q => kills(q, null)))) continue;
                                hit = true;
                                break;
                            }
                            if (hit) break;
                        }
                        if (hit) edges.Add((P, T));
                    }
                if (on(edges)) {
                    (string, Val) key = ("rethread", ci);
                    string desc = Fmt.F("test at ins %d (block at %#x) re-inserted on the edges from %s (threaded past it)", ci, J.addr, ", ".Join(edges.Select(e => Fmt.F("%#x", B[e.Item1].addr))));
                    res.Add((key, desc, [ci, ci + 1, .. edges.Select(e => (Val)(B[e.Item1].end - 1))], J, s, edges));
                }
            }
            return res;
        }

        /// <summary>re-insert the threaded tests of the flipped sites: J's test becomes a block of its own (when J holds
        /// statements in front of it) and the edges P -> T go to that test again</summary>
        // rcdec.py:497
        public void _rethread(Lst<((string, Val) key, string desc, Lst<Val> pos, Block J, long s, Lst<(long, long)> edges)> items) {
            var fn = this.fn;
            var B = this.B;
            foreach (var (_, _, _, J, s, edges) in items) {
                var J2 = J;
                if (s > J.start) {
                    J2 = new Block();
                    J2.idx = fn.all_blocks.Count;
                    (J2.start, J2.end, J2.term) = (s, J.end, "jcc");
                    (J2.succ, J2.pred, J2.addr) = (list(J.succ), [J.idx], fn.ins[s].addr);
                    foreach (var t in J.succ) B[t].pred = new(B[t].pred.Select(q => q == J.idx ? J2.idx : q));
                    (J.end, J.term, J.succ) = (s, "fall", [J2.idx]);
                    fn.all_blocks.Add(J2);
                    fn.blocks.Insert(fn.blocks.Index(J) + 1, J2);
                    fn.first[s] = J2.idx;
                    if (fn.reach is not null) fn.reach.Add(J2.idx);
                    B[J2.idx] = J2;
                }
                foreach (var (P, T) in edges) {
                    var Pb = B[P];
                    if (Pb.succ.CountOf(T) != 1 || Pb.succ.Contains(J2.idx)) continue;
                    Pb.succ[Pb.succ.Index(T)] = J2.idx;
                    B[T].pred.Remove(P);
                    J2.pred.Add(P);
                }
                notes.Add(Fmt.F("rethread: test at %#x re-inserted on %d edges", J2.addr, edges.Count));
            }
            _idom = null;
        }

        // ================================================================== SSA resolution
        /// <summary>The bound check ahead of a jump table (`cmp x, N; ja default`) is part of the switch statement: its
        /// conditional jump is no statement of its own when nothing but the table jump follows it in the next block.</summary>
        // rcdec.py:529
        public void _switch_folds() {
            sw_fold = new();
            sw_guard = [];
            foreach (var d in fn.blocks) {
                if (d.term != "switch") continue;
                var sw = fn.switches[d.end - 1];
                if (sw.guard is null || d.pred.Count != 1) continue;
                var p = B[d.pred[0]];
                if (p.term != "jcc" || p.succ[1] != d.idx || sw.guard != p.end - 1 || p.succ[0] == d.idx) continue;
                if (sem.eff[d.idx] is not [{ op: "switch" }]) continue;
                sem.eff[p.idx] = new(sem.eff[p.idx].Where(e => e.op != "jcc"));
                sw_fold[d.idx] = p.idx;
                sw_guard.Add(p.idx);
            }
        }

        // rcdec.py:549
        public V init(Val loc) {
            V? v = _inits.Get(loc);
            if (v is null) {
                if (loc.IsTup) v = (long)loc[1] >= 0x28 ? new V("init", null, 64, "i", loc) : new V("undef", null, 64, "i", new Tup("slot", loc[1]));
                else if (loc == "fl") v = new V("undef", null, 64, "fl", "entry");
                else if (((string)loc).StartsWith("xmm")) v = new V("init", null, 128, "v", loc);
                else v = new V("init", null, 64, "i", loc);
                _inits[loc] = v;
            }
            return v;
        }

        // rcdec.py:563
        public V entry_value(long b, Val loc) {
            (long, Val) key = (b, loc);
            V? v = _ev.Get(key);
            if (v is not null) return v;
            var blk = B[b];
            if (b == fn.blocks[0].idx) v = init(loc);
            else if (blk.pred.Count == 1) v = exit_value(blk.pred[0], loc);
            else {
                string t = loc == "fl" ? "fl" : !loc.IsTup && ((string)loc).StartsWith("xmm") ? "v" : "i";
                v = new V("phi", null, t == "v" ? 128 : 64, t, new Tup(b, loc), blk: b);
                _ev[key] = v;
                phis.Add(v);
                v.a = new(blk.pred.Select(p => exit_value(p, loc)));
                return v;
            }
            _ev[key] = v;
            return v;
        }

        // rcdec.py:583
        public V exit_value(long b, Val loc) {
            var st = sem.@out[b];
            V? v = st.Get(loc);
            if (v is null || v.op == "ent" && v.x == new Tup(b, loc)) return entry_value(b, loc);
            return v;
        }

        // rcdec.py:590
        public V strip(V v) {
            while (true) {
                if (v.op == "ent") v = entry_value((long)v.x[0], v.x[1]);
                else if (v.op == "phi" && _rep.TryGet(v.id, out var r)) v = r;
                else return v;
            }
        }

        // rcdec.py:600
        public static bool same(V a, V b) {
            if (ReferenceEquals(a, b)) return true;
            if (a.op != b.op) return false;
            if (a.op == "const") return a.t == b.t && a.x == b.x && a.w == b.w;
            if (a.op is "stk" or "ga") return a.x == b.x;
            if (a.op == "undef") return true;
            if (a.op == "fconst") return a.x[0] == b.x[0] && a.w == b.w;
            return false;
        }

        /// <summary>a phi operand as the value it stands for: placeholders and replaced phis resolved, and the plain read
        /// of a value that is a constant as that constant (`mov r11d, r14d` of a register that holds 0)</summary>
        // rcdec.py:615
        public V _pleaf(V a) {
            V s = strip(a);
            if (s.op is "rd" or "trunc" or "zext" && s.t == "i" && s.a.Count == 1) {
                V q = _pleaf(s.a[0]);
                if (q.op == "const" && q.t == "i") return @const(q.x, s.w, q.ins);
            }
            return s;
        }

        /// <summary>equal as values of a location: constants of 32 and 64 bits are the same number (a 32-bit register
        /// write clears the upper half)</summary>
        // rcdec.py:625
        public bool _psame(V a, V b) {
            if (same(a, b)) return true;
            return a.op == "const" && b.op == "const" && a.t == "i" && b.t == "i" && a.x == b.x && min(a.w, b.w) >= 32;
        }

        // rcdec.py:633
        public bool _kill_trivial() {
            bool any_ = false;
            bool again = true;
            while (again) {
                bool changed = true;
                while (changed) {
                    changed = false;
                    for (long i = 0; i < phis.Count; i++) {
                        V p = phis[i];
                        if (_rep.Has(p.id)) continue;
                        Lst<V> ops = [];
                        foreach (var a in p.a) {
                            V s = _pleaf(a);
                            if (ReferenceEquals(s, p) || any(ops, o => _psame(s, o))) continue;
                            ops.Add(s);
                        }
                        Lst<V> real = new(ops.Where(o => o.op != "undef"));
                        if (ops.Count == 1) {
                            _rep[p.id] = ops[0];
                            changed = any_ = true;
                        } else if (!on(ops)) {
                            _rep[p.id] = new V("undef", null, 64, p.t, "phi");
                            changed = any_ = true;
                        } else if (!on(real)) {
                            _rep[p.id] = ops[0];
                            changed = any_ = true;
                        }
                    }
                }
                again = _kill_sccs();
                any_ = any_ || again;
            }
            return any_;
        }

        /// <summary>phis that feed only each other and have ONE value from outside are that value: a register that keeps
        /// its value around loops and joins (the compiler's zero register `xor r13d, r13d`, set again on several
        /// paths, is the constant 0 everywhere). Undefined operands (a register after a call) do not count: the
        /// compiled code reads a register only where it is defined.</summary>
        // rcdec.py:663
        public bool _kill_sccs() {
            Lst<V> live = new(phis.Where(p => !_rep.Has(p.id)));
            if (live.Count == 0) return false;
            var ops = live.ToDict(p => p.id, p => new Lst<V>(p.a.Select(_pleaf)));
            var byid = live.ToDict(p => p.id, p => p);
            Dict<long, long> index = new(), low = new(); Set<long> onstack = []; Lst<long> stack = []; Lst<Lst<long>> comps = [];
            long n = 0;
            foreach (var root in live) {
                if (index.Has(root.id)) continue;
                Lst<(long, long)> work = [(root.id, 0)];
                index[root.id] = low[root.id] = n;
                n += 1;
                stack.Add(root.id);
                onstack.Add(root.id);
                while (work.Count > 0) {
                    var (v, i) = work[-1];
                    var kids = ops[v];
                    while (i < kids.Count && !(kids[i].op == "phi" && byid.Has(kids[i].id))) i += 1;
                    if (i < kids.Count) {
                        work[-1] = (v, i + 1);
                        long w = kids[i].id;
                        if (!index.Has(w)) {
                            index[w] = low[w] = n;
                            n += 1;
                            stack.Add(w);
                            onstack.Add(w);
                            work.Add((w, 0));
                        } else if (onstack.Has(w)) low[v] = min(low[v], index[w]);
                        continue;
                    }
                    work.Pop();
                    if (work.Count > 0) {
                        long u = work[-1].Item1;
                        low[u] = min(low[u], low[v]);
                    }
                    if (low[v] == index[v]) {
                        Lst<long> comp = [];
                        while (true) {
                            long w = stack.Pop();
                            onstack.Discard(w);
                            comp.Add(w);
                            if (w == v) break;
                        }
                        comps.Add(comp);
                    }
                }
            }
            bool changed = false;
            foreach (var comp in comps) {                        // inner components come first
                if (comp.Count < 2) continue;
                var inside = set(comp);
                Lst<V> outer = [];
                foreach (var i in comp)
                    foreach (var a in byid[i].a) {
                        V o = _pleaf(a);
                        if (o.op == "phi" && inside.Has(o.id)) continue;
                        if (!any(outer, q => _psame(o, q))) outer.Add(o);
                    }
                Lst<V> real = new(outer.Where(o => o.op != "undef"));
                if (real.Count == 1 || real.Count == 0 && outer.Count > 0) {
                    V r = real.Count > 0 ? real[0] : outer[0];
                    foreach (var i in comp) _rep[i] = r;
                    changed = true;
                }
            }
            return changed;
        }

        // rcdec.py:734
        public void _resolve() {
            var sem = this.sem;
            (_ev, phis, _rep, _inits) = (new(), [], new(), new());
            _tr = new();
            _vec = new();
            tls_vars = [];                                       // addresses (in .tls) of the thread-local variables
            _tls_idx = [];                                       // instructions that load _tls_index
            foreach (var (b, loc) in list(sem.entry)) entry_value(b, loc);
            _kill_trivial();
            _renorm();
        }

        // rcdec.py:749
        public void _renorm() {
            _n = new();
            // a location value: a lazy wide read is the part
            V loc(V v) {
                v = N(v);
                return v.op == "pw" ? v.a[0] : v;
            }
            foreach (var b in fn.blocks)
                foreach (var e in sem.eff[b.idx]) {
                    N(e);
                    if (e.op == "call") e.call.argv = dict(e.call.argv.Items.Select(q => (q.k, loc(q.v))));
                    else if (e.op == "retn") {
                        e.retn.rax = loc(e.retn.rax!);
                        e.retn.xmm0 = N(e.retn.xmm0!);
                    }
                }
            for (long i = 0; i < phis.Count; i++) {
                V p = phis[i];
                if (!_rep.Has(p.id)) p.a = new(p.a.Select(loc));
            }
        }
        /// <summary>the read of a full-register value at w bits (kept as a node: the evidence of the value's width)</summary>
        // rcdec.py:767
        public V _mark(V x, long w) {
            Tup key = new(x.id, w);
            V? t = _tr.Get(key);
            if (t is null) t = _tr[key] = new V("trunc", [x], w, "i", default, x.ins);
            return t;
        }

        /// <summary>the memory cell a value was stored to before it is read back in another type: a local that lives in
        /// memory (its statement is the store). One cell per value.</summary>
        // rcdec.py:775
        public V cell(V x, V? rd) {
            Tup key = new(x.id, "cell");
            V? c = _tr.Get(key);
            if (c is null) {
                long? pos = rd is not null ? sem.slot_w.Get(rd.id) : null;
                if (pos is null) pos = x.ins is not null ? x.ins : rd is not null ? rd.ins : null;
                c = _tr[key] = new V("cell", [x], x.w, x.t, default, pos);
            }
            return c;
        }

        // ------------------------------------------------------------------ values known to be zero on a path
        /// <summary>immediate dominator of every reachable block (Cooper / Harvey / Kennedy)</summary>
        // rcdec.py:788
        public Dict<long, long> _idoms() {
            var d = _idom;
            if (d is not null) return d;
            var B = this.B;
            long entry = fn.blocks[0].idx;
            Lst<long> order = []; Set<long> seen = [entry]; Lst<(long, long)> stack = [(entry, 0)];
            while (on(stack)) {
                var (v, i) = stack[-1];
                Lst<long> succ = new(B[v].succ.Where(q => B.Has(q)));
                if (i < succ.Count) {
                    stack[-1] = (v, i + 1);
                    if (!seen.Has(succ[i])) {
                        seen.Add(succ[i]);
                        stack.Add((succ[i], 0));
                    }
                } else {
                    stack.Pop();
                    order.Add(v);
                }
            }
            var rpo = list(reversed(order));
            var num = dict(enumerate(rpo).Select(q => (q.x, q.i)));
            Dict<long, long> idom = new() { [entry] = entry };
            bool changed = true;
            while (changed) {
                changed = false;
                foreach (var v in rpo.Cut(1)) {
                    long? @new = null;
                    foreach (var q in B[v].pred) {
                        if (!idom.Has(q)) continue;
                        if (@new is not long b) {
                            @new = q;
                            continue;
                        }
                        long a = q;
                        while (a != b) {
                            while (num[a] > num[b]) a = idom[a];
                            while (num[b] > num[a]) b = idom[b];
                        }
                        @new = a;
                    }
                    if (@new is long z && !(idom.TryGet(v, out long old) && old == z)) {
                        idom[v] = z;
                        changed = true;
                    }
                }
            }
            _idom = idom;
            return idom;
        }

        // rcdec.py:835
        public static Tup _zkey(V v) => v.op == "trunc" ? new("t", v.a[0].id, v.w) : new("v", v.id, v.w);

        /// <summary>values that are zero in block bi because a conditional jump tested them: {key: bits}. The optimizer
        /// puts an assertion on the edges of every conditional branch (GdfInsertAssertions 100c0280 ->
        /// GdfInsertAssertion 100bf0f0, entered into the value table by HshEnterAssertion 100a2cf0), so in the code
        /// an `x == 0` edge dominates, x and 0 are one value and a later 0 may be read from x's register
        /// (`dec r14; jne loop; ...; mov r11d, r14d; ...; setae r11b; movsxd rcx, r11d`).</summary>
        // rcdec.py:838
        public Dict<Tup, long> _zero_facts(long bi) {
            var zf = _zf ??= new();
            var r = zf.Get(bi);
            if (r is not null) return r;
            zf[bi] = new();                                      // a query from inside this one sees no facts
            var idom = _idoms();
            Dict<Tup, long> @out = new();
            if (idom.TryGet(bi, out long d) && d != bi) @out.Update(_zero_facts(d));
            var b = B[bi];
            Lst<long> preds = new(b.pred.Where(q => idom.Has(q)));
            if (preds.Count == 1) {
                var q = B[preds[0]];
                Lst<V> jc = new(sem.eff[q.idx].Where(e => e.op == "jcc"));
                if (q.term == "jcc" && on(jc) && q.succ[0] != q.succ[1]) {
                    V c = jc[-1].a[0];
                    V fl = N(c.a[0]);
                    bool taken = bi == q.succ[0];
                    if (fl.op == "flags" && (c.x == "e" && taken || c.x == "ne" && !taken)) {
                        V? z = null;
                        if (fl.x == "res") z = fl.a[0];
                        else if (fl.x == "cmp" && fl.a.Count == 3) z = fl.a[2];
                        else if (fl.x == "cmp" && is_const(fl.a[1], 0)) z = fl.a[0];
                        else if (fl.x == "test" && ReferenceEquals(fl.a[0], fl.a[1])) z = fl.a[0];
                        if (z is not null) {
                            var k = _zkey(z);
                            @out[k] = max(@out.Get(k, 0), min(fl.w, z.w));
                        }
                    }
                }
            }
            zf[bi] = @out;
            return @out;
        }

        /// <summary>are the low w bits of the register value v zero at instruction ins (by a constant or a tested edge)</summary>
        // rcdec.py:879
        public bool _zero(V v, long w, long? ins) {
            if (ins is not long at || !blk_of.TryGet(at, out long bi)) return false;
            var facts = _zero_facts(bi);
            if (!on(facts)) return false;
            foreach (var _ in range(8)) {
                if (v.op == "const" && v.t == "i") return ((Int)v.x & Py.mask(w)) == 0;
                if (v.t != "i") return false;
                w = min(w, v.w);                                 // above its width a register value is zero
                if (facts.Get(_zkey(v), 0) >= w) return true;
                if (v.op is "trunc" or "zext" or "sext" && v.a.Count == 1) {
                    v = v.a[0];
                    continue;
                }
                return false;
            }
            return false;
        }

        // rcdec.py:901
        public V narrow(V x, long w, V? rd = null) {
            if (x.op == "pw") return narrow(x.a[0], w, rd);
            if (x.op == "part") {
                V small = x.a[0], old = x.a[1];
                if (w <= small.w) return narrow(small, w);
                if (is_const(old, 0) || _zero(old, w, x.ins)) return zext(narrow(small, small.w), w);
                // The register is read wider than the part written last. The compiler moves a byte variable that
                // lives in a register at the register's width: the spill store of a definition wider than the
                // symbol (ColSpill 101b7860: a destination operand wider than the spilled symbol gets a temporary
                // and a store of the operand's width), reloads, register copies, stack arguments. The bits above
                // the part are not part of the value: the read stays lazy ("pw") and is fine when every consumer
                // narrows it again; a consumer of the wide value is reported (F).
                Tup key = new(x.id, "pw", w);
                V? t = _tr.Get(key);
                if (t is null) t = _tr[key] = new V("pw", [x], w, "i", default, x.ins);
                return t;
            }
            if (x.t != "i") {
                if (x.t == "f" && x.w == w && !NOMINAL.Contains(x.op))
                    // a float stored to a frame slot and read back as an integer: a union / pointer-cast read of a
                    // float that lives in memory (measured: `mov [c], eax; movss xmm0, [c]` for the other direction)
                    return new V("fbits", [cell(x, rd)], w, "i", "mem", rd is not null ? rd.ins : x.ins);
                if (x.t == "f" && x.w == w) return new V("fbits", [x], w, "i", default, x.ins);
                return refuse("integer read of an xmm value", w, "i", x);
            }
            if (NOMINAL.Contains(x.op)) return _mark(x, w);
            if (x.w == w) return x;
            if (w < x.w) return trunc(x, w);
            if (x.w == 32 || x.op == "const") return zext(x, w, null, true);
            return refuse("narrow value read wider", w, "i", x);
        }

        /// <summary>the old reader gives up here.  The lifter (option join) asks for the signature and the calls only: a value nobody
        /// knows will do</summary>
        // rcdec.py:939
        public V refuse(string msg, long w, string t, V x) {
            if (opt.Bool("join")) return new V("undef", null, w, t, default, x.ins);
            throw new Unsupported(msg);
        }

        // rcdec.py:946
        public V asfloat(V x, string kind, V? rd = null) {
            long w = kind == "f32" ? 32 : 64;
            if (x.op == "fconst") return new V("fconst", null, w, "f", new Tup(Val.Of(x.x[0].As<Bytes>()!.Cut(null, fdiv(w, 8))), x.x[1]), x.ins);
            if (x.t == "i" && !NOMINAL.Contains(x.op) && x.op != "part") {
                // an integer stored to a frame slot and read back by an SSE instruction: the integer lives in memory
                // and is read through a float pointer / union member. Measured with the compiler: `int c = x << 16;
                // *(float *)&c` and `int c = 0x3f733333; *(float *)&c` give `mov [c], ..; movss xmm0, [c]`.
                if (x.w > w) x = trunc(x, w);
                if (x.w != w) return refuse("integer read as a wider float", w, "f", x);
                return new V("ibits", [cell(x, rd)], w, "f", default, rd is not null ? rd.ins : x.ins);
            }
            if (x.t == "f") {
                if (x.w == w) return x;
                return refuse("float width mismatch", w, "f", x);
            }
            if (NOMINAL.Contains(x.op)) {
                Tup key = new(x.id, kind);
                V? t = _tr.Get(key);
                if (t is null) t = _tr[key] = new V("asf", [x], w, "f", kind, x.ins);
                return t;
            }
            if (x.op == "load" && x.t == "v")
                // the low element of a 128-bit load: the same address read as a scalar
                return new V("load", [x.a[0]], w, "f", default, x.ins);
            if (x.op is "vlo" or "vss") {
                if (x.a[-1].t == "f" && x.a[-1].w == w) return x.a[-1];          // the scalar that was put into the low element
                return refuse("float width mismatch", w, "f", x);
            }
            if (x.t == "v" && x.op is "vop" or "movd" or "vset1") return vlow(x, kind);
            return refuse(Fmt.F("scalar read of a 128-bit value (%s)", x.op), w, "f", x);
        }

        /// <summary>the low element of a computed 128-bit value read as a scalar</summary>
        // rcdec.py:980
        public V vlow(V x, string kind) {
            Tup key = new(x.id, kind, "low");
            V? t = _tr.Get(key);
            if (t is null) t = _tr[key] = new V("vlow", [x], kind == "f32" ? 32 : 64, "f", kind, x.ins);
            return t;
        }

        /// <summary>the whole xmm register that holds the scalar s in its low element, as a 128-bit value: the upper
        /// elements come from the register's value before s was written (the node's `up` record)</summary>
        // rcdec.py:988
        public V vec(V s) {
            if (s.t == "v") return s;
            if (s.t != "f") return refuse("integer value in an xmm operation", 128, "v", s);
            V? r = _vec.Get(s.id);
            if (r is not null) return r;
            var up = s.up;
            string kind = s.w == 32 ? "f32" : "f64";
            if (up is null || NOMINAL.Contains(s.op)) r = new V("vss", [s], 128, "v", kind, s.ins);
            else {
                V c = vec(F(up[1].As<V>()!));
                if (up[0] == "mask") {
                    V k = new("fconst", null, 128, "v", new Tup(up[3], up[4]), s.ins);
                    r = new V("vop", [c, k], 128, "v", new Tup(up[2], Val.None, "vv", "f", "f"), s.ins);
                } else if (c.op is "vss" or "fconst" or "undef" or "vset1" && c.op != "vset1" || c.op == "undef") r = new V("vss", [s], 128, "v", kind, s.ins);    // nothing known above the low element
                else if (c.op == "vlo") r = new V("vlo", [c.a[0], s], 128, "v", kind, s.ins);
                else r = new V("vlo", [c, s], 128, "v", kind, s.ins);
            }
            _vec[s.id] = r;
            return r;
        }

        /// <summary>a resolved xmm value as the scalar in its low element</summary>
        // rcdec.py:1016
        public V scalar_of(V x, string kind) {
            long w = kind == "f32" ? 32 : 64;
            if (x.t == "f") return x;
            if (x.op == "fconst") return new V("fconst", null, w, "f", new Tup(Val.Of(x.x[0].As<Bytes>()!.Cut(null, fdiv(w, 8))), x.x[1]), x.ins);
            if (x.op is "vlo" or "vss" && x.a[-1].t == "f" && x.a[-1].w == w) return x.a[-1];
            if (x.op == "load" && x.t == "v") return new V("load", [x.a[0]], w, "f", default, x.ins);
            if (x.t == "v") return vlow(x, kind);
            return x;
        }

        // rcdec.py:1031
        public V N(V v) {
            V? r = _n.Get(v.id);
            if (r is not null) return r;
            string op = v.op;
            if (op == "ent") r = N(entry_value((long)v.x[0], v.x[1]));
            else if (op == "phi") {
                r = v;
                if (_rep.Has(v.id)) r = N(strip(v));
            } else if (op == "rd") r = narrow(N(v.a[0]), v.w, v);
            else if (op == "rdx") r = asfloat(N(v.a[0]), (string)v.x, v);
            else {
                _n[v.id] = v;
                v.a = new(v.a.Select(N));
                if (v.up is not null) v.up[1] = N(v.up[1].As<V>()!);
                r = v;
                if (op == "trunc") {
                    V x = v.a[0];
                    r = NOMINAL.Contains(x.op) || x.op is "part" or "pw" ? narrow(x, v.w) : trunc(x, v.w);
                } else if (op == "load" && v.a[0].op == "tlsarr") r = new V("tlsptr", null, 64, "i", default, v.ins);    // gs:[0x58] = TEB.ThreadLocalStoragePointer
                else if (op == "load" && v.a[0].op == "ea" && on(v.a[0].a) && v.a[0].a[0].op == "tlsptr") {
                    // ThreadLocalStoragePointer[_tls_index]: the block of this module's thread-local variables
                    if (v.w != 64 || v.a[0].x != new Tup(true, true, 8, 0)) throw new Unsupported("thread-local block access");
                    var work = v.a[0].a.Cut(1);                  // the load of _tls_index is part of the access
                    Set<long> seen = [];                         // an index kept in a register around a loop is a phi that feeds itself
                    while (on(work)) {
                        V q = work.Pop();
                        if (seen.Has(q.id)) continue;
                        seen.Add(q.id);
                        _tls_idx.Add(q.ins);
                        work.Extend(q.a);
                    }
                    r = new V("tlsblk", null, 64, "i", default, v.ins);
                } else if (op is "ea" or "add" && any(v.a, q => q.op == "tlsblk")) r = _tls_addr(v);
                else if (SLICED.Contains(op) && any(v.a, a => a.op == "pw")) r = _sliced(v);
                else if (op is "zext" or "sext" && v.a[0].op == "pw") r = narrow(v.a[0].a[0], v.w);                   // the extension of an undefined upper part
                else if (op is "zext" or "sext") {
                    V x = v.a[0];
                    if (x.op == "part") {
                        x = narrow(x, x.a[0].w);
                        v.a = [x];
                    }
                    if (x.op == "const" && x.t == "i") r = @const(op == "zext" ? (Int)x.x : sval(x), v.w, x.ins);
                    else if (x.w == v.w && !NOMINAL.Contains(x.op)) r = x;
                }
            }
            _n[v.id] = r;
            return r;
        }

        /// <summary>an operation whose low bits depend on the low bits of its operands only (cmov, and / or / xor, add /
        /// sub), with an operand that is a register read wider than the part written last: the operation on the
        /// defined low part. The bits of the result above it are as undefined as the operand's.</summary>
        // rcdec.py:1087
        public V _sliced(V v) {
            long s = min(v.a.Where(a => a.op == "pw").Select(a => a.a[0].a[0].w));
            long k0 = v.op == "select" ? 1 : 0;
            Lst<V> args = new(v.a.Cut(null, k0).Concat(v.a.Cut(k0).Select(a => narrow(a, s))));
            V small = new(v.op, args, s, "i", v.x, v.ins);
            V part = new("part", [small, new V("undef", null, 64, "i", "pw")], 64, "i", default, v.ins);
            return narrow(part, v.w);
        }

        /// <summary>block base + section offset of a thread-local variable (a constant in the game, a SECREL fixup in our
        /// object): the address of that variable, a global declared __declspec(thread)</summary>
        // rcdec.py:1098
        public V _tls_addr(V v) {
            long disp = 0; bool scaled = false;
            if (v.op == "ea") {
                var (hi, sc) = (v.x[1].Truth, (long)v.x[2]);
                disp = (long)v.x[3];
                if (hi && sc != 1) scaled = true;
            }
            Lst<V> blk = new(v.a.Where(q => q.op == "tlsblk"));
            Lst<V> rest = new(v.a.Where(q => q.op != "tlsblk"));
            if (blk.Count != 1 || scaled || any(rest, q => !is_const(q))) throw new Unsupported("thread-local address with a variable part");
            var im = fn.im;
            Lst<long> start = new(im.secs.Where(s => s.Item1.StartsWith(".tls")).Select(s => im.@base + s.Item2));
            if (!on(start)) throw new Unsupported("thread-local access without a .tls section");
            long va = start[0] + disp + sum(rest.Select(q => sval(q)));
            tls_vars.Add(va);
            return new V("ga", null, 64, "i", va, v.ins);
        }
        // ================================================================== signatures
        /// <summary>our parameters (kind, parsed type, name) and return type from the PDB skeleton</summary>
        // rcdec.py:1119
        public void _own_sig() {
            var sk = this.sk;
            own_hidden = false;
            Lst<Lst<Val>> ps = [];
            bool has_this = sk.Bool("class") && !pdbfull._static_member(sk);
            Val dv = sk.Get("dev_rva");
            Obj? proc = null;
            if (on(dv))
                try {
                    proc = devcalls.procs().Get(Fmt.F("%x", int64((string)dv, 16)));
                } catch (Exception) {
                    proc = null;
                }
            if (proc is not null && proc.Has("pkinds")) {
                has_this = !proc.Bool("static");
                own_hidden = proc.Bool("hidden");
            }
            if (has_this) ps.Add(["r", new Tup("p"), "self"]);
            if (own_hidden) ps.Add(["r", new Tup("p"), "result"]);
            foreach (var t in sk.Get("params").As<Lst<Val>>() ?? []) {
                Tup? p = rcsig.parse_type((string)t);
                ps.Add([p is not null && p[0] == "f" ? "x" : "r", p, Val.None]);
            }
            if (!sk.Has("params")) {
                // no debug record: the argument registers and stack slots the code reads before it writes them,
                // those it hands on untouched to the functions it calls or jumps to included
                var (reads, nstack, _) = live_in(va);
                foreach (var k in rcsig.kinds_from_live(reads, nstack)) ps.Add([k == "x" ? "x" : "r", new Tup("?"), Val.None]);
            } else {
                // a debug record that lists fewer parameters than the code reads (a record of another build): an
                // argument register the code reads before it writes it is a parameter all the same. Without it the
                // value counts as undefined, and every call that hands it on loses that argument and the ones behind
                var (reads, nstack, _) = live_in(va);
                Lst<string> kinds = new(rcsig.kinds_from_live(reads, nstack).Where(k => k != "s"));
                if (kinds.Count > ps.Count) {
                    notes.Add(Fmt.F("the code reads %d register parameters, the debug record lists %d", kinds.Count, ps.Count));
                    foreach (var k in kinds.Cut(ps.Count)) ps.Add([k == "x" ? "x" : "r", new Tup("?"), Val.None]);
                }
            }
            @params = ps;
            own_ret = sk.Has("return") ? rcsig.parse_type(sk.StrOr("return")!) : new Tup("?");
            if (own_hidden) own_ret = new Tup("p");
            try {
                dev = devcalls.callees(addr);
            } catch (Exception) {
                dev = new();
            }
        }

        /// <summary>is the instruction k the `mul` for the size of `new T[n]`: a cmovo behind it takes -1 when the product does not fit</summary>
        public bool newsize(long k) {
            if (k < 0 || k >= fn.ins.Count || fn.ins[(int)k].mn != "mul") return false;
            for (long j = k + 1; j < min(fn.ins.Count, k + 9) && fn.ins[(int)j].mn != "call"; j++) if (fn.ins[(int)j].mn == "cmovo") return true;
            return false;
        }

        /// <summary>parameters as `rcsig.live_in` reads them, with option fwd = 1 those that are only handed on to a variadic callee as well; fwds: did it make a difference?</summary>
        (Set<string>, long, bool) live_in(long f) {
            var none = rcsig.live_in(f); var all = rcsig.live_in(f, 0, true);
            if (!fwds && none.Item1 != all.Item1) fwds = true;
            return opt.Get("fwd") == "1" ? all : none;
        }
        public bool fwds;

        // rcdec.py:1171
        public bool is_undef(V v) {
            v = v.op != "part" ? core(v) : v;
            if (v.op == "part") return is_undef(v.a[0]);
            // the high half of the product that gives the size of `new T[n]`: only its overflow is asked (cmovo), what stands in rdx is a leftover
            if (v.op == "mulhi" && v.ins is long at && newsize(at)) return true;
            // a frame cell this function never writes: a callee filled it through the address of the object it lies in; the compiler loads nothing undefined (option slotv)
            if (v.op == "undef") return !(opt.Get("slotv") != "0" && v.x.IsTup && v.x.As<Tup>()!.Count > 1 && v.x.As<Tup>()![0].IsStr && (string)v.x.As<Tup>()![0] == "slot");
            if (v.op == "init") {
                Val loc = v.x;
                if (loc.IsTup) return false;
                if (ARG_G.Contains((string)loc)) {
                    long i = ARG_G.Index((string)loc);
                    return i >= @params.Count || @params[i][0] != "r";
                }
                if (ARG_X.Contains((string)loc)) {
                    long i = ARG_X.Index((string)loc);
                    return i >= @params.Count || @params[i][0] != "x";
                }
                return true;
            }
            return false;
        }

        static readonly bool NAMED = env("RC_NAMED") != "0";
        // rcdec.py:1190
        public Sig? callsig(V c) {
            if (c.call.target is not long tgt) return null;
            Obj? s = dev.Get(tgt);

            // the debug record lists a variadic function's `...` as a last parameter `void` (a function without
            // parameters has an empty list): the fixed parameters, and the mark
            (Obj, bool) @fixed(Obj s) {
                var ps = s.Get("params").As<Lst<Val>>() ?? [];
                if (on(ps) && ps[-1] == "void") return (new Obj(s.Items) { ["params"] = Val.Of(ps.Cut(null, -1)) }, true);
                return (s, false);
            }
            if (s is not null && s.Has("pkinds")) {
                Tup? ret = s.Bool("hidden") ? new Tup("p") : rcsig.parse_type(s.StrOr("ret")!);
                (s, bool var) = @fixed(s);
                return new Sig { args = rcsig.from_pdb(s, !s.Bool("static")), ret = ret, src = "dev", var = var, pt = devcalls.pointees(s, !s.Bool("static")) };
            }
            Obj? sk2 = pdbfull.get(Fmt.F("0x%x", tgt));
            if (sk2 is not null && sk2.Has("params")) {
                Tup? ret = rcsig.parse_type(sk2.StrOr("return")!);
                if (ret != new Tup("?")) {
                    bool has_this = sk2.Bool("class") && !pdbfull._static_member(sk2);
                    (sk2, bool var) = @fixed(sk2);
                    return new Sig { args = rcsig.from_pdb(sk2, has_this), ret = ret, src = "pdb", var = var, pt = devcalls.pointees(sk2, has_this) };
                }
            }
            if (NAMED && rcpe.called(tgt) is { } called && rcsig.named(called) is { } sn) {        // an import: the decorated name tells the parameters
                bool own = on(sn.Get("cls")) && !sn.Bool("static");
                Tup? ret = rcsig.parse_type(sn.StrOr("ret"));
                (sn, bool var) = @fixed(sn);
                return new Sig { args = rcsig.from_pdb(sn, own), ret = ret, src = "name", var = var, pt = devcalls.pointees(sn, own) };
            }
            var (reads, nstack, complete) = live_in(tgt);
            Lst<(string, Tup)> kinds = new(rcsig.kinds_from_live(reads, nstack).Select(k => (k, new Tup("?"))));
            if (variadic().Has(tgt)) {
                long n = variadic()[tgt];
                return new Sig { args = (kinds + (Lst<(string, Tup)>)[("?", new Tup("?"))] * n).Cut(null, n), ret = new Tup("?"), src = "va", var = true };
            }
            return new Sig { args = kinds, ret = new Tup("?"), src = complete ? "live" : "live-" };
        }

        // rcdec.py:1225
        public void _calls() {
            calls = [];
            foreach (var b in fn.blocks)
                foreach (var e in sem.eff[b.idx])
                    if (e.op == "call") {
                        _call_args(e);
                        calls.Add(e);
                    }
        }

        // rcdec.py:1233
        public void _call_args(V c) {
            var sig = callsig(c);
            var (argv, wr, rsp) = (c.call.argv, c.call.wr, c.call.rsp);
            if (opt.Get("signs") != "0" && wr.TryGet("rdx", out long sg) && fn.ins[(int)sg].mn is "cdq" or "cqo") {
                wr = wr.Copy();                              // the sign in edx belongs to an absolute value (CgiAbs 101ad480) or a division (LoDivOrRemByPow2 1014d5f0): `x >> 31` as an argument is `sar`
                wr.Pop("rdx");
            }
            Lst<Lst<Val>> args = [];

            // a tail jump hands on stack arguments only inside the caller's own parameter area (LoCheckCallRetToJmp 1016cfe0, 20.45 step 2: an area larger than the caller's own
            // parameter slots makes no jump); the callee's parameters beyond it are ones it does not read (MscParamIsDead 1016d9d0), whatever the caller's source gave them
            V? slot(long i) => c.call.tail ? (i < @params.Count ? argv.Get(new Tup("t", i)) : null) : rsp is not null ? argv.Get(new Tup("s", rsp + 0x20 + 8 * (i - 4))) : null;

            (V?, string) pick(long i, string kind) {
                if (i >= 4) return (slot(i), "r");
                V g = argv[ARG_G[i]], x = argv[ARG_X[i]];
                if (kind == "?" && i == 0 && opt.Get("xleft") != "0" && sig is null && _vcall_this(c)) {
                    xlefts += wr.Has(ARG_X[0]) && !wr.Has(ARG_G[0]) ? 1 : 0;
                    kind = "r";                                  // the object the function was looked up in
                }
                if (kind is "?" or "s") {
                    var (fg, fx) = (wr.Has(ARG_G[i]), wr.Has(ARG_X[i]));
                    if (fx != fg) kind = fx ? "x" : "r";
                    else kind = is_undef(g) && !is_undef(x) ? "x" : "r";
                }
                return (kind == "r" ? g : x, kind);
            }

            // a float in xmm<i> that something else in front of the call reads: it may lie there by chance
            bool left(long i) {
                bool r = wr.TryGet(ARG_X[i], out long w) && !wr.Has(ARG_G[i]) && any(range(w + 1, (long)c.ins!), k => _mentions(fn.ins[k], ARG_X[i]));
                xlefts += r ? 1 : 0;
                return r && opt.Get("xleft") == "1";
            }

            long n_sig = 0;
            if (sig is not null) {
                foreach (var (i, (kind0, pt)) in enumerate(sig.args)) {
                    var (raw, kind) = pick(i, kind0);
                    if (raw is null || is_undef(raw)) {
                        notes.Add(Fmt.F("call %x: argument %d of the signature (%s) is not set", c.call.target ?? 0, i, sig.src));
                        break;
                    }
                    args.Add([raw, kind, pt]);
                }
                n_sig = args.Count;
                if (on(sig.var) && n_sig == sig.args.Count)
                    // variadic callee: the arguments after the fixed ones are the argument registers and outgoing
                    // stack slots written for this call (in this block, after the previous call)
                    foreach (var i in range(n_sig, 16)) {
                        V? raw; string kind;
                        if (i < 4) {
                            if (!(wr.Has(ARG_G[i]) || wr.Has(ARG_X[i]) || carried(c, ARG_G[i]))) break;
                            (raw, kind) = pick(i, "?");
                        } else (raw, kind) = _slot_for_call(c, i) ? (slot(i), "r") : (null, "r");
                        if (raw is null || is_undef(raw)) break;
                        args.Add([raw, kind, new Tup("?")]);
                    }
            }
            if (sig is null || sig.src == "live-" || sig.src == "live" && n_sig == sig.args.Count) {
                // caller side: registers written for this call since the last call of the block
                long last = args.Count - 1;
                foreach (var i in range(args.Count, _fnptr_limit(c)))
                    if (wr.Has(ARG_G[i]) || wr.Has(ARG_X[i]) && !left(i)) last = i;
                // nothing tells the prototype: a register that is read before the call as well can hold a value of the function alone (a variable whose first register NColDeterminePhysregAvail 10069570 found taken
                // by a load that was folded later; probes with one and with three arguments give the same bytes).  Those stay open for rclow.arity (option xkeep)
                if (opt.Get("xkeep") != "0" && (sig is null ? opt.Get("xkeep") == "2" : sig.src == "live-")) {
                    long keep = args.Count - 1;
                    foreach (var i in range(args.Count, last + 1))
                        if (!wr.TryGet(ARG_G[i], out long w) || wr.Has(ARG_X[i]) || !any(range(w + 1, (long)c.ins!), k => _mentions(fn.ins[k], ARG_G[i]) && !_arg_copy(fn.ins[k], ARG_G[i]) && !_const_lea(fn.ins[w], fn.ins[k], ARG_G[i]))) keep = i;
                    last = keep;
                }
                if (sig is null && last < 0 && on(c.a)) last = !is_undef(argv[ARG_G[0]]) && (_vcall_this(c) || _pair(c)) ? 0 : -1;
                if (sig is not null && sig.src == "live") {
                    // a complete callee scan gives the registers the callee reads. A register this function loads for
                    // the call and nothing else reads before the call is an argument all the same: the compiler
                    // writes no dead code, the callee just ignores that parameter (an unused `this`)
                    long keep = args.Count - 1;
                    // a register the callee leaves alone that the code behind the call reads was loaded to be kept across it, not for the callee (LoAddCallScratchRegs 100be5f0, 13.53;
                    // review 13 probe kl.cpp k6: `mov rdx, rcx; call rec; add eax, [rdx+4]`)
                    var KC = c.call.target is long kt ? rcfn.kept(fn.ins, (long)c.ins!, kt) : null;
                    foreach (var i in range(args.Count, last + 1))
                        foreach (var reg in (Lst<string>)[ARG_G[i], ARG_X[i]])
                            if (wr.TryGet(reg, out long w) && !(KC is not null && KC.Contains(reg) && rcfn.carries(fn.ins, (long)c.ins!, [reg])) && !any(range(w + 1, (long)c.ins!), k => _mentions(fn.ins[k], reg) && (!_arg_copy(fn.ins[k], reg) || inplace(fn.ins[w], reg)))) keep = i;
                    last = keep;
                }
                foreach (var i in range(args.Count, last + 1)) {
                    var (raw, kind) = pick(i, "?");
                    if (raw is null || is_undef(raw)) break;
                    args.Add([raw, kind, new Tup("?")]);
                }
                if (args.Count >= 4 && (sig is null || sig.src != "live")) {
                    long i = args.Count;
                    while (true) {
                        V? raw = slot(i);
                        if (raw is null || is_undef(raw) || c.call.tail && raw.op == "ent") break;       // a tail jump with no signature: only the slots written for it
                        args.Add([raw, "r", new Tup("?")]);
                        i += 1;
                    }
                }
            }
            // `shl rdx,5; mov rcx,rdx`: a two-address operation on a variable that ends here is worked out in the variable's own register (NColSubsumption joins the operand and the result) and then copied into the
            // argument register.  So the value has a reason to stand in rdx, and the copy is its reader: it says nothing about a second argument (option inpa)
            bool inplace(Ins x, string reg) => opt.Get("inpa") != "0" && x.mn is "shl" or "sal" or "shr" or "sar" or "add" or "sub" or "and" or "or" or "xor" or "imul" or "inc" or "dec" or "neg" or "not"
                && x.ops.Count > 0 && x.ops[0].k == "r" && x.ops[0].reg == reg && !(x.mn == "xor" && x.ops[1].k == "r" && x.ops[1].reg == reg) && !(x.mn == "imul" && x.ops.Count == 3);
            c.call.args = args;
            c.call.sig = sig;
            c.call.nsig = n_sig;
            // a stack argument is stored with the parameter's own width (probe 2026-12-22, agent 4: byte / word /
            // dword / qword stores for unsigned char / short / int / __int64 parameters, also for constants)
            Dict<long, long> sw = new();
            foreach (var i in range(4, args.Count))
                if (rsp is not null && wr.TryGet(new Tup("s", rsp + (c.call.tail ? 0x28 : 0x20) + 8 * (i - 4)), out long k) && on(fn.ins[k].ops) && fn.ins[k].ops[0].k == "m") sw[i] = fn.ins[k].ops[0].w;
            c.call.sw = sw;
        }

        /// <summary>`f(buf, n, fmt, c ? a : b)` with `...`: the last argument is made in the blocks in front of the call.  On every way to the call the register is written by a move after the last call, and nothing reads it on the way: the compiler leaves no value that
        /// nobody reads (LgoDeadCode 1007bb90, GdfRemoveDeadStores 1009ea20), so the call does.  RC_CARRIED=0 off</summary>
        bool carried(V c, string reg) {
            if (env("RC_CARRIED") == "0") return false; long at_ = (long)c.ins!; var by = fn.blocks.ToDict(b => b.idx, b => b); var b0 = next(fn.blocks.Where(b => b.start <= at_ && at_ < b.end)); Lst<(long, long)> work = [(b0.idx, at_ - 1)]; Set<long> met = new(); bool any = false;
            while (work.Count > 0) {
                var (i, k) = work.Pop(); var b = by[i]; bool made = false;
                for (; k >= b.start; k--) {
                    var x = fn.ins[k]; if (x.mn == "call") return false; if (!_mentions(x, reg)) continue;
                    if (x.mn is "xor" && x.ops[0].k == "r" && x.ops[1].k == "r" && x.ops[0].reg == reg && x.ops[1].reg == reg) { made = any = true; break; }
                    if (x.mn is "mov" or "lea" && x.ops[0].k == "r" && x.ops[0].reg == reg && !(x.ops[1].k == "r" ? x.ops[1].reg == reg : x.ops[1].k == "m" && (x.ops[1].@base == reg || x.ops[1].index == reg))) { made = any = true; break; }
                    return false;
                }
                if (made) continue; if (b.pred.Count == 0) return false; foreach (long p in b.pred) if (!met.Has(p)) { met.Add(p); if (!by.Has(p)) return false; work.Add((p, by[p].end - 1)); }
            }
            return any;
        }

        /// <summary>`if (p->f) p->f(p->x)`: a function pointer and the value it is called with lie side by side in memory, x in front of f.
        /// x was loaded (or stored) in front of the test of f, so the block of the call does not write the register again</summary>
        // rcdec.py:1331
        public bool _pair(V c) {
            var ins = fn.ins;
            long at_ = (long)c.ins!;
            var o = ins[at_].ops[0];
            if (env("RCOBJ_pair") == "0" || o.k != "r" || o.reg is "rcx" or "rsp") return false;
            var at = fn.blocks.ToDict(b => b.idx, b => b);
            var b = next(fn.blocks.Where(b => b.start <= at_ && at_ < b.end));
            var K = list(range(at_ - 1, b.start - 1, -1));
            foreach (var _i in range(2)) {
                if (b.pred.Count != 1 || !at.Has(b.pred[0])) break;
                b = at[b.pred[0]];
                K.Extend(range(b.end - 1, b.start - 1, -1));
            }

            // [(base, displacement, instruction)]: where the value of reg lies in memory
            Lst<(string, long, long)> cells(string? reg) {
                Lst<(string, long, long)> @out = [];
                foreach (var k in K) {
                    var x = ins[k];
                    if (x.mn == "call") break;
                    if (x.mn == "mov" && x.ops.Count == 2) {
                        var (a, z) = (x.ops[0], x.ops[1]);
                        if (a.k == "m" && z.k == "r" && z.reg == reg && z.w == 64 && on(a.@base) && !on(a.index)) @out.Add((a.@base!, a.disp, k));
                        if (a.k == "r" && a.reg == reg) {
                            if (a.w == 64 && z.k == "m" && on(z.@base) && !on(z.index)) @out.Add((z.@base!, z.disp, k));
                            break;
                        }
                    } else if (on(x.ops) && x.ops[0].k == "r" && x.ops[0].reg == reg && x.mn is not ("cmp" or "test" or "push")) break;
                }
                return @out;
            }
            var F = cells(o.reg);
            foreach (var (q, d, i) in cells("rcx"))
                foreach (var (r, e, j) in F)
                    if (q == r && e == d + 8 && !any(range(min(i, j), max(i, j)), k => on(ins[k].ops) && ins[k].ops[0].k == "r" && ins[k].ops[0].reg == q && ins[k].mn is not ("cmp" or "test" or "push")))
                        return true;
            return false;
        }

        /// <summary>the outgoing stack argument slot i is written in the call's block after the previous call</summary>
        // rcdec.py:1375
        public bool _slot_for_call(V c, long i) {
            long? rsp = c.call.rsp;
            if (rsp is null) return false;
            return c.call.wr.TryGet(new Tup("s", rsp + 0x20 + 8 * (i - 4)), out long k) && k < c.ins && !any(range(k + 1, (long)c.ins!), j => fn.ins[j].mn == "call");
        }

        /// <summary>`mov &lt;argument register>, reg`: a constant two arguments of one call carry is loaded once and copied
        /// (`mov r9d, 1` / `mov r8d, r9d`); that copy is no other use of reg</summary>
        // rcdec.py:1384
        public static bool _arg_copy(Ins x, string reg) =>
            x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == "r" && x.ops[1].k == "r" && x.ops[1].reg == reg && ARG_G.Contains(x.ops[0].reg!) && x.ops[0].reg != reg;

        /// <summary>`mov edx, 10h; lea ecx, [rdx+30h]`: a second constant made from the first one, no reader of a variable (the text has two constants)</summary>
        public static bool _const_lea(Ins d, Ins x, string reg) =>
            d.ops.Count == 2 && (d.mn == "mov" && d.ops[1].k == "i" || d.mn == "xor" && d.ops[0].k == "r" && d.ops[1].k == "r" && d.ops[0].reg == d.ops[1].reg) && x.mn == "lea" && x.ops.Count == 2 && x.ops[1].k == "m" && x.ops[1].@base == reg && x.ops[1].index is null or "";

        /// <summary>an indirect call through an argument register (`call [rdx+18h]`, `call r8`): that register holds the
        /// function pointer or the table it is read from, so it and the argument registers after it carry no
        /// argument (the compiler takes a scratch register that the call's arguments leave free)</summary>
        // rcdec.py:1390
        public long _fnptr_limit(V c) {
            var o = fn.ins[(long)c.ins!].ops[0];
            string? reg = o.k == "m" ? o.@base : o.k == "r" ? o.reg : null;
            return reg is not null && ARG_G.Contains(reg) ? ARG_G.Index(reg) : 4;
        }

        /// <summary>A `mov reg, [mem]` whose value nothing uses and whose register is overwritten before any call could
        /// take it: the compiler removes dead loads, so the read itself is the statement: a volatile read.</summary>
        // rcdec.py:1398
        public void _dead_loads() {
            var live = _live();
            Lst<string> vol = ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11"];
            foreach (var (v, reg, k, b) in sem.movloads) {
                V node = N(v);
                if (node.op != "load" || live.Has(node.id) || node.t != "i" || _tls_idx.Has(k) || fn.sw_ins.Has(k)) continue;
                if (any(live.Values, u => u.op == "load" && u.ins == k)) continue;
                if (!_reg_dies(reg, k + 1, b, [], vol)) {
                    notes.Add(Fmt.F("dead load at ins %d: its register reaches a call or the return", k));
                    continue;
                }
                V e = new("vread", [node], node.w, "i", default, k, true);
                e.blk = b;
                var effs = sem.eff[b];
                long i = 0;
                while (i < effs.Count && (effs[i].ins is null || effs[i].ins <= k)) i += 1;
                effs.Insert(i, e);
                notes.Add(Fmt.F("dead load at ins %d: volatile read", k));
            }
        }

        /// <summary>True when on every path from instruction k of block b the register is written again before a call
        /// could take it as an argument or the function returns it</summary>
        // rcdec.py:1421
        public bool _reg_dies(string reg, long k, long b, Set<(long, long)> seen, Lst<string> vol) {
            if (seen.Has((b, k))) return true;
            seen.Add((b, k));
            var blk = B[b];
            var ins = fn.ins;
            foreach (var j in range(k, blk.end)) {
                var x = ins[j];
                string mn = x.mn.Words()[-1];
                if (mn == "call" || mn == "jmp" && j == blk.end - 1 && blk.term is not ("jmp" or "switch")) {
                    if (ARG_G.Contains(reg)) return false;
                    if (vol.Contains(reg)) return true;
                    continue;
                }
                if (mn == "ret") return reg != "rax" && vol.Contains(reg);
                if (_mentions(x, reg)) return true;
            }
            if (!on(blk.succ)) return vol.Contains(reg);
            return all(blk.succ.Where(s2 => B.Has(s2)), s2 => _reg_dies(reg, B[s2].start, s2, seen, vol));
        }

        /// <summary>True when the called address is loaded through the object in rcx (a virtual call's `this`)</summary>
        // rcdec.py:1446
        public bool _vcall_this(V c) {
            V f = core(c.a[0]);
            V @this = core(c.call.argv[ARG_G[0]]);
            long seen = 0;
            while (f.op is "load" or "ea" && seen < 6) {
                f = core(f.a[0]);
                seen += 1;
                if (ReferenceEquals(f, @this)) return true;
            }
            return false;
        }

        /// <summary>the value each return leaves in rax / xmm0</summary>
        // rcdec.py:1458
        public void _returns() {
            Tup? rt = own_ret;
            Lst<V> rets = [];
            foreach (var b in fn.blocks)
                foreach (var e in sem.eff[b.idx])
                    if (e.op == "retn") rets.Add(e);
            this.rets = rets;
            if (rt == new Tup("?")) {
                // a class by value in a register, an enum, or no PDB type: decide from what reaches rax
                Lst<V> defined = new(rets.Where(e => !is_undef(e.retn.rax!) && !_garbage_ret(e)));
                if (!sk.Has("return") && any(rets, e => _entry_rax(e.retn.rax!, [])))
                    // a way to a return on which rax is still what it was at entry: nothing is returned
                    rt = null;
                else if (on(defined) && defined.Count == rets.Count) {
                    rt = new Tup("i", 0, Val.None);
                    // agent 5 (census 0x140981fd0): without a debug record a value left in rax that later
                    // instructions read (a stored value) may as well be no return value at all: site "retvoid"
                    Lst<V> own = new(rets.Where(e => e.retn.tail is null));
                    if (!sk.Has("return") && on(own) && !_rax_transfer(rets) && !any(rets, e => e.retn.tail is not null)) {
                        (string, Val) key = ("retvoid", max(own.Select(e => (long)e.ins!)));
                        sites[key] = "value left in rax at the returns: returned, or void";
                        if (flip.Has(key)) rt = null;
                    }
                } else if (!on(defined)) rt = sk.Has("return") && sk.Get("return") == "void" ? null : on(defined) ? new Tup("i", 0, Val.None) : null;
                else rt = new Tup("i", 0, Val.None);
            }
            // without a debug record rax only held a value the code read itself (a loop counter compared before the `ret`), while xmm0 is unread behind its last write and read by nothing but its own next
            // value: the one variable GdfModifyLoopBottomLiveOut 1009cd10 would have taken out unless it is the result (`_xmm0_selfonly`; probes runs/low/claude/leafold/ur.cpp u4, dp.cpp; review 8 vf.cpp w7, review 10 vf4.cpp x9)
            if (rt == new Tup("i", 0, Val.None) && !sk.Has("return") && own_ret == new Tup("?") && !_rax_transfer(rets) && _xmm0_transfer(rets, true) != 0 && _xmm0_selfonly()) rt = null;
            if (rt is null && _rax_transfer(rets)) {
                // R transfer: the compiler emits no dead code, so a write of rax that nothing reads before the `ret`
                // is the return value, whatever the PDB prototype says (constructors that return `this`)
                rt = new Tup("i", 0, Val.None);
                notes.Add("return value from the rax transfer (the PDB says void)");
            }
            if (rt is null && !sk.Has("return") && own_ret == new Tup("?")) {
                // agent 5 (census 0x140ca6740): the same for xmm0 without a debug record: a write of xmm0 that nothing
                // reads before every `ret` is a float / double return value (width from the writing instruction)
                long fw = _xmm0_transfer(rets);
                if (opt.Bool("join") && _vector_ret(rets)) rt = new Tup("v", 128);
                else if (fw != 0) {
                    // canonical when no path returns a bare constant (a 0.0 that is also stored to a local may be the
                    // local's value, which this reading cannot print): else site "retfloat"
                    bool has_const(V v, Set<long> seen) {
                        v = core(v);
                        while (v.op is "vlow" or "asf" or "rd" or "rdx" or "ent" && on(v.a)) v = core(v.a[0]);
                        if (v.op is "fconst" or "const") return true;
                        if (v.op == "phi" && !seen.Has(v.id)) {
                            seen.Add(v.id);
                            return any(v.a, o => has_const(o, seen));
                        }
                        return false;
                    }
                    bool cst = any(rets.Where(e => e.retn.tail is null), e => has_const(e.retn.xmm0!, []));
                    (string, Val) key = ("retfloat", max(rets.Select(e => (long)e.ins!)));
                    if (cst) sites[key] = "xmm0 written before every ret: a float return value, or void";
                    bool strictx = cst && _xmm0_transfer(rets, true) != 0 && _xmm0_selfonly();       // nothing reads or stores it behind its last write: the result unless the search flips it
                    if (strictx ? !flip.Has(key) : flip.Has(key) == cst) {
                        rt = new Tup("f", fw);
                        notes.Add("float return value from the xmm0 transfer (no debug record)");
                    }
                }
            }
            if (rt == new Tup("i", 0, Val.None)) {
                long hw = _ret_width_hint(rets);
                if (hw != 0) rt = new Tup("i", hw, Val.None);
            }
            if (Environment.GetEnvironmentVariable("RC_WHY") == "ret") Console.Error.WriteLine($"ret own {own_ret} rt {rt} rets {rets.Count} xmm0 {_xmm0_transfer(rets)} raxtr {_rax_transfer(rets)} entryrax {any(rets, e => _entry_rax(e.retn.rax!, []))}");
            ret_ty = rt;
            ret_zeroed = rt == new Tup("i", 8, Val.None) && ret_zeroed;
            foreach (var e in rets) {
                if (rt is null) e.retn.val = null;
                else if (rt[0] == "f") e.retn.val = e.retn.xmm0;
                else e.retn.val = e.retn.rax;
            }
        }

        /// <summary>Width of the return type from the instructions that leave the value in rax; 0 without evidence.
        /// Measured with the real compiler (checkpoint 13m): a byte variable is copied with `movzx r32, r8`, so a
        /// `movzx eax, r8` whose source register already held a zero-extended byte converts nothing: the function
        /// returns a byte. A write of al alone means the same (a wider type defines all of eax). A 32-bit value that
        /// is no constant, left in eax without an extension, means a 32-bit type (a wider signed type takes `movsxd`
        /// or `cdqe`); a call result or parameter that only passes through says nothing.</summary>
        // rcdec.py:1534
        public long _ret_width_hint(Lst<V> rets) {
            Lst<string> kinds = [];
            foreach (var e in rets)
                if (e.retn.tail is null) _ret_kinds(e.retn.rax!, [], kinds);
            var ks = set(kinds);
            ret_zeroed = ks.Has("p0") && !on(ks & (Set<string>)["p8", "p", "d64", "d32"]);
            ks = set(ks.Select(x => x == "p0" ? "p8" : x));
            if (ks.Has("d64")) return 0;
            if ((ks.Has("z8") || ks.Has("p8")) && !on(ks & (Set<string>)["d32", "c"])) return 8;
            if (ks.Has("d32") && !ks.Has("p8") && !ks.Has("z8")) return 32;
            return 0;
        }

        // rcdec.py:1556
        public void _ret_kinds(V v, Set<long> seen, Lst<string> @out) {
            if (seen.Has(v.id)) return;
            seen.Add(v.id);
            var ins = fn.ins;
            if (v.op == "part") {
                V? up = v.a.Count > 1 && v.a[1] is not null ? core(v.a[1]) : null;
                @out.Add(v.a[0].w != 8 ? "p" : up is not null && up.op == "const" && up.x == 0 ? "p0" : "p8");
            } else if (v.op == "phi")
                foreach (var a in v.a) _ret_kinds(a, seen, @out);
            else if (v.op == "ret" && v.x == "rax" && _ret8_call(v))
                // agent 6 (form retbyte, probe a6/pr6.cpp): a call result read as al and returned untouched: the callee
                // returns a byte, and so does this function (an int return of that value needs `xor eax, eax` where the
                // path knows it is 0, a byte return reuses al)
                @out.Add("p8");
            else if (NOMINAL.Contains(v.op) || v.op == "undef") {
                bool wide = false;
                foreach (var (sv, cw, k) in sem.copies)
                    if (cw == 64 && ins[k].ops[0].reg == "rax" && ReferenceEquals(strip(sv), v)) wide = true;
                @out.Add(wide ? "d64" : "n");
            } else if (v.op == "const") @out.Add(v.w == 64 && shr((Int)v.x, 32) != 0 ? "d64" : "c");
            else if (v.t != "i") @out.Add("d64");
            else if (v.op == "zext" && v.a[0].w == 8 && v.w == 32) {
                V? src = v.ins is long at ? sem.zxsrc.Get(at) : null;
                @out.Add(src is not null && ins[(long)v.ins!].mn == "movzx" && _clean8(src, []) ? "z8" : "a");
            } else if (v.op == "trunc" && v.w == 32 && NOMINAL.Contains(v.a[0].op)) @out.Add("d32");
            else if (v.w == 32) @out.Add("d32");
            else if (v.w == 64) @out.Add("d64");
            else @out.Add("a");
        }

        /// <summary>the call that made v (rax) is followed, in its block, by a read of al before any other read or write of
        /// rax / eax / ax</summary>
        // rcdec.py:1594
        public bool _ret8_call(V v) {
            var ins = fn.ins;
            if (v.ins is not long k || !blk_of.Has(k)) return false;
            long end = B[blk_of[k]].end;
            foreach (var j in range(k + 1, end)) {
                var x = ins[j];
                if (x.mn is "call" or "cdq" or "cqo" or "cdqe" or "cwde" or "mul" or "div" or "idiv") return false;
                if (any(x.ops, o => o.k == "m" && (o.@base == "rax" || o.index == "rax"))) return false;
                Lst<Op> rr = new(x.ops.Where(o => o.k == "r" && o.reg == "rax"));
                if (on(rr)) return x.mn is "test" or "cmp" && ReferenceEquals(rr[0], x.ops[0]) && all(rr, o => o.w == 8 && !o.hi);
            }
            return false;
        }

        /// <summary>the register value is a byte extended with zeros (a byte variable widened where it was defined)</summary>
        // rcdec.py:1613
        public bool _clean8(V v, Set<long> seen) {
            v = strip(v);
            if (seen.Has(v.id)) return true;
            seen.Add(v.id);
            if (v.op == "zext") return v.a[0].w <= 8;
            if (v.op == "const" && v.t == "i") return (Int)v.x < 256;
            if (v.op == "phi") return on(v.a) && all(v.a, a => _clean8(a, seen));
            return false;
        }

        /// <summary>the value can be what rax held when the function was entered (directly or through a join)</summary>
        // rcdec.py:1627
        public bool _entry_rax(V v, Set<long> seen) {
            v = v.op != "part" ? core(v) : v;
            if (v.op == "part") return _entry_rax(v.a[0], seen);
            if (v.op == "init") return v.x == "rax";
            if (v.op == "stk" && v.x == 0) return true;          // `mov rax, rsp` of the prologue
            if (v.op == "phi") {
                if (seen.Has(v.id)) return false;
                seen.Add(v.id);
                return any(v.a, a => _entry_rax(a, seen));
            }
            return false;
        }

        // rcdec.py:1643
        public bool _garbage_ret(V e) {
            V v = e.retn.rax!.op != "part" ? core(e.retn.rax) : e.retn.rax;
            return v.op == "init";
        }
        /// <summary>True when every `ret` (tail jumps aside) is reached with rax written by a non-call instruction that no
        /// later instruction reads, or with the result of a call still in rax, and at least one is such a write</summary>
        // rcdec.py:1650
        public bool _rax_transfer(Lst<V> rets) {
            Lst<V> own = new(rets.Where(e => e.retn.tail is null));
            if (!on(own)) return false;
            long hit = 0;
            foreach (var e in own) {
                if (_rax_written(blk_of[(long)e.ins!], []) is not long r) return false;
                hit += r;
            }
            return hit > 0;
        }

        /// <summary>32 / 64 when every own `ret` is reached with xmm0 written by a non-call instruction after the block's
        /// last call and not read again (the same width everywhere), else 0</summary>
        // rcdec.py:1664
        public long _xmm0_transfer(Lst<V> rets, bool strict = false) {
            Lst<V> own = new(rets.Where(e => e.retn.tail is null));
            if (!on(own)) return 0;
            Set<long> ws = [];
            foreach (var e in own) {
                long b = blk_of[(long)e.ins!];
                Set<long> seen = [];
                Lst<long> todo = [b];
                while (on(todo)) {
                    long bi = todo.Pop();
                    if (seen.Has(bi)) continue;
                    seen.Add(bi);
                    var blk = B[bi];
                    long? w = sem.writers[bi].TryGet("xmm0", out long w_) ? w_ : null;
                    Lst<long> calls = new(sem.eff[bi].Where(c => c.op == "call").Select(c => (long)c.ins!));
                    if (w is long at && (!on(calls) || at > max(calls))) {
                        // later reads of xmm0 may only be stores of it (`xorps xmm0, xmm0; movss [r], xmm0`: one 0.0
                        // for a local and the return)
                        if (any(range(at + 1, blk.end), k => _mentions(fn.ins[k], "xmm0") && (strict || !(fn.ins[k].mn is "movss" or "movsd" or "movaps" or "movups" && fn.ins[k].ops[0].k == "m")))) return 0;
                        string mn = fn.ins[at].mn;
                        if (!mn.StartsWith("movs", "cvt", "adds", "subs", "muls", "divs", "sqrts", "mins", "maxs", "xorps", "movaps")) return 0;
                        ws.Add(mn.EndsWith("sd") || mn is "cvtss2sd" or "cvtsi2sd" ? 64 : 32);
                        continue;
                    }
                    if (on(calls) || w is not null || bi == fn.blocks[0].idx || !on(blk.pred)) return 0;
                    if (any(range(blk.start, blk.end), k => _mentions(fn.ins[k], "xmm0"))) return 0;
                    todo.Extend(blk.pred);
                }
            }
            return ws.Count == 1 ? ws.Pop() : 0;
        }

        /// <summary>is xmm0 read by nothing but its own next value (every instruction that reads it writes it, no store, compare, copy elsewhere or call)?  GdfModifyLoopBottomLiveOut 1009cd10 (ch07 07.76)
        /// takes out a user variable that a loop only uses to compute its own next value, unless it is live behind an exit of the loop; two variables that feed each other stay.  So such a value in xmm0
        /// at the `ret` is the result (probe runs/low/claude/leafold/dp.cpp d1, d2: the sum leaves no instruction; d3 returns it).  A loop that compares xmm0 (review 10, runs/low/review10/vf4.cpp x9),
        /// a store of it (review 8, vf.cpp w7) or a copy into another register says nothing</summary>
        public bool _xmm0_selfonly() {
            if (fn.ins.Any(x => x.mn == "call")) return false;
            // the routine acts on a regular loop only (loop +0x4c bit 0 clear: one entry, LgFindLoops) and on a value computed from itself: an accumulation must be there, and no loop with a second entry
            // (review 11, finding 4: runs/low/review11/xg.cpp g1, g2 with a goto into the loop keep the dead float; a volatile load never read, xm.cpp x1, x2, is no accumulation)
            bool acc = fn.ins.Any(x => x.ops.Count >= 2 && x.ops[0].k == "r" && x.ops[0].reg == "xmm0" && !(x.mn.StartsWith("comis") || x.mn.StartsWith("ucomis") || x.mn.StartsWith("ptest"))
                && x.mn is not ("movss" or "movsd" or "movaps" or "movups" or "movapd" or "movupd" or "movd" or "movq" or "cvtsi2ss" or "cvtsi2sd" or "cvtss2sd" or "cvtsd2ss" or "sqrtss" or "sqrtsd" or "xorps" or "xorpd" or "pxor"));
            if (!acc || !_reducible()) return false;
            foreach (var x in fn.ins) {
                if (x.ops.Count == 0) continue;
                var o0 = x.ops[0]; bool dst0 = o0.k == "r" && o0.reg == "xmm0";
                bool noWrite = x.mn.StartsWith("comis") || x.mn.StartsWith("ucomis") || x.mn.StartsWith("ptest");
                bool writesOnly = !noWrite && (x.mn is "movss" or "movsd" or "movaps" or "movups" or "movapd" or "movupd" or "movd" or "movq" or "cvtsi2ss" or "cvtsi2sd" or "cvtss2sd" or "cvtsd2ss" or "sqrtss" or "sqrtsd"
                    || x.mn is "xorps" or "xorpd" or "pxor" && x.ops.Count == 2 && x.ops[1].k == "r" && x.ops[1].reg == "xmm0");
                for (int j = 0; j < x.ops.Count; j++)
                    if (x.ops[j].k == "r" && x.ops[j].reg == "xmm0" && (j > 0 || !writesOnly) && !(dst0 && !noWrite)) return false;
            }
            return true;
        }

        /// <summary>is every loop of the function entered at its head only?  Every jump back of a depth-first walk goes to a block that dominates its source (dominators by the plain iteration)</summary>
        public bool _reducible() {
            var ids = B.Keys.OrderBy(k => B[k].start).ToList(); if (ids.Count == 0) return true; long en = fn.blocks[0].idx;
            var all = new HashSet<long>(ids); var dom = ids.ToDictionary(k => k, k => k == en ? new HashSet<long> { en } : new HashSet<long>(all));
            for (bool ch = true; ch;) {
                ch = false;
                foreach (long k in ids) {
                    if (k == en) continue; HashSet<long>? nd = null;
                    foreach (long p in B[k].pred) if (dom.TryGetValue(p, out var dp)) { if (nd is null) nd = new HashSet<long>(dp); else nd.IntersectWith(dp); }
                    nd ??= new HashSet<long>(); nd.Add(k); if (!nd.SetEquals(dom[k])) { dom[k] = nd; ch = true; }
                }
            }
            // a jump back (to a block on the way of the depth-first walk from the entry) to a block that does not dominate its source: a second entry
            var onst = new HashSet<long>(); var seen = new HashSet<long>(); var st = new Stack<(long b, int i)>(); st.Push((en, 0)); onst.Add(en); seen.Add(en);
            while (st.Count > 0) {
                var (b0, i0) = st.Pop(); var sc = B[b0].succ;
                if (i0 < sc.Count) {
                    st.Push((b0, i0 + 1)); long q = sc[i0]; if (!B.Has(q)) continue;
                    if (onst.Contains(q)) { if (!dom[b0].Contains(q)) return false; }
                    else if (seen.Add(q)) { onst.Add(q); st.Push((q, 0)); }
                } else onst.Remove(b0);
            }
            return true;
        }

        /// <summary>every `ret` is reached with a whole vector in xmm0 that an instruction behind the last call wrote: a result of 16 bytes</summary>
        // rcdec.py:1703
        public bool _vector_ret(Lst<V> rets) {
            Lst<V> own = new(rets.Where(e => e.retn.tail is null));
            foreach (var e in own) {
                V v = core(e.retn.xmm0!);
                if (v.t != "v" || v.op is "init" or "undef" or "call" or "phi" or "ent") return false;
                long bi = blk_of[(long)e.ins!];
                if (!sem.writers[bi].TryGet("xmm0", out long w) || any(sem.eff[bi], c => c.op == "call" && c.ins > w)) return false;
                if (any(range(w + 1, B[bi].end), k => _mentions(fn.ins[k], "xmm0"))) return false;
            }
            return on(own);
        }

        // rcdec.py:1718
        public bool _mentions(Ins x, string reg) {
            if (_RAX_IMPLICIT.Contains(x.mn.Words()[-1]) && reg == "rax") return true;
            foreach (var o in x.ops)
                if (o.k == "r" && o.reg == reg || o.k == "m" && (o.@base == reg || o.index == reg)) return true;
            return false;
        }

        /// <summary>1: rax is written in block b (or on every way into it) by an instruction after the last call and not
        /// mentioned again; 0: a call result is left in rax; None: neither</summary>
        // rcdec.py:1726
        public long? _rax_written(long b, Set<long> seen) {
            if (seen.Has(b)) return 0;
            seen.Add(b);
            var blk = B[b];
            var ins = fn.ins;
            Lst<V> calls = new(sem.eff[b].Where(e => e.op == "call" && !e.call.tail));
            if (sem.writers[b].TryGet("rax", out long w)) {
                if (ins[w].mn.Words()[-1] is "pop" or "xchg" || ins[w].mn == "mov" && ins[w].ops[1].k == "r" && ins[w].ops[1].reg == "rsp" || any(range(w + 1, blk.end), k => _mentions(ins[k], "rax")))
                    return null;
                return 1;
            }
            if (on(calls)) {
                long last = max(calls.Select(c => (long)c.ins!));
                if (any(range(last + 1, blk.end), k => _mentions(ins[k], "rax"))) return null;
                return 0;
            }
            if (any(range(blk.start, blk.end), k => _mentions(ins[k], "rax"))) return null;
            if (b == fn.blocks[0].idx || !on(blk.pred)) return null;
            long @out = 0;
            foreach (var p in blk.pred) {
                if (_rax_written(p, seen) is not long r) return null;
                @out |= r;
            }
            return @out;
        }

        // ================================================================== liveness and widths
        // rcdec.py:1758
        public Lst<V> kids(V u) {
            if (u.op == "part") return u.a.Cut(null, 1);         // the value before under the part is not read
            if (u.op == "call") return new(u.a.Concat((u.call.args ?? []).Select(a => a[0].As<V>()!)));
            if (u.op == "retn") return u.retn.val is not null ? [u.retn.val] : [];
            return u.a;
        }

        // rcdec.py:1767
        public Dict<long, V> _live() {
            Dict<long, V> live = new();
            Lst<V> work = [];
            foreach (var b in fn.blocks)
                foreach (var e in sem.eff[b.idx]) work.Add(e);
            while (on(work)) {
                V u = work.Pop();
                if (live.Has(u.id)) continue;
                live[u.id] = u;
                foreach (var k in kids(u))
                    if (!live.Has(k.id)) work.Add(k);
            }
            return live;
        }

        /// <summary>effective width of every full-register value (phi, parameter, call result) from the widths it is read
        /// at; float kind of xmm values; then the final rewrite of the graph</summary>
        // rcdec.py:1783
        public void _widths() {
            var live = _live();
            Dict<long, Lst<V>> users = new(() => []);
            foreach (var u in live.Values)
                foreach (var k in kids(u)) users[k.id].Add(u);
            Dict<long, long> W = new(); Dict<long, string> K = new();
            foreach (var v in live.Values)
                if (v.op == "phi" && v.t == "fl" && !opt.Bool("join")) throw new Unsupported("flags through a join");
            Lst<V> nom = new(live.Values.Where(v => NOMINAL.Contains(v.op) && v.t != "fl"));
            // webs first: phis linked directly share one width
            Dict<long, long> parent = new();

            long find(long i) {
                while (parent.Get(i, i) != i) {
                    parent[i] = parent.Get(parent[i], parent[i]);
                    i = parent[i];
                }
                return i;
            }
            foreach (var p in nom)
                if (p.op == "phi")
                    foreach (var a in p.a)
                        if (a.op == "phi" && live.Has(a.id)) {
                            var (ra, rb) = (find(p.id), find(a.id));
                            if (ra != rb) parent[ra] = rb;
                        }
            Dict<long, long> ev = new(() => 0);
            Dict<long, string> fk = new();
            Set<long> fv = [];                                   // webs read as whole 128-bit registers by a packed operation
            foreach (var x in nom)
                foreach (var u in users[x.id]) {
                    long w = 0;
                    if (u.op == "trunc") w = u.w;
                    else if (u.op == "asf") {
                        fk[find(x.id)] = (string)u.x;
                        continue;
                    } else if (u.op is "vop" or "vint") {
                        string sig = u.op == "vop" ? (string)u.x[2] : "v";
                        if (any(zip(u.a, sig), q => ReferenceEquals(q.a, x) && q.b == 'v')) fv.Add(find(x.id));
                        continue;
                    } else if (u.op == "vlo") {
                        if (ReferenceEquals(u.a[1], x)) fk[find(x.id)] = (string)u.x;
                        continue;                                // as the value before a scalar write: no evidence
                    } else if (u.op == "phi") continue;          // resolved below through the web / operand rule
                    else if (u.op == "part") w = 0;
                    else if (u.op == "call") {
                        foreach (var q in u.call.args!) {
                            var (raw, pt) = (q[0].As<V>(), q[2]);
                            if (ReferenceEquals(raw, x)) {
                                if (on(pt) && pt[0] == "i") w = max(w, (long)pt[1]);
                                else if (on(pt) && pt[0] == "p") w = max(w, 64);
                                else if (on(pt) && pt[0] == "f") fk[find(x.id)] = pt[1] == 32 ? "f32" : "f64";
                            }
                        }
                        if (on(u.a) && ReferenceEquals(u.a[0], x)) w = 64;
                    } else if (u.op == "retn") {
                        var rt = ret_ty;
                        if (rt is not null && rt[0] == "i") w = (long)rt[1];
                        else if (rt is not null && rt[0] == "p") w = 64;
                        else if (rt is not null && rt[0] == "f") fk[find(x.id)] = rt[1] == 32 ? "f32" : "f64";
                    } else if (u.op == "store" && u.t == "v") fk.SetDefault(find(x.id), "v");
                    else w = 64;
                    ev[find(x.id)] = max(ev[find(x.id)], w);
                }
            // a register copy is made at the declared width of the value (`mov r32, r32` an int, `mov r64, r64` 64 bits;
            // a byte or word variable is copied with movzx / movsx), whatever its readers use: `x & 1` of an int is
            // `test bl, 1`. Measured with the real compiler, checkpoint 13m.
            foreach (var (sv, cw, _) in sem.copies) {
                V x = strip(sv);
                if (NOMINAL.Contains(x.op) && live.Has(x.id) && x.t == "i") {
                    long r = find(x.id);
                    if (cw > ev[r]) ev[r] = cw;
                }
            }
            // the variable a 32-bit register copy, a 32-bit constant load or `lea r32` writes is at least 32 bits wide
            // (a byte / word variable is written with a byte / word move, movzx or movsx): a floor, applied below when
            // the readers alone would make it narrower
            Set<long> lo32 = [];
            foreach (var x in nom)
                if (x.op == "phi" && x.t == "i" && x.x.IsTup && x.x[1].IsStr && B.Has((long)x.x[0]) && any(B[(long)x.x[0]].pred, p => _w32_def(p, (string)x.x[1]))) lo32.Add(find(x.id));
            // defaults where nothing reads the value at a known width
            bool changed = true;
            long guard = 0;
            while (changed && guard < 20) {
                changed = false;
                guard += 1;
                foreach (var x in nom) {
                    long r = find(x.id);
                    if (x.t == "v" || fk.Has(r)) continue;
                    long w = ev[r];
                    if (x.op == "phi") {
                        // a phi read through other phis only, or wider operands than readers
                        foreach (var u in users[x.id])
                            if (u.op == "phi") w = max(w, ev[find(u.id)]);
                        if (w == 0)
                            foreach (var a in x.a) {
                                long aw = NOMINAL.Contains(a.op) ? ev[find(a.id)] : a.op == "part" ? a.a[0].w : a.t == "i" ? a.w : 0;
                                if (a.op == "const") aw = 0;
                                w = max(w, aw);
                            }
                    } else if (x.op == "ret" && w == 0 && _ret_unknown(x))
                        // the result of a callee whose return type is unknown, read at no known width itself but
                        // joined into variables: the width the caller keeps it at (`mov [m], al` of the variable)
                        foreach (var u in users[x.id])
                            if (u.op == "phi") w = max(w, ev[find(u.id)]);
                    if (w > ev[r]) {
                        ev[r] = w;
                        changed = true;
                    }
                }
            }
            foreach (var x in nom) {
                long r = find(x.id);
                if (fv.Has(r)) {
                    K[x.id] = "v";
                    continue;
                }
                if (fk.Has(r)) {
                    K[x.id] = fk[r];
                    continue;
                }
                if (x.t == "v") {
                    // an xmm value nobody reads as a scalar: take the kind of a float operand, else 128 bits
                    string k = "v";
                    if (x.op == "phi") {
                        foreach (var a in x.a) {
                            if (a.t == "f") k = a.w == 32 ? "f32" : "f64";
                            else if (a.op is "vlo" or "vss" && a.a[-1].t == "f") k = a.a[-1].w == 32 ? "f32" : "f64";
                        }
                        if (any(x.a, a => a.op is "vop" or "movd" or "vset1")) k = "v";
                    } else if (x.op == "init" && x.x.IsStr && ARG_X.Contains((string)x.x)) {
                        long i = ARG_X.Index((string)x.x);
                        if (i < @params.Count && on(@params[i][1]) && @params[i][1][0] == "f") k = @params[i][1][1] == 32 ? "f32" : "f64";
                    } else if (x.op == "ret") {
                        var sig = x.a[0].call.sig;
                        if (sig is not null && sig.ret is not null && sig.ret[0] == "f") k = sig.ret[1] == 32 ? "f32" : "f64";
                    }
                    if (k == "v" && x.op is "ret" or "init")
                        // read only through a join: the kind of the variable it is assigned to
                        foreach (var u in users[x.id])
                            if (u.op == "phi" && fk.Get(find(u.id)) is "f32" or "f64" && !fv.Has(find(u.id))) k = fk[find(u.id)];
                    K[x.id] = k;
                    continue;
                }
                long w = ev[r];
                if (x.op == "init") {
                    var pt = _param_type(x.x);
                    if (pt is not null && pt[0] == "i") w = max(w, (long)pt[1]);
                    else if (pt is not null && pt[0] == "p") w = 64;
                } else if (x.op == "ret") {
                    var sig = x.a[0].call.sig;
                    var rt = sig is not null ? sig.ret : new Tup("?");
                    if (rt is not null && rt[0] == "i") w = max(w, (long)rt[1]);
                    else if (rt is not null && rt[0] == "p") w = 64;
                }
                if (lo32.Has(r) && 0 < w && w < 32) w = 32;
                W[x.id] = w != 0 ? w : 64;
            }
            foreach (var x in nom)                               // one width per web
                if (W.Has(x.id)) W[x.id] = max(nom.Where(y => W.Has(y.id) && find(y.id) == find(x.id)).Select(y => W[y.id]));
            (this.W, this.K) = (W, K);
            _webroot = find;
            // rewrite
            _f = new();
            foreach (var x in nom) {
                if (W.Has(x.id)) (x.w, x.t) = (W[x.id], "i");
                else if (K.Has(x.id)) {
                    if (K[x.id] == "v") (x.w, x.t) = (128, "v");
                    else (x.w, x.t) = (K[x.id] == "f32" ? 32 : 64, "f");
                }
            }
            foreach (var b in fn.blocks)
                foreach (var e in sem.eff[b.idx]) {
                    F(e);
                    if (e.op == "call")
                        foreach (var a in e.call.args!) {
                            V v = a[0].As<V>()!;
                            a[0] = _fit_arg(v.op != "part" ? F(v) : v, a);
                        }
                    else if (e.op == "retn" && e.retn.val is not null) e.retn.val = _fit_ret(e.retn.val);
                }
            _reread_tests();
            this.live = _live();
        }
    }

    /// <summary>C++ text of one reading of the function at addr; raises rcfn.Unsupported</summary>
    // rcdec.py:3380
    public static (string, Dec) decompile(string addr, Obj? opts = null) {
        var d = new Dec(addr, opts);
        return ((string)d.text(), d);
    }

    /// <summary>yield (label, text) of candidate sources: the canonical reading first, then one dimension changed at a time,
    /// then per-site flips of the sites the canonical reading found</summary>
    // rcdec.py:3386
    public static IEnumerable<(string, string)> candidates(string addr, long cap = 40) {
        Set<string> seen = [];
        var (text, @base) = decompile(addr);
        seen.Add(text);
        yield return ("canonical", text);
        long n = 1;
        Lst<(string, Obj)> plans = [];
        foreach (var (dim, choices) in DIMENSIONS.Items)
            foreach (var ch in choices.Cut(1)) plans.Add((F("%s=%s", dim, ch), new() { [dim] = ch }));
        foreach (var (key, _) in list(@base.sites.Items)) plans.Add((F("flip %s@%s", key.Item1, key.Item2), new() { ["flip"] = Val.Of((Lst<Val>)[Val.Of(key)]) }));
        foreach (var (label, opts) in plans) {
            if (n >= cap) yield break;
            try {
                (text, _) = decompile(addr, opts);
            } catch (Exception) {
                continue;
            }
            if (seen.Has(text)) continue;
            seen.Add(text);
            n += 1;
            yield return (label, text);
        }
    }

    /// <summary>single changes on top of opts, most promising first: [(label, new opts)].
    /// hint: game instruction indexes at the rows that differ (None: no order)</summary>
    // rcdec.py:3420
    public static Lst<(string, Obj)> _plans(Dec dec, Obj opts, Set<string> failed, Lst<long>? hint) {
        Lst<Val> flips = new(opts.Get("flip").Obj as IEnumerable<Val> ?? []);
        Lst<(double, string, Obj)> near = [], dims = [], far = [], second = [];
        Lst<long> pro = new(enumerate(dec.fn.ins).Where(q => q.x.addr < dec.fn.prolog_end).Select(q => q.i));
        bool frame_diff = hint is not null && any(hint, h => h <= (on(pro) ? pro[-1] : 0));
        double gap(IEnumerable<Val> pos) => minOr(hint!.SelectMany(h => pos.Select(q => abs((double)q - h))), 1 << 20);
        foreach (var (key, _) in dec.sites.Items) {
            string label = F("flip %s@%s", key.Item1, key.Item2);
            if (failed.Has(label)) continue;
            Obj o = new(opts.Items);
            Val f0 = Val.Of(key);
            o["flip"] = Val.Of(flips.Contains(f0) ? new Lst<Val>(flips.Where(f => f != f0)) : flips + (Lst<Val>)[f0]);
            double d;
            if (key.Item1 == "objsize" && hint is not null) {
                // a frame decision: it shows in the prologue and at every access of the object
                d = frame_diff ? 0 : gap(dec.site_pos.Get(key) ?? []);
                (d <= 3 ? near : far).Add((d, label, o));
                continue;
            }
            if (hint is null || !(key.Item2.IsInt || key.Item2.IsBool || key.Item2.IsFloat)) {
                far.Add((1 << 20, label, o));
                continue;
            }
            d = gap(dec.site_pos.Get(key) ?? [key.Item2]);
            if (key.Item1 == "ilockname") d = frame_diff ? 0 : 1 << 19;                     // a frame decision: shows in the prologue, not at the site
            if (LATE_KINDS.Contains(key.Item1)) {
                second.Add((d, label, o));                       // broad, speculative kinds: behind the near sites
                continue;
            }
            (d <= 3 ? near : far).Add((d, label, o));
        }
        Lst<(double, string, Obj)> late = [];
        var (n_returns, n_sc) = ((Val)dec.n_returns, (Val)dec.n_sc);
        foreach (var (dim, choices) in DIMENSIONS.Items)
            foreach (var ch in choices) {
                string label = F("%s=%s", dim, ch);
                if (ch == opts.Get(dim, choices[0]) || failed.Has(label)) continue;
                // the one-exit reading: only for a reading that prints two or more return statements
                if (label == "returns=merged" && (n_returns.IsNone ? 2 : (long)n_returns) < 2) continue;
                // compound conditions: only for a reading with a pair of condition blocks to join
                if (label == "conds=compound" && (n_sc.IsNone ? 1 : (long)n_sc) < 1) continue;
                Obj o = new(opts.Items) { [dim] = ch };
                // it changes the whole structure: behind the other dimensions
                (label == "returns=merged" ? late : dims).Add((0, label, o));
            }
        near.Sort(t => t.Item1);
        far.Sort(t => t.Item1);
        second.Sort(t => t.Item1);
        return new((near + second + dims + late + far).Select(t => (t.Item2, t.Item3)));
    }

    /// <summary>guided search over the candidates: check(text) -> None when the text does not compile, else
    /// (rows, [game instruction addresses at the differing rows]). The canonical reading first; then single changes
    /// (site flips nearest to the differing instructions first, dimension alternatives, remaining sites); a change
    /// that lowers the rows is kept and the search goes on from there. At most cap compiles.
    /// opts0: start from this reading instead of the canonical one; locked: plan labels never tried (the start's
    /// structural choices stay fixed); start: the start's label (prefix of the result label).
    /// -> {"first", "best", "label", "text", "tried", "errors"}</summary>
    // rcdec.py:3471
    public static Found search(string addr, Func<string, (long, Lst<long>)?> check, long cap = 40, Obj? opts0 = null, Set<string>? locked = null, string? start = null) {
        Found @out = new();
        Obj opts = new(opts0?.Items ?? []);
        var (text, dec) = decompile(addr, opts);
        var idx = dict(enumerate(dec.fn.ins).Select(q => (q.x.addr, q.i)));
        Set<string> seen = [text];
        var r = check(text);
        @out.tried = 1;
        long? cur; Lst<long>? hint;
        Lst<long> places(Lst<long> at) => new(at.Where(a => idx.Has(a)).Select(a => idx[a]));
        if (r is null) {
            @out.errors += 1;
            (cur, hint) = (null, null);
        } else {
            (cur, hint) = (r.Value.Item1, places(r.Value.Item2));
            (@out.first, @out.best, @out.label, @out.text, @out.opts) = (cur, cur, on(start) ? start : "canonical", text, opts);
        }
        var failed = set(locked ?? []);
        var errs = set(locked ?? []);                            // labels that do not decompile / compile: never again
        Lst<string> labels = on(start) ? [start!] : [];
        while (@out.tried < cap && cur != 0) {
            bool progress = false;
            foreach (var (label, o) in _plans(dec, opts, failed, hint)) {
                if (@out.tried >= cap) break;
                string t2; Dec d2;
                try {
                    (t2, d2) = decompile(addr, o);
                } catch (Exception) {                            // (Unsupported and internal faults)
                    failed.Add(label);
                    errs.Add(label);
                    continue;
                }
                if (seen.Has(t2)) {
                    failed.Add(label);
                    continue;
                }
                seen.Add(t2);
                r = check(t2);
                @out.tried += 1;
                if (r is null) {
                    @out.errors += 1;
                    failed.Add(label);
                    errs.Add(label);
                    continue;
                }
                if (cur is null || r.Value.Item1 < cur) {
                    (cur, hint) = (r.Value.Item1, places(r.Value.Item2));
                    (opts, dec) = (o, d2);
                    labels.Add(label);
                    (@out.best, @out.label, @out.text, @out.opts) = (cur, " + ".Join(labels), t2, o);
                    progress = true;
                    // agent 4: a change that did not help alone can help on top of the new reading (coupled choices,
                    // census 0x140b80020: the load written out at the call only after the call is split): the labels
                    // that compiled get another try
                    failed = set(errs);
                    break;
                }
                failed.Add(label);
            }
            if (!progress) break;
        }
        return @out;
    }

    // structural decisions: a reading that is right in one of them can compile to MORE rows than a wrong one until a
    // second choice is right as well (0x141b0bf50: rethread + returns=merged is the true structure at 10 rows, the
    // early-return reading 2 rows), so one greedy path from the canonical reading cannot cross over; msearch starts a
    // greedy search from each structural reading with these choices fixed
    public static readonly Lst<string> STRUCT_DIMS = ["returns", "conds"];
    /// <summary>site kinds tried after the near sites and the switches (agent 4)</summary>
    public static readonly Lst<string> LATE_KINDS = ["xrepeat"];
    public const long MAX_STARTS = 8;

    /// <summary>plan labels of the structural decisions: every value of STRUCT_DIMS and every rethread site</summary>
    // rcdec.py:3545
    public static Set<string> _struct_lock(Dec dec) {
        var lk = set(STRUCT_DIMS.SelectMany(dim => DIMENSIONS[dim].Select(ch => F("%s=%s", dim, ch))));
        lk.Update(dec.sites.Keys.Where(k => k.Item1 == "rethread").Select(k => F("flip %s@%s", k.Item1, k.Item2)));
        return lk;
    }

    /// <summary>the structural readings to start from beside the canonical search: [(label or None, opts)].
    /// The rethread sites all flipped (and each alone when there are two or three) x returns=merged (where the
    /// reading prints two or more returns) x conds=compound (where it has a condition pair); fewest changes first,
    /// readings with the same text once. moved: the canonical search's path changed a structural choice; then the
    /// canonical structure with those choices fixed is a start of its own (first).</summary>
    // rcdec.py:3552
    public static Lst<(string?, Obj)> _starts(string addr, Dec dec0, string text0, bool moved) {
        Lst<Val> thr = new(dec0.sites.Keys.Where(k => k.Item1 == "rethread").Select(k => Val.Of(k)));
        Lst<Lst<Val>> rsets = [[]];
        if (on(thr)) {
            rsets.Add(list(thr));
            if (2 <= thr.Count && thr.Count <= 3) rsets.Extend(thr.Select(k => (Lst<Val>)[k]));
        }
        Set<string> seen = [text0];
        Lst<(long, long, string?, Obj)> @out = moved ? [(0, 0, null, new())] : [];
        foreach (var rs in rsets) {
            Obj o = on(rs) ? new() { ["flip"] = Val.Of(list(rs)) } : new();
            Lst<string> lab = new(rs.Select(k => F("flip rethread@%s", k[1])));
            string t; Dec d;
            try {
                (t, d) = decompile(addr, o);
            } catch (Exception) {
                continue;
            }
            Lst<(Obj, Lst<string>, string, Dec)> variants = [(o, lab, t, d)];
            if ((long)(Val)d.n_returns >= 2) {
                Obj o2 = new(o.Items) { ["returns"] = "merged" };
                try {
                    var (t2, d2) = decompile(addr, o2);
                    variants.Add((o2, ["returns=merged", .. lab], t2, d2));
                } catch (Exception) { }
            }
            foreach (var (o2, lab2, t2, d2) in list(variants))
                if ((long)(Val)d2.n_sc >= 1) {
                    Obj o3 = new(o2.Items) { ["conds"] = "compound" };
                    try {
                        var (t3, _d3) = decompile(addr, o3);
                        variants.Add((o3, ["conds=compound", .. lab2], t3, _d3));
                    } catch (Exception) { }
                }
            foreach (var (o2, lab2, t2, _) in variants) {
                if (!on(lab2) || seen.Has(t2)) continue;
                seen.Add(t2);
                @out.Add((lab2.Count, @out.Count, " + ".Join(lab2), o2));
            }
        }
        @out.Sort(s => (s.Item1, s.Item2));
        return new(@out.Select(s => (s.Item3, s.Item4)));
    }

    /// <summary>search() from several starts: the canonical search first and unchanged (cap compiles); unless it reached
    /// 0 rows, one greedy search per structural reading (_starts) with the structural choices fixed, start_cap
    /// compiles each. The lowest rows over all starts win, ties keep the earlier start (canonical first), so the
    /// result is never worse than search(). Equal texts are compiled once (shared cache).
    /// -> search()'s dict; "tried" = compiles over all starts, "start" = the winning start, "starts" =
    /// [[label, best rows, compiles], ...]</summary>
    // rcdec.py:3598
    public static Found msearch(string addr, Func<string, (long, Lst<long>)?> check, long cap = 40, long? start_cap = null, long max_starts = MAX_STARTS) {
        long n = 0;
        Dict<string, (long, Lst<long>)?> cache = new();

        (long, Lst<long>)? chk(string text) {
            if (!cache.Has(text)) {
                cache[text] = check(text);
                n += 1;
            }
            return cache[text];
        }
        var res = search(addr, chk, cap);
        res.start = "canonical";
        res.starts = [("canonical", res.best, n)];
        if (res.best != 0) {
            Set<string> lk = []; Lst<(string?, Obj)> starts;
            try {
                var (text0, dec0) = decompile(addr, new());
                lk = _struct_lock(dec0);
                bool moved = any((res.label ?? "").SplitBy(" + "), x => lk.Has(x));
                starts = _starts(addr, dec0, text0, moved).Cut(null, max_starts);
            } catch (Exception) {
                starts = [];
            }
            foreach (var (label, o) in starts) {
                long n0 = n;
                Found r2;
                try {
                    r2 = search(addr, chk, on(start_cap) ? start_cap!.Value : cap, o, lk, label);
                } catch (Exception) {
                    continue;
                }
                string name = on(label) ? label! : "canonical (structure fixed)";
                res.starts.Add((name, r2.best, n - n0));
                if (r2.best is not null && (res.best is null || r2.best < res.best)) {
                    (res.best, res.label, res.text, res.opts) = (r2.best, r2.label, r2.text, r2.opts);
                    res.start = name;
                    if (r2.best == 0) break;
                }
            }
        }
        res.tried = n;
        res.errors = count(cache.Values, v => v is null);
        return res;
    }

    // rcdec.py:3643
    public static void main(Lst<string> argv) {
        string addr = argv[0];
        Obj opts = new();
        long cand = 0;
        long i = 1;
        while (i < argv.Count)
            if (argv[i] == "--opt") {
                var q = argv[i + 1].SplitBy("=");
                if (q.Count != 2) throw new ValueError(q.Count > 2 ? "too many values to unpack (expected 2)" : F("not enough values to unpack (expected 2, got %d)", q.Count));
                opts[q[0]] = q[1];
                i += 2;
            } else if (argv[i] == "--cand") {
                cand = int64(argv[i + 1]);
                i += 2;
            } else i += 1;
        if (argv.Contains("--dump")) {
            var d = new Dec(addr, opts);
            print(d.fn.dump());
            foreach (var b in d.fn.blocks) print(F("B%d", b.idx), new Lst<Tup>(d.items[b.idx].Select(it => new Tup(it.k, it.pos))));
            print("notes", d.notes);
            return;
        }
        Lst<(string, string)> cs;
        if (argv.Contains("--all")) cs = list(candidates(addr));
        else {
            var (text, d) = decompile(addr, opts);
            cs = [(F("opts %s", opts), text)];
            if (on(d.notes)) print(F("// notes: %s", "; ".Join(d.notes)));
        }
        if (!argv.Contains("--check")) {
            print(argv.Contains("--all") ? cs[cand].Item2 : cs[0].Item2);
            return;
        }
        long size = rctruth.size(addr);
        var fl = rcbase.flags_for(addr);
        foreach (var (label, text) in cs) {
            var r = rccmp.compile_and_compare(text, fl, int64(addr, 16), size);
            if (!on(r.ok)) {
                print(F("== %s: does not compile\n%s", label, r.err!.Cut(-800)));
                continue;
            }
            print(F("== %s: rows %d (game %d ins, ours %d)", label, r.rows, r.ng, r.no));
            if (!argv.Contains("--all")) {
                foreach (var (n, ln) in enumerate(text.SplitBy("\n"))) print(F("%3d  %s", n + 1, ln));
                print(rccmp.side(r));
            }
        }
    }
}
