public static partial class rclow {
    public partial class Lift {
        static readonly Lst<(long, long, St)> NODEF = [];
        static readonly Lst<(long, long, St, N)> NOUSE = [];
        /// <summary>the definitions of a web, an empty list when there is none</summary>
        Lst<(long, long, St)> dfnof(long w) => dfn.TryGet(w, out var L) ? L : NODEF;
        /// <summary>the reads of a web, an empty list when there is none</summary>
        Lst<(long, long, St, N)> useof(long w) => use.TryGet(w, out var L) ? L : NOUSE;
        /// <summary>every statement, in the order of the blocks</summary>
        IEnumerable<St> sts() { foreach (long i in order) foreach (var s in B[i].S) yield return s; }
        /// <summary>the variable behind a read that is only a copy of it</summary>
        // rclow.py:4100
        public long? root(N? n) {
            if (n is null || n.op != "r") return null;
            long w = n.i;
            for (long _ = 0; _ < 4; _++) {
                var D = dfnof(w);
                if (D.Count != 1 || D[0].Item3.kind != "def" || D[0].Item3.e!.op != "r" || pweb.Contains(w)) break;
                w = D[0].Item3.e!.i;
            }
            return w;
        }
        /// <summary>number of the parameter (0 or 1) that every way returns, that nothing sets and that something is stored through</summary>
        // rclow.py:4112
        public long? result(bool any_ = false) {
            Lst<St> R = [.. sts().Where(s => s.kind == "ret")];
            if (opts.Get("rv") == "0" && !any_ || R.Count == 0 || fn.eh is not null || any(R, s => s.e is null) || piece(addr) || any(fn.blocks, b => b.term == "tail")) return null;
            var w = set(R.Select(s => root(s.e!.op != "cv" ? s.e : s.e.a[0])));
            long? k = next(enumerate(pweb.Cut(null, 2)).Where(t => w.Count == 1 && w.Has(t.x) && !dfn.Has(t.x)).Select(t => (long?)t.i), null);
            if (k is null || !any(sts(), s => s.kind == "store" && s.dn.op == "m" && root(s.dn.a[0]) == pweb[k.Value] && s.dn.a[1] is null)) return null;
            return k;
        }
        /// <summary>may two memory nodes overlap?  one base: compare the ranges; two named objects never overlap</summary>
        // rclow.py:4126
        public static bool overlap(N a, N b) {
            var (_, d1, v1, f1) = a.mem; var (_, d2, v2, f2) = b.mem;
            long n1 = a.T.n, n2 = b.T.n;
            if (a.a[1] is not null || b.a[1] is not null) {
                if ((Py.on(v1) || f1 is not null) && (Py.on(v2) || f2 is not null) && (v1 is null) != (v2 is null)) return false;
                return true;
            }
            if (a.a[0] is null && b.a[0] is null) {
                if (Py.on(v1) && Py.on(v2)) return v1 < v2 + n2 && v2 < v1 + n1;
                if (f1 is not null && f2 is not null) return f1 < f2 + n2 && f2 < f1 + n1;
                return false;
            }
            if (a.a[0] is not null && b.a[0] is not null && repr(a.a[0]) == repr(b.a[0])) return d1 < d2 + n2 && d2 < d1 + n1;
            return true;
        }
        /// <summary>may two memory nodes overlap?  Nothing else lies in the place for the returned object (slotof); an object returned by value
        /// (`hidden`) is nobody else's either</summary>
        // rclow.py:4144
        public bool alias(N a, N b) {
            if (udt is not null && slotted(a) != slotted(b) || !overlap(a, b)) return false;
            if (rv is null) return true;
            long w = pweb[rv.Value];
            bool A = root(a.a[0]) == w, B = root(b.a[0]) == w;
            if (A == B) return true;
            long? o = root((A ? b : a).a[0]);
            return rvout && o is not null && !(pweb.Contains(o.Value) && !dfn.Has(o.Value));
        }
        // rclow.py:4158
        public bool slotted(N m) => any(m.a, x => x is not null && fromslot(x));
        /// <summary>does the address n come from the pointer handed back?</summary>
        // rclow.py:4161
        public bool fromslot(N n) {
            if (n.op == "r") return udtw.Has(n.i);
            return n.op is not ("m" or "call" or "in") && any(n.a, x => x is not null && fromslot(x));
        }
        /// <summary>does the statement use the pointer handed back only as an address or in a compare?  Any other use (an argument, a stored value)
        /// takes the property away: WpaBUProcessUses 1010dbb0, WpaBUTupUsedInRestrictSafeContextOnly 1010e6a0</summary>
        // rclow.py:4167
        public bool kept_safe(St s) {
            bool ok(N? n, bool c) {
                if (n is null) return true;
                if (n.op == "r") return c || !udtw.Has(n.i);
                if (n.op is "m" or "cmp") c = true;
                else if (!(n.op == "ea" || n.op == "cv" && n.T.n == 8 || n.op == "b" && (n.i == ADD || n.i == SUB))) c = false;
                return all(n.a, x => ok(x, c));
            }
            if (s.kind == "store" && !ok(s.dn, false)) return false;
            return ok(s.e, s.kind == "ret" || s.kind == "def" && udtw.Has(s.dw));
        }
        /// <summary>the pointer parameter every way hands back: the place for an object returned by value.  WpaIsRestrictByDesignParam 101976c0
        /// (WpaBottomUpLocalProcessFunc 1010daf0) takes the parameter called __$ReturnUdt (EntryHasReturnUDT 10095c30: one of the first two) as unaliased, as it
        /// does with a `__restrict` one; ComputeSymPointsAtSets 100708f0 then gives it an object of its own.  The bytes only show that the pointer comes
        /// back, and `return this` looks the same: the second parameter is taken for it (a member function), the first one only as a choice</summary>
        // rclow.py:4184
        public void slotof() {
            (udt, udtw, udtax) = (null, [], []); string h = opts.Get("slot") is var o && Py.on(o) ? (string)o : "1";
            Lst<N?> R = [.. sts().Where(x => x.kind == "ret").Select(x => x.e)];
            if (R.Count == 0 || any(R, e => e is null)) return;
            foreach (var (k, w) in enumerate(pweb.Cut(null, 2)))
                if (!dfn.Has(w) && all(R, e => strip(e!) == w)) {
                    udtax = ["", k != 0 ? "0" : "01"];
                    if (!h.Contains(str(k))) return;
                    if (!Py.on(opts.Get("slot")) && waited(w)) { udtax = ["", k != 0 ? "1" : "01"]; return; }
                    (udt, udtw) = (w, [w]);
                    Lst<St> D = [.. sts().Where(x => x.kind == "def" && x.e is not null)];
                    Set<long> @new;
                    do {
                        @new = set(D.Where(x => !udtw.Has(x.dw) && fromslot(x.e!)).Select(x => x.dw));
                        udtw.Update(@new);
                    } while (@new.Count > 0);
                    if (!all(sts(), x => kept_safe(x))) (udt, udtw, udtax) = (null, [], []);
                    return;
                }
        }
        /// <summary>may the evaluation of e go from behind statement i to statement j of one block?</summary>
        // rclow.py:4208
        public bool moves(N e, Lst<St> S, long i, long j) {
            var rd = set(e.walk().Where(n => n.op == "r").Select(n => n.i));
            Lst<N> ms = [.. e.walk().Where(n => n.op == "m")];
            bool call = effect(e);
            foreach (var s in S.Cut(i + 1, j)) {
                if (s.kind == "def" && rd.Has(s.dw)) return false;
                bool eff = s.e is not null && effect(s.e);
                if (s.kind == "store" && (call || any(ms, m => alias(s.dn, m))) || kept_in(e, s)) return false;
                if (eff && (call || ms.Count > 0)) return false;
                if (call && any(s.nodes(), n => n.op == "m")) return false;
            }
            return true;
        }
        /// <summary>does the compiler evaluate e, written in the place n of statement q, in front of the calls (and, when e is a call,
        /// of the reads) that q holds already?  Arguments go from the last to the first, one that is a plain place in memory is
        /// read at the call itself; the vtable pointer goes before the arguments, a function pointer after them; of two operands
        /// the one with the call goes first, of two calls the left one; a store's value goes before its address</summary>
        // rclow.py:4225
        public bool inorder(St q, N n, N e) {
            bool call = effect(e);

            bool reads(N t) => any(t.walk(), m => m.op == "m");

            long calls(N t) => count(t.walk(), m => m.op == "call");

            Lst<(N, long)>? path(N t) {
                if (ReferenceEquals(t, n)) return [];
                foreach (var (i, a) in enumerate(t.a)) {
                    var L = a is not null ? path(a) : null;
                    if (L is not null) return new Lst<(N, long)>([(t, i)]) + L;
                }
                return null;
            }
            if (!call && !reads(e)) return true;
            foreach (var t in q.trees()) {
                var L = path(t);
                if (L is null) continue;
                if (q.kind == "store") {
                    N o = ReferenceEquals(t, q.dn) ? q.e! : q.dn;
                    if (effect(o) && !(ReferenceEquals(t, q.dn) && (call || any(q.e!.walk(), m => repr(m) == repr(q.dn))))) return false;
                }
                foreach (var (A, i) in L)
                    foreach (var (j, c) in enumerate(A.a)) {
                        if (j == i || c is null) continue;
                        bool X = effect(c), M = call && reads(c);
                        if (!X && !M) continue;
                        if (A.op != "call") {
                            if (X && !(call && i < j && calls(e) >= calls(c))) return false;
                        } else if (A.call.t is null && i == 0) {
                            if (X && (A.a[0]!.op != "m" || ReferenceEquals(n, A.a[0]))) return false;
                        } else if (A.call.t is null && j == 0) {
                            if (X || c.op == "m" && any(c.a, b => b is not null && reads(b))) return false;
                        } else if (X && (i < j || ReferenceEquals(n, A.a[i]) && e.op == "m")) return false;
                        else if (!X && i < j && (c.op != "m" || any(c.a, b => b is not null && reads(b)))) return false;
                    }
            }
            return true;
        }
        /// <summary>a value with one reader in its block goes back to the reader</summary>
        // rclow.py:4278
        public bool fold() {
            bool ch = false;
            foreach (long i in order) {
                var S = B[i].S;
                long p = 0;
                while (p < S.Count) {
                    var s = S[p];
                    p += 1;
                    if (s.kind != "def" || pweb.Contains(s.dw)) continue;
                    var U = useof(s.dw);
                    if (dfnof(s.dw).Count != 1 || U.Count != 1 || U[0].Item1 != i) continue;
                    var (q, n) = (U[0].Item3, U[0].Item4);
                    // a value an intrinsic makes is never put into its reader (GoptSingleUseCopyProp 1010c770 takes copies only), so `t = f(a, b); g(t, c)` and `g(f(a, b), c)` stay two forms: option vst, "i" results, "im" loads as well
                    if ((Py.on(opts.Get("vst")) ? opts.Str("vst") : VST) is { Length: > 0 } vst && s.e!.T.n == 16 && s.e.T.c is >= 12 and <= 14 && (s.e.op == "in" || s.e.op == "m" && vst == "im")) { vstats += 1; continue; }
                    if (s.e!.T.n == 16 && s.e.op == "in" && s.e.T.c is >= 12 and <= 14) vstats += 1;
                    long? j = next(range(p, S.Count).Where(j => ReferenceEquals(S[j], q)).Select(j => (long?)j), null);
                    if (j is null || !moves(s.e!, S, p - 1, j.Value) || !inorder(q, n, s.e!)) continue;
                    if (q.kind == "store" && ReferenceEquals(n, q.e) && opts.Get("rank") != "0" && valuefirst().Has(s.k)) {
                        ranks += 1;
                        continue;
                    }
                    if (handed(s, q, n)) { hands += 1; continue; }
                    if (sooner(i, p - 1, j.Value, n)) { soonset.Add(s.dw); continue; }
                    if (latecall(s, q, n)) continue;
                    if (twob.Has(s.dw) || unfolded(s, q, n) || aliased(s, q) || twicein(s.e!, q, n) || joinsterms(s, q, n)) continue;
                    if (walled(i, p - 1, j.Value, n)) {
                        walls += 1;
                        continue;
                    }
                    if (shifted(i, p - 1, j.Value, n)) {
                        ch = true;
                        scan();
                        continue;
                    }
                    if (s.e!.op == "in" && s.e.s.StartsWith("_Inter", StringComparison.Ordinal)) {
                        sides += 1;
                        bool half = s.e.s.Contains("ExchangeAdd") && any(q.nodes(), m =>
                            m.op == "b" && (m.i == ADD || m.i == SUB) && ReferenceEquals(m.a[0], n) && m.a[1]!.op == s.e.a[1]!.op && s.e.a[1]!.op == "c" &&
                            Py.abs((Int)m.a[1]!.x) == 1 && (Int)s.e.a[1]!.x == (m.i == ADD ? (Int)m.a[1]!.x : -(Int)m.a[1]!.x));
                        if (!half && opts.Get("res") != "fold") continue;
                    }
                    bool first = loadfirst(i, p - 1, j.Value, n) || !Py.on(opts.Get("ld1")) && q.kind == "def" && q.e is { op: "in" } q1 && q1.s == "_mm_set_ps1" && ReferenceEquals(q1.a[0], n) && s.e!.op == "m";
                    long c = n.T.c;
                    n.set(s.e);
                    if (c is 1 or 2 && n.T.c == 0) n.T = (c, n.T.n);               // the reader shows the signedness
                    foreach (var t in q.trees()) tidy(t);
                    p -= 1;
                    S.Del(p);
                    if (first) { S.Remove(q); S.Insert(p, q); copied1++; }
                    ch = true;
                    scan();
                }
            }
            return ch;
        }
        /// <summary>`mov T,[b]; mov A,[T+d]; call f` where A is the register of an argument, T another one and A is free all the way: the argument was a variable (`v = b->p->q; if (f(v))`, a parameter of an expanded
        /// function).  Written into the call, the value has the argument register for its aim and the pointer under it takes the same one: `mov A,[b]; mov A,[A+d]`.  A variable stays one here because GoptSingleUseCopyPropLegal
        /// 1009b880 does not put it into its reader: when the result of the call is used, the call stands below the top of its tree, and what it may write counts against a value read from memory.  A call that is a
        /// statement of its own is the top itself: there both forms give the same bytes.  Option argv, "0": off</summary>
        // probes: runs/low/claude/pa/pa1.cpp to pa4.cpp
        bool handed(St s, St q, N n) {
            if (!HANDED || opts.Get("argv") == "0" || s.e is not { op: "m", T: { n: 8 } } e || s.k < 1 || s.k >= ins.Count || ins[s.k] is not { mn: "mov" } d || d.ops.Count < 2) return false;
            if (d.ops[0] is not { k: "r", w: 64 } r || d.ops[1] is not { k: "m" } m || !rcfn.ARG_G.Contains(r.reg!) || Py.on(m.index) || Py.on(m.seg) || m.@base is null or "rsp" or "rip" || m.@base == r.reg) return false;
            var a = e.a[0]; while (a is { op: "cv" or "bits" } && a.a[0]!.T.n == a.T.n) a = a.a[0]; if (a is not { op: "m" }) return false;
            if (lastwrite(m.@base, s.k, B0[blk[s.k]].start) is not long t || ins[t] is not { mn: "mov" } x || x.ops[0] is not { k: "r", w: 64 } || x.ops[1] is not { k: "m" } y || Py.on(y.seg)) return false;
            for (long j = t + 1; j < s.k; j++) if (written(ins[j]).Contains(r.reg!) || ins[j].ops.Any(o => o.reg == r.reg || o.@base == r.reg || o.index == r.reg)) return false;
            var c = q.nodes().FirstOrDefault(z => z.op == "call" && z.a.Any(b => ReferenceEquals(b, n))); return c is not null && !(q.kind == "eff" && ReferenceEquals(q.e, c));
        }
        static readonly bool HANDED = env("RC_ARGV") != "0";
        /// <summary>the address of an argument calculated in front of that of an argument further right, in a function with exception states.  Schedule 100bf7e0 is not run on such a function (dop2_PreEncode 10092050, rc_passes 2), and
        /// a call calculates its arguments from the last to the first (rc_passes 29.8).  So the address was a variable set in front of the call (`q = this + 128; f(q, p + 128)`); written into the call the two stand
        /// the other way round.  It has one reader and is still a variable: GoptSingleUseCopyProp 1010c770 refused it at a mark further down in the block (rc_passes 67.2), here the end of a state.
        /// Option soon, "0": off; RC_SOON=0</summary>
        // probes: one source per branch, rc_passes 102.38
        bool sooner(long i, long p, long j, N n) {
            if (!SOON || fn.eh is null || opts.Get("soon") == "0") return false;
            var S = B[i].S; var (s, q) = (S[p], S[j]);
            static bool address(N? e) => (e is { op: "ea", mem: { va: null or 0, so: null, s: 0 } } y && y.mem.d != 0 && y.a[0] is not null || e is { op: "b", T: { n: 8 } } x && (x.i == ADD || x.i == SUB) && x.a[1]!.op == "c")
                && !e!.walk().Any(z => z.op is "m" or "call");
            if (!address(s.e)) return false;
            if (soonset.Has(s.dw)) return true;                 // seen in an earlier round: the argument further right is in the call by now
            var c = q.nodes().FirstOrDefault(z => z.op == "call" && z.a.Any(b => ReferenceEquals(b, n))); if (c is null) return false;
            long at = next(range(c.a.Count).Where(k => ReferenceEquals(c.a[k], n)));
            return any(S.Cut(p + 1, j), x => x.kind == "def" && address(x.e) && useof(x.dw) is { Count: 1 } U && ReferenceEquals(U[0].Item3, q) && any(range(at + 1, c.a.Count), k => ReferenceEquals(c.a[k], U[0].Item4)));
        }
        static readonly bool SOON = env("RC_SOON") != "0";
        /// <summary>the addresses that stay variables (`sooner`)</summary>
        readonly Set<long> soonset = [];
        /// <summary>how many arguments stayed variables (`handed`)</summary>
        public long hands;
        /// <summary>two shifts by constants the optimizer would have joined to a mask, with ONE reader of the inner one and a change of the exception state behind them: GoptSingleUseCopyProp 1010c770
        /// moves a variable into its only reader, but every mark of an exception state (0x579, 0x581, those of `try` and `catch`) is a barrier: a variable set in front of it to something
        /// computed stays one for good.  So `n = (q - p) >> 3; copy(d, p, n * 8);` keeps both shifts there and `(q - p >> 3) * 8` does not.  The same for a value loaded in front of another load
        /// (the arguments of an expanded function, set from the last to the first): it keeps its place (option RC_WALL)</summary>
        // probes: runs/low/claude/fh/sar1.cpp, sar2.cpp
        bool walled(long i, long p, long j, N n) {
            if (WALL == "0" || fn.eh is null) return false;
            var S = B[i].S; var (s, q) = (S[p], S[j]);
            bool pair = s.e is { op: "b" } e && e.i is SHR or SHL && s.e.a[1]!.op == "c" && oneshift(s.e, q, n);
            // a load in front of another one that stays a variable: written at its reader it would come behind it
            bool order = !pair && WALL != "1" && s.e!.op == "m" && any(S.Cut(p + 1, j), x => x.kind == "def" && x.e is { op: "m" } && useof(x.dw).Count > 1);
            if (!pair && !order) return false;
            bool mark(St x) => x.kind == "eff" && x.e is { op: "call" } c && c.call.t is >= 0xe000 and < 0xe900;
            var T = S.Cut(j + 1);
            for (int k = 0; k < 12; k++) {
                if (any(T, mark)) return true;
                var next = B[i].succ.Where(b => b > i && B[b].pred.Count == 1).ToLst();
                if (next.Count != 1 || B[i].succ.Count != 1) return next.Any(b => any(B[b].S, mark));
                i = next[0]; T = B[i].S;
            }
            return false;
        }
        /// <summary>vector results with one reader in their block: how many could be statements of their own (option vst)</summary>
        public long vstats;
        static readonly string VST = env("RC_VST") ?? "";
        static readonly string WALL = env("RC_WALL") ?? "2";
        public long walls;
        /// <summary>does OptFoldShifts 1016f3a0 make one operation of the shift e and the one its value n is shifted by in statement q?</summary>
        static bool oneshift(N e, St q, N n) {
            if (q.nodes().FirstOrDefault(m => m.op == "b" && ReferenceEquals(m.a[0], n)) is not { } o || o.a[1]!.op != "c" || o.T.n != e.T.n) return false;
            // under a multiplication it folds only when the constant holds the whole factor 2^k, under a left shift always
            bool left = o.i == SHL || o.i == MUL && (Int)e.a[1]!.x is var k && k > 0 && k < 32 && (Int)o.a[1]!.x > 1 && (Int)o.a[1]!.x % (1L << (int)k) == 0;
            return !(e.i == SHR ? !left : o.i != SHR || o.T.c == 1);
        }
        /// <summary>statement p of block i shifts a value by a constant, and its only reader n, in statement j, shifts the result by a constant again:
        /// `(x >> 3) * 8`.  GoptSingleUseCopyProp 1010c770 moves a value with ONE reader into the reader, and there OptFoldShifts 1016f3a0
        /// (from OptPeeps 100aca70) makes one operation and a mask of the two shifts (x &amp; -8; every pair but a signed left shift that is shifted back).  They did not
        /// meet, so the inner value had several readers: the source wrote `v * 8` again at each place, and the shared expression
        /// (CSE) made one value of them only later.  True: the outer value was put back to its readers</summary>
        // probes: runs/low/claude/pr/sar.cpp, sar2.cpp, shp.cpp; rc_passes.md 78.5
        bool shifted(long i, long p, long j, N n) {
            var S = B[i].S;
            var (s, q) = (S[p], S[j]);
            if (opts.Get("shf") == "0" || s.e is not { op: "b" } e || !(e.i is SHR or SHL) || e.a[1]!.op != "c") return false;
            if (q.nodes().FirstOrDefault(m => m.op == "b" && ReferenceEquals(m.a[0], n)) is not { } o || o.a[1]!.op != "c" || o.T.n != e.T.n) return false;
            // under a multiplication OptFoldShifts folds only when the constant holds the whole factor 2^k, under a left shift always
            bool left = o.i == SHL || o.i == MUL && (Int)e.a[1]!.x is var k && k > 0 && k < 32 && (Int)o.a[1]!.x > 1 && (Int)o.a[1]!.x % (1L << (int)k) == 0;
            if (e.i == SHR ? !left : o.i != SHR || o.T.c == 1) return false;
            if (q.kind != "def" || !ReferenceEquals(q.e, o) || dfnof(q.dw).Count != 1) return false;
            var U = useof(q.dw);
            if (U.Count < 2 || any(U, u => u.Item4.T.n != o.T.n || u.Item1 == i && S.Index(u.Item3) <= j)) return false;
            foreach (var u in U) {
                var T = u.Item4.T;
                u.Item4.set(o.copy());
                if (T.c != 0) u.Item4.T = T;
            }
            S.Del(j);
            rescaled += 1;
            return true;
        }
        /// <summary>how many pairs of shifts were written again at the readers (`shifted`)</summary>
        public long rescaled;
        /// <summary>`x = a - b;` in one place and `x & -2^k` in another one.  PpSsaShl 1019a890 makes `and r, -1 &lt;&lt; k` of `sar` or `shr r,k; shl r,k` (k below 32) when the first result has no other
        /// reader; it runs behind the register allocation, which still saw both shifts.  OptFoldShifts 1016f3a0 would have joined them earlier if GoptSingleUseCopyProp 1010c770 had brought the
        /// first to the second, so a difference that stayed a variable was the number of elements: `n = (a - b) >> k` and `n * 2^k` (size() of a container; option cnt)</summary>
        // probe: runs/low/claude/fh/vt8.py
        public void counts() {
            if (opts.Get("cnt") == "0") return;
            bool ch = false;
            scan();
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes().ToLst()) {
                        if (n.op != "b" || n.i != AND || n.T.n != 8 || n.a[1] is not { op: "c" } c || n.a[0] is not { op: "r" } r || pweb.Contains(r.i) || dfnof(r.i).Count != 1 || useof(r.i).Count != 1) continue;
                        long m = -unchecked((long)(ulong)((Int)c.x & ulong.MaxValue)), k = m > 1 && (m & m - 1) == 0 ? System.Numerics.BitOperations.Log2((ulong)m) : 0;
                        if (k is 0 or > 31 || sts().FirstOrDefault(x => x.kind == "def" && x.dw == r.i) is not { e: { op: "b" } e } d || e.i != SUB || e.T.n != 8 || ReferenceEquals(d, s)) continue;
                        d.e = new N("b", [e, new N("c", null, (1, 1), k)], (1, 8), SHR);
                        n.set(new N("b", [r, new N("c", null, (1, 8), m)], (1, 8), MUL));
                        ch = true;
                        sizes += 1;
                    }
            if (ch) scan();
        }
        public long sizes;
        /// <summary>`lea r,[x*2, 4, 8]` with several readers.  BuildAddr 10062950 (from AddrModes 10062620) makes a product by 2, 4 or 8 a shift when it is copied to a temporary that is
        /// not read in an address, and a `lea` when it is copied directly into one that is.  A variable of the source stands behind such a temporary (product -> temporary -> variable): it becomes `shl`, and
        /// LateGlobalOptimize 1007bac0 puts that into the memory operands as [b + x*8].  The `lea` that stayed is the value the common subexpressions made: the source wrote
        /// `x * 8` (an index) at each reader.  Only when x itself is no variable that lives on (then its product is a `lea` in both forms)</summary>
        // probe: runs/low/claude/pr/B_lea9.cpp (m1 variable, m2 written twice), lists in front of and behind the two passes
        public void indexes() {
            if (opts.Get("scl") == "0") return;
            bool all1 = opts.Get("scl") == "all", ch = false;
            scan();
            foreach (long i in order) {
                var S = B[i].S;
                for (long p = 0; p < S.Count; p++) {
                    var s = S[p];
                    if (s.kind != "def" || s.e is null || pweb.Contains(s.dw) || s.k < 0 || s.k >= ins.Count || dfnof(s.dw).Count != 1) continue;
                    var x = ins[s.k];
                    if (x.mn != "lea" || Py.on(x.ops[1].@base) || !Py.on(x.ops[1].index) || x.ops[1].disp != 0) continue;
                    var U = useof(s.dw);
                    if (U.Count < 2 || any(s.nodes(), n => n.op is "m" or "call" or "in" or "sel")) continue;
                    var R = s.nodes().Where(n => n.op == "r").ToLst();
                    if (R.Count == 0 || any(R, n => dfnof(n.i).Count != (pweb.Contains(n.i) ? 0 : 1))) continue;           // written again somewhere: the readers may see another value
                    if (!all1 && s.e.op == "b" && s.e.a[0]!.op == "r" && !pweb.Contains(s.e.a[0]!.i)) continue;             // x is a variable
                    foreach (var u in U) {
                        var T = u.Item4.T;
                        u.Item4.set(s.e.copy());
                        if (T.c != 0) u.Item4.T = T;
                    }
                    S.Del(p--);
                    reindexed += 1; ch = true;
                }
            }
            if (ch) scan();
        }
        /// <summary>how many products were written again at their readers (`indexes`)</summary>
        public long reindexed;
        /// <summary>`w = x + a; a = a + 1; x = w & m` with x and w in one register: the source changed one variable twice, `x += a++; x &= m`.  A second variable costs copies (x -> w, w -> x), and
        /// NColPrioritizeCandidates 10184d70 divides by the length of a life, copies counted: they are joined afterwards, but every life across them comes later in the order and may take another register</summary>
        // probe: runs/low/claude/pr/B_dec7a.cpp (second variable), B_dec7b.cpp (one): order of the lives from the allocator's records (rcncol)
        public void stepped2() {
            if (opts.Get("one") == "0") return;
            bool ch = false; scan();
            foreach (long i in order) {
                var S = B[i].S;
                for (long p = 0; p + 1 < S.Count; p++) {
                    var s = S[p];
                    if (s.kind != "def" || s.e is not { op: "b" } || pweb.Contains(s.dw) || !s.alt.IsNone || dfnof(s.dw).Count != 1) continue;
                    var U = useof(s.dw);
                    if (U.Count != 1 || U[0].Item1 != i) continue;
                    var q = U[0].Item3; long j = S.Index(q);
                    if (j <= p + 1 || q.kind != "def" || q.e is not { op: "b" } || q.dw == s.dw || !q.alt.IsNone) continue;
                    long v = q.dw;
                    if (size[v] != size[s.dw] || cls[v] == 5 || !any(s.nodes(), n => n.op == "r" && n.i == v)) continue;                          // x itself goes into w
                    if (range(p + 1, j + 1).Any(z => S[z].nodes().Any(n => n.op == "r" && n.i == v) || z < j && S[z].kind == "def" && S[z].dw == v)) continue;
                    if (s.k < 0 || q.k >= ins.Count || q.k < 0 || s.k >= ins.Count || ins[s.k].ops.Count == 0 || ins[q.k].ops.Count == 0 || ins[s.k].ops[0] is not { k: "r" } r1 || ins[q.k].ops[0] is not { k: "r" } r2 || r1.reg != r2.reg) continue;
                    s.d = v;
                    var T = U[0].Item4.T;
                    U[0].Item4.x = v; U[0].Item4.T = T;
                    onevar += 1; ch = true;
                }
            }
            if (ch) scan();
        }
        /// <summary>how many second variables became the first one again (`stepped2`)</summary>
        public long onevar;
        /// <summary>`lea r,[b+i*S+C]` whose only reader is the base of a memory operand: GoptSingleUseCopyProp 1010c770 and AddrModes
        /// 10062620 would have put the address into the operand.  They did not: the value had a second reader then (a test of
        /// the pointer that went later), so it was a variable of its own</summary>
        // rclow.py:4320
        public bool unfolded(St s, St q, N n) {
            var x = s.k < ins.Count ? ins[s.k] : null;
            if (x is null || x.mn != "lea" || !Py.on(x.ops[1].index) || !Py.on(x.ops[1].@base) || s.e!.op is not ("ea" or "b") || opts.Get("unf") == "0" || pweb.Contains(s.dw)) return false;
            var m = next(q.nodes().Where(m => m.op == "m" && ReferenceEquals(m.a[0], n)), null);
            if (m is null || m.a[1] is not null) return false;
            unf.Add(s.dw);
            return true;
        }
        /// <summary>how many values joinsterms() kept as statements of their own</summary>
        public long fvars;
        /// <summary>FactVar 100aec40 (Factoring 100ae870; proved in model/Expr.cs vars) joins the multiples of one leaf inside one expression tree: `(s - x) + x` is s, `(s + x) - x` is s.  The bytes keep
        /// the two operations apart, so the value was a variable of the source (a statement of its own: GoptCopyPropagation 1005aca0 keeps named variables, 10.50.2), not a part of its reader's
        /// expression.  Only sums and differences of whole numbers whose other term is the same value as a term of the reader's sum.  Option fvar: "1" on; off by default: on all probes 0 nearer, 4 further
        /// (review20/o.cpp o5 134 B 33 -> 38, o6 121 B 26 -> 34), the game's 400 big and 1,500 small functions unchanged, e1 still 3 rows (2 January 2027).  Probe runs/low/claude/leafold/ss.cpp e1</summary>
        public bool joinsterms(St s, St q, N n) {
            if (opts.Get("fvar") != "1" || s.e is not { op: "b" } d || d.i is not (ADD or SUB) || d.T.c is 5 or >= 12 or 6) return false;
            var par = q.nodes().FirstOrDefault(m => m.op == "b" && m.i is ADD or SUB && (ReferenceEquals(m.a[0], n) || ReferenceEquals(m.a[1], n)));
            if (par is null) return false;
            var other = ReferenceEquals(par.a[0], n) ? par.a[1] : par.a[0];
            if (other is null || other.op == "c" || any(other.walk(), o => o.op is "call" or "in")) return false;
            // only where the two operations cancel the term: `(a - x) + x` or `(a + x) - x`.  `x + (x + x)` is the compiler's own expansion of `x * 3` (Mul2Shift 1004dc70), no variable
            // of the source (review20/o.cpp o5, o6 got further when any repeated term counted)
            if (d.i == SUB && par.i == ADD) return d.a[1] is { } t1 && t1.op != "c" && alike(t1, other) && ++fvars > 0;
            if (d.i == ADD && par.i == SUB && ReferenceEquals(par.a[0], n)) return new[] { d.a[0], d.a[1] }.Any(t => t is not null && t.op != "c" && alike(t, other)) && ++fvars > 0;
            return false;
        }
        /// <summary>{instruction: size} of the stores `mov [m],r` of a zero made by `xor r,r` that would hold the constant themselves:
        /// CmdIdentifyImmedCandidates 10067bc0 takes the constants of operations of 4 and 8 bytes only, and a register pays from two
        /// stores on (a word always goes through a register, bytes follow one that is there).  A register for one store, or for
        /// bytes alone, is the operand CgiMemset 10153e30 made (memset, or a value T() of a struct)</summary>
        // rclow.py:4334
        public Dict<long, long> zerostores() {
            Dict<long, long> @out = new();
            bool wide = opts.Get("zfar") != "0", hands = any(sts(), s => s.kind == "ret" && s.e is not null);
            joinz.Clear(); var shared = sharedzero();
            foreach (var b in fn.blocks)
                for (long k = b.start; k < b.end; k++) {
                    var x = ins[k];
                    if (x.mn != "xor" || x.ops.Count != 2 || x.ops[0].k != "r" || x.ops[1].k != "r" || x.ops[0].reg != x.ops[1].reg) continue;
                    string r = x.ops[0].reg!; Lst<(long, long)> S = []; bool ok = false;
                    if (rcfn.SAVED.Contains(r)) continue;                  // a variable that is zero on this way
                    for (long j = k + 1; j < b.end; j++) {
                        var y = ins[j];
                        if (fn.eh is not null && fn.eh.cell is not null && fn.eh.cell.TryGet(j, out var cell) && cell.Item1 == r) {
                            S.Add((j, cell.Item2));                        // (a cell of the compiler, taken out of the list)
                            continue;
                        }
                        if (y.mn == "ret") {
                            ok = r != "rax";
                            break;
                        }
                        if (y.mn == "call") {
                            ok = r is "rax" or "r10" or "r11";
                            break;
                        }
                        Lst<rcfn.Op> R = [.. y.ops.Where(o => o.k == "r" && o.reg == r || o.k == "m" && (r == o.@base || r == o.index))];
                        if (R.Count == 0) continue;
                        if (y.mn == "mov" && y.ops[0].k == "m" && y.ops[1].k == "r" && y.ops[1].reg == r && !(r == y.ops[0].@base || r == y.ops[0].index)) {
                            S.Add((j, fdiv(y.ops[1].w, 8)));
                            continue;
                        }
                        ok = y.ops[0].k == "r" && y.ops[0].reg == r && y.mn is "mov" or "lea" or "movzx" or "movsx" or "movsxd" &&
                            !any(y.ops.Cut(1), o => o.k == "r" && o.reg == r || o.k == "m" && (r == o.@base || r == o.index)) ||
                            y.mn == "xor" && R.Count == 2;
                        break;
                    }
                    if (S.Count == 1 && S[0].Item2 == 8 && r == shared) continue;       // the zero of another block
                    if (ok && S.Count > 0 && (S.Count == 1 && S[0].Item2 != 2 || all(S, t => t.Item2 == 1))) @out.Update(S);
                    else if (wide && zerolife(k, r, hands) is { Count: > 0 } L) {
                        long big = L.Count(t => t.Item2 >= 4), w2 = L.Count(t => t.Item2 == 2);
                        if (w2 > 0 || big > 1) continue;
                        if (big == 1 && halves(k, r) is { Count: > 0 } P) { foreach (long p in P) joinz.Add(p); continue; }
                        if (big == 0) @out.Update(L);
                        else if (L.Count == 1 || L.Where(t => t.Item2 >= 4).All(t => t.Item1 == L[0].Item1)) @out.Update(L.Where(t => t.Item2 >= 4));
                        else @out.Update(L.Where(t => t.Item2 == 1));
                    }
                }
            return @out;
        }
        /// <summary>stores of 8 bytes that were two of 4, one of them 0</summary>
        readonly Set<long> joinz = [];
        /// <summary>option zfar: the same over the whole life of the register.  {(instruction, size)} of the stores out of r = 0 made at k when nothing else reads it and no other value of r
        /// reaches one of them; null otherwise.  In rax at a return it is no result when the function hands nothing back</summary>
        Lst<(long, long)>? zerolife(long k, string r, bool hands) {
            Lst<(long, long)> S = []; Set<long> seen = []; Lst<long> todo = [k + 1];
            while (todo.Count > 0) {
                long j = todo.Pop();
                for (var b = B0[blk[min(j, ins.Count - 1)]]; ; j++) {
                    if (j >= b.end) {
                        foreach (long q in b.succ) if (seen.Add(q)) todo.Add(B0[q].start);
                        break;
                    }
                    var y = ins[j];
                    if (j == k) return null;
                    if (fn.eh is not null && fn.eh.cell is not null && fn.eh.cell.TryGet(j, out var cell) && cell.Item1 == r) { S.Add((j, cell.Item2)); continue; }      // a cell of the compiler
                    if (y.mn == "ret") { if (r == "rax" && hands) return null; break; }
                    if (y.mn == "mov" && y.ops[0].k == "m" && y.ops[1].k == "r" && y.ops[1].reg == r && !(r == y.ops[0].@base || r == y.ops[0].index)) {
                        S.Add((j, fdiv(y.ops[1].w, 8)));
                        continue;
                    }
                    if (y.mn == "call") { if (r is "rcx" or "rdx" or "r8" or "r9") return null; break; }
                    if (y.mn == "xor" && y.ops[0].k == "r" && y.ops[0].reg == r && y.ops[1].k == "r" && y.ops[1].reg == r) break;
                    if (reads(y).Has(r)) return null;
                    if (written(y).Contains(r)) break;
                }
            }
            foreach (var (s, _) in S) {                                    // a store in a loop the zero stands in front of: its uses weigh more, one is enough
                Set<long> round = []; Lst<long> next_ = [.. B0[blk[s]].succ];
                while (next_.Count > 0) {
                    long q = next_.Pop();
                    if (q == blk[s]) return null;
                    if (q != blk[k] && round.Add(q)) next_.Extend(B0[q].succ);
                }
            }
            foreach (var (s, _) in S) {                                    // every way back from the store ends at k
                Set<long> back = []; Lst<(long, long)> ways = [(blk[s], s - 1)];
                while (ways.Count > 0) {
                    var (i, j) = ways.Pop();
                    while (j >= B0[i].start && !written(ins[j]).Contains(r)) j--;
                    if (j >= B0[i].start) { if (j != k) return null; continue; }
                    if (B0[i].pred.Count == 0) return null;
                    foreach (long q in B0[i].pred) if (back.Add(q)) ways.Add((q, B0[q].end - 1));
                }
            }
            return [.. S.OrderBy(t => t.Item1)];
        }
        /// <summary>8-byte stores of a constant whose upper half is 0 in the block of the zero k and behind it: PpSsaCombineStores 1007de40 made them of `a = C; b = 0;`, that 0 is the
        /// second user the register needs (probes A4.cpp f4_, f5, f6)</summary>
        Lst<long> halves(long k, string r) => [.. range(k + 1, B0[blk[k]].end).Where(j => ins[j] is { mn: "mov" } y && y.ops[0].k == "m" && y.ops[0].w == 64 && y.ops[1].k == "i" && y.ops[1].val > 0 && y.ops[1].val < 1L << 31)];
        /// <summary>is a part of the own place at o written by itself?  `T x = T(); x.a = ..;`: the whole was cleared in front of it (option zpart)</summary>
        bool inpart(long o, long n) => any(sts(), s => s.kind == "store" && s.dn is { op: "m" } m && m.mem.so is long p && o <= p && p < o + n && m.T.n < n && m.a[0] is null && m.a[1] is null);
        // rclow.py:4373
        public void cleared() {
            clears = 0;
            if (mcpy.Count > 0)
                foreach (var i in order) {
                    var S = B[i].S;
                    foreach (var s in list(S)) {
                        if (!mcpy.Has(s.k) || s.kind is not ("eff" or "ret") || s.e is not { op: "call", a: { Count: >= 3 } A } || A[2]!.op != "c") continue;
                        var n = new N("in", A.Cut(null, 3), (8, 0), "memcpy");
                        if (s.kind == "eff") { s.e = n; continue; }
                        S.Insert(S.Index(s), new St("eff", default, n, s.k));     // `jmp memcpy`: the way through the loop leaves its counter in rax, nothing is handed back
                        s.e = null;
                    }
                }
            if (opts.Get("mset") == "0") return;
            var Z = zerostores();
            if (joinz.Count > 0)
                foreach (long i in order)
                    B[i].S = [.. B[i].S.SelectMany(s => {
                        if (s.kind != "store" || !joinz.Has(s.k) || s.x == "vol" || s.dn is not { op: "m" } m || m.T.n != 8 || s.e is not { op: "c" } e || m.a[1] is not null) return (Lst<St>)[s];
                        var (sc, d, va, so) = m.mem;
                        return [.. new long[] { 0, 1 }.Select(j => new St("store", Val.Of(new N("m", m.a.Select(y => y?.copy()), (m.T.c, 4),
                            so is not null ? new Mem(sc, d, va, so + 4 * j) : Py.on(va) ? new Mem(sc, d, va + 4 * j, so) : new Mem(sc, d + 4 * j, va, so))), new N("c", null, (e.T.c, 4), j == 0 ? e.x : 0), s.k, s.x))];
                    })];
            if (Z.Count > 0)
                foreach (var s in sts()) {
                    long? n = Z.TryGet(s.k, out long z) ? z : null;
                    if (s.kind != "store" || n is null || s.x == "vol" || s.e!.op != "c" || Py.on(s.e.x) || s.dn.T.n != n ||
                        s.dn.op != "m" || s.dn.mem.so is long o && (wonly.Has(o) || !seen(o)) && !(opts.Get("zpart") != "0" && !wonly.Has(o) && inpart(o, s.dn.T.n))) continue;
                    var a = s.dn.mem.so is null ? address(new N("ea", s.dn.a, (0, 8), s.dn.x)) : new N("sa", null, (1, 8), s.dn.mem.so);
                    (s.kind, s.e, s.d) = ("eff", new N("in", [a, C(0, 4), C(n.Value, 8)], (8, 0), "memset"), default);
                    clears += 1;
                }
        }
        /// <summary>two places compared for equality: `==` keeps the left one in memory and loads the right one (`mov r, [B]; cmp [A], r`).
        /// The pieces of a memcmp with a constant length (CgiMemcmpUnroll 1014f260, at most three, 8 / 4 / 2 / 1 bytes) load the
        /// left one instead: `mov r, [A]; cmp r, [B]`, r a temporary nobody else reads</summary>
        // rclow.py:4388
        public void compared() {
            memcmps = 0;
            if (opts.Get("mcmp") == "0") return;
            foreach (var s in sts())
                if (s.k < ins.Count)
                    foreach (var n in s.nodes()) {
                        if (n.op != "cmp" || n.i is not (1 or 2) || n.a[0]!.op != "m" || n.a[1]!.op != "m" || n.T.c == 5 ||
                            n.a[0]!.T.n != n.a[1]!.T.n || n.a[0]!.T.c == 5 || n.a[0]!.T.n is not (1 or 2 or 4 or 8)) continue;
                        var b = B0[blk[s.k]];
                        long? c = next(range(min(s.k, b.end - 1), b.start - 1, -1).Where(k => ins[k].mn == "cmp").Select(k => (long?)k), null);
                        if (c is null || ins[c.Value].ops[0].k != "r" || ins[c.Value].ops[1].k != "m" || ins[c.Value].ops[0].w != 8 * n.a[0]!.T.n) continue;
                        Lst<N?> A = [.. n.a.Select(m => m!.mem.so is null ? address(new N("ea", m.a, (0, 8), m.x)) :
                            m.a[1] is null ? new N("sa", null, (1, 8), m.mem.so) : new N("ea", m.a, (1, 8), m.x))];
                        n.set(new N("cmp", [new N("in", A + [C(n.a[0]!.T.n, 8)], (1, 4), "memcmp"), C(0, 4)], (1, 4), n.x));
                        memcmps += 1;
                    }
        }
        /// <summary>a signed shift by a constant compared with 0 that is still a shift: the source compared it as a number without sign, `(u8)(p - q &gt;&gt; 1) &gt; 0`.  In the second OptFuncExpr 100a74b0 Factoring 100ae870
        /// (FactConst 100af4d0) makes `x &gt;&gt; c != 0` into `(x &amp; -1 &lt;&lt; c) != 0` (`test x, -2`); under `==` and `!=` a change of the sign is gone by then, under an unsigned `&gt;` or `&lt;=` it stands between the
        /// compare and the shift, and the operand of the compare is no shift.  So `sar; je` never comes from `==` or `!=` when nobody else reads the value (rc_passes 102.43; RC_SARZ=0)</summary>
        // probes: one source per pair of signs, relation, width and count, rc_passes 102.43
        public void shiftzero() {
            if (!SARZ || opts.Get("sarz") == "0") return;
            static bool sar(N? e) => e is { op: "b", T: { c: 1 } } && e.i == SHR && e.a[1]!.op == "c";
            foreach (var s in sts())
                foreach (var n in s.nodes()) {
                    if (n.op != "cmp" || n.i is not (1 or 2) || n.T.c == 5 || n.a[1] is not { op: "c" } z || (Int)z.x != 0) continue;
                    var v = n.a[0]!;
                    while (v.op == "cv" && v.a[0]!.T.c != 5 && v.a[0]!.T.n == v.T.n) v = v.a[0]!;
                    if (v.T.n != n.T.n || !sar(v) && !(v.op == "r" && v.isi && dfnof(v.i) is { Count: 1 } D && useof(v.i).Count == 1 && D[0].Item3 is { kind: "def" } d && sar(d.e) && d.e!.T.n == n.T.n)) continue;
                    n.set(new N("cmp", [n.a[0], new N("c", null, (2, n.T.n), 0)], (2, n.T.n), n.i == 2 ? 4 : 5));
                }
        }
        static readonly bool SARZ = env("RC_SARZ") != "0";
        /// <summary>is the address of the own object at o taken somewhere?</summary>
        // rclow.py:4411
        public bool seen(long o) => any(sts(), s => any(s.nodes(), n => n.op == "sa" && n.i == o));
        /// <summary>how many low bits of an integer value can be set, as SizeOpt knows it: operations of the statement itself and
        /// temporaries made in the same block</summary>
        // rclow.py:4415
        public long topbits(N n, long i, long p, long depth = 0) {
            long full = 8 * n.T.n;
            if (n.op == "c") return (Int)n.x >= 0 ? bitlen((Int)n.x) : full;
            if (n.op == "bool") return 1;
            if (n.op == "cv" && n.a[0]!.T.c == 2 && n.a[0]!.T.n < n.T.n) return topbits(n.a[0]!, i, p, depth + 1);
            if (n.op == "b" && n.i == AND) return min(n.a.Select(q => topbits(q!, i, p, depth + 1)));
            if (n.op == "b" && (n.i == OR || n.i == XOR)) return max(n.a.Select(q => topbits(q!, i, p, depth + 1)));
            if (n.op == "b" && n.i == SHR && n.T.c == 2 && n.a[1]!.op == "c") return max(topbits(n.a[0]!, i, p, depth + 1) - n.a[1]!.i, 1);
            if (n.op == "r" && depth < 4) {
                var D = dfnof(n.i);
                if (D.Count == 1 && D[0].Item1 == i && D[0].Item2 < p && D[0].Item3.e!.T.n == n.T.n) return topbits(D[0].Item3.e!, i, D[0].Item2, depth + 1);
            }
            return full;
        }
        /// <summary>a compare of bytes whose operand was made as 4 bytes: SzoResizeCmp 10142bc0 cuts the compare down when both sides have no
        /// more than 7 bits (8 for == != and the unsigned relations: SzoUnsignedCC 101aa370), while the operation that made the value keeps its width
        /// (SmdResizeWorthIt 10142330: an `and` is cut only in front of a compare with 0 or with a power of two that is not its mask)</summary>
        // rclow.py:4437
        public void squeezed() {
            squeezes = 0;
            if (opts.Get("sqz") == "0") return;
            foreach (long i in order)
                foreach (var (p, s) in enumerate(B[i].S))
                    foreach (var n in s.nodes()) {
                        if (n.op != "cmp" || n.T.c == 5 || n.T.n != 1) continue;
                        long top = n.T.c == 1 && !(n.i is 1 or 2) ? 7 : 8; Lst<(long v, N? q)?> W = []; Lst<St> own = [];
                        foreach (var q in n.a) {
                            if (q!.op == "c") {
                                long v = (long)((Int)q.x & 255);
                                W.Add(bitlen(v) <= top ? (v, null) : null);
                            } else if (q.op == "cv" && q.a[0]!.T.c is 0 or 1 or 2 && q.a[0]!.T.n is 4 or 8 && topbits(q.a[0]!, i, p) <= top) W.Add((0, q.a[0]));
                            // `mov eax,[m]; and al,K; cmp al,P`: here the `and` was cut as well (one reader, a compare with 0 or with a single bit that is not K), the load was not: the place has 4 bytes
                            else if (q.op == "b" && q.i == AND && q.T.n == 1 && n.i is 1 or 2 && q.a[1] is { op: "c" } K && q.a[0] is { op: "cv" } low && low.a[0] is { op: "m" } M4 && M4.T.n == 4 && M4.T.c != 5 &&
                                     n.a.FirstOrDefault(z => z!.op == "c") is { } P && ((Int)P.x & 255) is var pv && ((long)pv & ((long)pv - 1)) == 0 && pv != ((Int)K.x & 255))
                                W.Add((0, B(AND, M4, C((Int)K.x & 255, 4), 4)));
                            // the value in a variable of its own, cut to the byte this compare reads
                            else if (q.op == "r" && q.T.n == 1 && dfnof(q.i) is { Count: 1 } D && D[0].Item1 == i && D[0].Item2 < p && D[0].Item3 is { kind: "def", e: { op: "cv" } } d && d.e.a[0]!.T.c is 0 or 1 or 2 &&
                                     d.e.a[0]!.T.n is 4 or 8 && topbits(d.e.a[0]!, i, D[0].Item2) <= top && sts().Sum(t => t.nodes().Count(x => x.op == "r" && x.i == q.i)) == 1) {
                                var wide = q.copy(); wide.T = d.e.a[0]!.T; own.Add(d); W.Add((0, wide));
                            }
                            else W.Add(null);
                        }
                        if (any(W, q => q is null) || all(W, q => q!.Value.q is null) || set(W.Where(q => q!.Value.q is not null).Select(q => q!.Value.q!.T.n)).Count > 1) continue;
                        long z = next(W.Where(q => q!.Value.q is not null).Select(q => q!.Value.q!.T.n));
                        foreach (var d in own) { d.e = d.e!.a[0]; size[d.dw] = d.e!.T.n; }
                        n.a = [.. W.Select(t => t!.Value.q is null ? new N("c", null, (n.T.c, z), t.Value.v) : t.Value.q)];
                        n.T = (n.T.c, z);
                        squeezes += 1;
                    }
        }
        /// <summary>`mov eax,[m]; shr rax,n` (also `sar`, `bt rax,n`), of which only bits below 32 are read: the place has 8 bytes.  The size pass reads a memory operand narrower, but never cuts an 8-byte shift to 4
        /// (SmdResizeWorthIt 10142330: of 8 bytes to 4 only add, sub, mul, and, or, xor and moves); the shift of a 4-byte place that was widened is `shr eax,n` (probes shr2.cpp, shr3.cpp: 13 spellings each).
        /// Option wfld</summary>
        public void widefields() {
            if (opts.Get("wfld") == "0") return;
            static bool low(N q) => q.op == "cv" && q.T.n == 8 && q.T.c != 5 && q.a[0] is { op: "m" } m && m.T.n == 4 && m.T.c != 5 && (q.T.c == 2 || m.T.c == 2);
            static void open(N q, long c) { var m = q.a[0]!.copy(); m.T = (c == 1 ? 1 : 2, 8); q.set(m); }
            foreach (var s in sts())
                foreach (var n in s.nodes().ToLst()) {
                    if (n.op == "b" && n.i == AND && n.T.n == 8 && n.a[1]!.op == "c" && bitlen((long)((Int)n.a[1]!.x & 0x7fffffffffffffff)) <= 32 && low(n.a[0]!) && ins[s.k].mn != "call") { open(n.a[0]!, 2); continue; }
                    long have = n.op == "cv" && n.T.c != 5 ? n.T.n * 8 : n.op == "b" && n.i == AND && n.a[1]!.op == "c" ? bitlen((long)((Int)n.a[1]!.x & 0x7fffffffffffffff)) : 99;
                    if (have <= 32 && n.a[0] is { op: "b" } h && h.i == SHR && h.T.n == 8 && h.a[1]!.op == "c" && h.a[1]!.i + have <= 32 && low(h.a[0]!)) open(h.a[0]!, h.T.c);
                }
        }
        /// <summary>`xor eax,eax; cmp ..; setcc al; ret`: the register is cleared for a result that is widened to int (`return a == b`
        /// in C++ is made as int); a byte result has no use for it.  The text writes the way over int down.
        /// Option `ret4`: QuesTrySetCCPattern 10045940 (L149, L201-205) makes the zero for every result wider than a byte, `return a == b` of a bool function
        /// too; LgoDeadCode 1007bb90 takes it out again when nobody needs it. A bool function with ONE return reads al alone at its exit: no zero is left
        /// there. So a zero that is still there, that the comparison does not read, in a function of one return: the result has 4 bytes.  With several
        /// returns the zero stays in a bool function too (probes zero2.cpp, zero3.cpp)</summary>
        // rclow.py:4465
        public void widened() {
            wides = wide4s = 0;
            if (opts.Get("wide") == "0") return;
            long n = sts().Count(s => s.kind == "ret");
            foreach (var s in sts()) {
                if (s.kind != "ret" || s.e is null || s.e.T.n != 1) continue;
                var e = s.e;
                while (e.op is "cv" or "bits" && e.a[0]!.T.n == 1) e = e.a[0]!;
                if (e.op is not ("bool" or "cmp")) continue;
                long k = s.k - 1, st = 0; bool read = false;
                while (k >= B0[blk[s.k]].start && st < 3) {
                    var x = ins[k];
                    var o = x.ops.Count > 0 ? x.ops[0] : null;
                    if (x.mn == "call") break;
                    if (o is not null && o.k == "r" && o.reg == "rax") {
                        if (st == 0 && x.mn.StartsWith("set", StringComparison.Ordinal)) st = 1;
                        else if (st == 1) st = x.mn == "xor" && x.ops[1].k == "r" && x.ops[1].reg == "rax" ? 3 : 4;
                        else if (st == 0) break;
                    }
                    if (st == 1 && !x.mn.StartsWith("set", StringComparison.Ordinal)) read |= reads(x).Has("rax");
                    k -= 1;
                }
                if (st == 3 && n == 1 && !read && ret is (0, 0) && opts.Get("ret4") != "0") {
                    s.e = new N("cv", [s.e], (1, 4));
                    ret = (1, 4);
                    wide4s += 1;
                } else if (st == 3) {
                    s.e = new N("cv", [new N("cv", [s.e], (1, 4))], (s.e.T.c != 0 ? s.e.T.c : 2, 1));        // (the text gets the type bool: rckeep.truth)
                    wides += 1;
                }
            }
        }
        /// <summary>twice: `setcc r8; test r8,r8; jcc`.  A relation kept in a variable that is only tested is put into the test by GoptSingleUseCopyProp 1010c770
        /// (a definition whose only use it reaches and that is the only one to reach it; at a block with more than one way in, or none, every candidate without exactly one of
        /// each so far is given up) and the two compares become one jump.  Still two in the bytes: the variable had another use or definition at that point, which went later
        /// when a way on which its value is known was led past a second test (GoptConstantFoldCompareBlk 101119f0): the bool out of an inlined function, tested there
        /// and by the caller, or set to false on an early way.  Or its address was taken (`aref`, rcclean.cs, asked first; the same bytes unless a volatile access follows, which
        /// proves this form, or a way in front knows the relation).  Written as the relation in a variable with a second reader</summary>
        void retested(Lst<St> S) {
            if (opts.Get("twice") == "0" || S.Count == 0 || S[-1] is not { kind: "br" } s || s.e!.op != "cmp" || s.e.i > 2) return;
            var (e, z) = (s.e.a[0]!, s.e.a[1]!); long n = e.T.n;
            if (!(e.op == "bool" && n == 1 || e.op == "cv" && e.a[0]!.op == "bool" && n == 4 && e.T.c is 1 or 2) || z.op != "c" || (Int)z.x != 0) return;
            long w = @new((2, n));
            N v() => new("r", null, (2, n), w);
            S.Insert(S.Count - 1, new St("def", w, e, s.k));
            S.Insert(S.Count - 1, new St("def", w, new N("sel", [new N("cmp", [v(), C(0, n)], (2, n), 2), v(), v()], (2, n)), s.k));
            s.e = new N("cmp", [v(), C(0, n)], (2, n), s.e.i);
            held += 1;
        }
        /// <summary>`or rax,rcx; and eax,15`: OptPushShortConvert 1004c6a0 pushes a narrowing conversion that stands over add, sub, mul, and, or, xor or shl into the operands: `(s4)(a | b) &amp; 15` is
        /// `or eax,ecx`.  So an operation of 8 bytes under an `and` of 4 bytes belongs to an `and` of 8 bytes, whose constant below 2^31 is written in 32 bits.  Written so where nothing narrows the
        /// result again: under a widening conversion (an index), handed back, and in a masked variable (unread) with its compare</summary>
        void and8() {
            if (opts.Get("and8") == "0") return;
            N? wide(N? n) => n is { op: "b", T: { n: 4 } } && n.i == AND && n.a[1] is { op: "c" } k && (Int)k.x >= 0 && (Int)k.x < shl(1, 31) && n.a[0] is { op: "cv", T: { n: 4 } } v &&
                v.a[0] is { op: "b", T: { n: 8 } } b && b.i is ADD or SUB or MUL or AND or OR or XOR or SHL ? B(AND, v.a[0]!, C((Int)n.a[1]!.x, 8), 8, v.a[0]!.T.c) : null;
            foreach (var s in sts()) {
                foreach (var t in s.trees()) foreach (var n in list(t.walk())) if (n.op == "cv" && n.T.n == 8 && wide(n.a[0]) is N w) { n.set(w); and8s += 1; }
                if (s.kind == "ret" && wide(s.e) is N r) { s.e = new N("cv", [r], s.e!.T); and8s += 1; }
                if (s.kind == "def" && masked.Has(s.dw) && wide(s.e) is N d && useof(s.dw) is { Count: 1 } U && U[0].Item3 is { kind: "br" } q && q.e is { op: "cmp" } g && g.a[1]!.op == "c" && ReferenceEquals(g.a[0], U[0].Item4)) {
                    s.e = d; size[s.dw] = 8;
                    g.a[0]!.T = (g.a[0]!.T.c, 8); g.a[1] = C((Int)g.a[1]!.x, 8); g.T = (g.T.c, 8);
                    and8s += 1;
                }
            }
        }
        /// <summary>a second reader for the variables that keep an address: `v = v ? v : v` (28.2)</summary>
        // rclow.py:4498
        public void hold() {
            held = 0;
            and8();
            if (Py.on(masked)) {
                bool? skipped = (string)opts.Get("msk", "") == "hold" ? true : gap();
                if (skipped != true && opts.Get("msk", "") != "late")
                    foreach (long i in order)
                        if (B[i].S is { Count: > 2 } M && M[-2] is { kind: "def" } s && masked.Has(s.dw) && early(i)) { twob.Remove(s.dw); masked.Remove(s.dw); earlies += 1; }
                if (earlies > 0) scan();
                foreach (long i in order.Copy())
                    if (B[i].S is { Count: > 1 } M && M[-2] is { kind: "def" } s && masked.Has(s.dw) && skipped != true && twoarms(i)) {
                        twob.Remove(s.dw);
                        armed += 1;
                    }
                if (skipped == false) twob = twob - masked;                              // no variable was left in memory: no second reader in the same block
                if (armed > 0) scan();
            }
            foreach (long i in order) {
                var S = B[i].S;
                retested(S);
                for (long p = S.Count - 1; p >= 0; p--) {
                    var s = S[p];
                    if (s.kind == "def" && (unf.Has(s.dw) || twob.Has(s.dw)) && dfnof(s.dw).Count == 1 && useof(s.dw).Count == 1) {
                        N v() => new("r", null, s.e!.T, s.d);
                        long g = twob.Has(s.dw) ? s.e!.T.n : 8;
                        S.Insert(p + 1, new St("def", s.d, new N("sel", [new N("cmp", [v(), C(0, g)], (2, g), 2), v(), v()], s.e!.T), s.k));
                        held += 1;
                    }
                }
            }
        }
        /// <summary>do the saved registers skip a home cell (MdmUsesOneParamHomeLocation 1008fc00)?  None: none is saved there</summary>
        bool? gap() {
            var S = saves.Where(o => 8 <= o && o < 0x28).ToLst();
            if (!Py.on(S)) return null;
            var U = set((slots | homed | saves | set(objs)).Select(o => fdiv(o, 8) * 8));
            return any(new long[] { 8, 16, 24, 32 }, c => c < max(S) && !U.Has(c));
        }
        /// <summary>block i ends with `v = x &amp; C; if (v ==/!= 0)`, where x is a load further up in the block that something in between keeps from its reader: the source
        /// worked the mask out where the load stands, `v = [m] &amp; C; [p] = ..; if (v)`.  One definition and one use, but GoptSingleUseCopyPropLegal 1009b880 moves a value only
        /// over instructions that touch none of its sources (ItfMovableInRange 100dd090): v stays a variable, the compare is `test v,v`, and PpSsaTest 1007ff90
        /// drops that and brings the `and` down in front of the jump.  No second reader, no home cell</summary>
        bool early(long i) {
            var S = B[i].S; var s = S[-2]; var x = s.e!.a[0]!; long p = S.Count - 2;
            while (x.op == "cv" && x.a[0]!.T.n == x.T.n && x.a[0]!.T.c != 5) x = x.a[0]!;
            if (s.e.a[1]!.op != "c" || x.op != "r" || x.T.n != s.e.T.n || pweb.Contains(x.i) || dfnof(x.i).Count != 1 || useof(x.i).Count != 1 || dfnof(s.dw).Count != 1) return false;
            var (j, q, d) = dfnof(x.i)[0];
            if (j != i || d.kind != "def" || d.e is null || d.e.T.n != s.e.T.n || d.e.T.c == 5 || effect(d.e) || stays_put(d, i, q, s, i, p)) return false;
            (d.e, d.d) = (B(AND, d.e, s.e.a[1]!.copy(), s.e.T.n, s.e.T.c), s.d);
            S.RemoveAt((int)p);
            return true;
        }
        /// <summary>block i ends with `v = E; if (v ==/!= 0)` and hangs on a test that goes past it to one of the same two places: v had a value on that way
        /// too, `if (g) v = E; else v = 0; if (v == 0) ..` (1 where the way is the one of a value that is not 0), and the jump over the known value came
        /// from the jump threading.  The two definitions keep the mask out of its compare (GoptSingleUseCopyProp 1010c770 takes one definition only), and
        /// the arm puts definition and compare into two blocks, so that v gets a register.  In ONE block (`v = 0; if (g) v = E;`, `v = v ? v : v`) the
        /// compare reads the temporary, `mov v, r` is left as a dead store until StackPacking 10091a70, and v takes a home cell: the register
        /// saves skip it (MdmUsesOneParamHomeLocation 1008fc00)</summary>
        bool twoarms(long i) {
            var b = B[i]; var (s, t) = (b.S[-2], b.S[-1]);
            if (t.kind != "br" || t.e!.op != "cmp" || t.e.i is not (1 or 2) || t.e.a[1]!.op != "c" || (Int)t.e.a[1]!.x != 0 || dfnof(s.dw).Count != 1 ||
                useof(s.dw).Count != 1 || b.pred.Count != 1 || b.next is not long n || (long)t.x == n) return false;
            long q = b.pred[0]; var p = B[q];
            if (q == i || p.S.Count == 0 || p.S[-1].kind != "br" || p.S.Count(x => x.kind is "br" or "sw") != 1 || p.next is not long f) return false;
            var g = p.S[-1]; long T = (long)t.x, X = (long)g.x == i ? f : (long)g.x;
            if (X == i || X != T && X != n) return false;
            var k = C(X == T == (t.e.i == 1) ? 0 : 1, s.e!.T.n);
            if (b.S.Count == 2 && g.e!.op == "cmp" && g.e.T.c != 5) {                    // nothing else in the arm: a choice
                p.S[-1] = new St("def", s.d, new N("sel", [(long)g.x == i ? g.e : new N("cmp", g.e.a, g.e.T, INV[g.e.i]), s.e, k], s.e.T), s.k);
                p.S.Add(t);
                p.next = n;
                foreach (long y in new[] { T, n }) B[y].pred = once(B[y].pred.Select(x => x == i ? q : x));
                p.succ = goes(q);
                order.Remove(i);
                B.Del(i);
                return true;
            }
            var (z, j) = (new Blk(nid), new Blk(nid + 1));
            nid += 2;
            (z.S, z.succ, z.pred, z.term, z.next) = ([new St("def", s.d, k, s.k)], [j.id], [q], "fall", j.id);
            (j.S, j.pred, j.term, j.next) = ([t], [i, z.id], b.term, n);
            (B[z.id], B[j.id]) = (z, j);
            order.Insert(order.Index(i) + 1, z.id);
            order.Insert(order.Index(z.id) + 1, j.id);
            b.S.Pop();
            (b.succ, b.term, b.next) = ([j.id], "fall", j.id);
            if ((long)g.x == X) g.x = z.id; else p.next = z.id;
            foreach (long y in new[] { T, n }) B[y].pred = once(B[y].pred.Where(x => x != q || y != X).Select(x => x == i ? j.id : x));
            (p.succ, j.succ) = (goes(q), goes(j.id));
            return true;
        }
        /// <summary>`cdq; xor eax,edx; sub eax,edx` (`cqo` with 8 bytes): CgiAbs 101ad480 writes these three for the intrinsics 0xf and 0x32f, that is abs(x), _abs64(x) and `x < 0 ? -x : x`, which
        /// MscQuestionToAbs 1018ed30 makes into them.  `(x ^ (x >> 31)) - (x >> 31)` written out keeps its shift: `sar r,31`.  So the mask must come from cdq / cqo</summary>
        // probe: runs/low/claude/pr/B_c6.cpp a1 to a6
        public bool absolute() {
            if (opts.Get("abs") == "0") return false;
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes()) {
                        if (n.op != "b" || n.i != SUB || n.a[0]!.op != "b" || n.a[0]!.i != XOR || n.a[1]!.op != "r" || n.T.n is not (4 or 8)) continue;
                        var (x, m) = (n.a[0]!, n.a[1]!);
                        var D = dfnof(m.i);
                        if (D.Count != 1 || pweb.Contains(m.i) || D[0].Item3 is not { kind: "def" } d || ins[d.k].mn is not ("cdq" or "cqo") || useof(m.i).Count != 2) continue;
                        N? v = x.a[0]!.op == "r" && x.a[0]!.i == m.i ? x.a[1] : x.a[1]!.op == "r" && x.a[1]!.i == m.i ? x.a[0] : null;
                        if (v is null || d.e! is not { op: "b" } sh || sh.i != SHR || sh.T.n != n.T.n || !(sh.a[0]! is { op: "r" } z ? v.op == "r" && z.i == v.i : v.op != "r" && like(sh.a[0]!, v))) continue;
                        n.set(new N("in", [v], (1, n.T.n), n.T.n == 8 ? "_abs64" : "abs"));
                        B[D[0].Item1].S = [.. B[D[0].Item1].S.Where(q => !ReferenceEquals(q, d))];
                        absd += 1;
                        return true;
                    }
            return false;
        }
        /// <summary>the same expression, the class of its top aside</summary>
        static bool like(N a, N b) => a.op == b.op && Equals(a.x, b.x) && a.T.n == b.T.n && a.a.Count == b.a.Count && a.a.Zip(b.a).All(q => repr(q.Item1!) == repr(q.Item2!));
        /// <summary>how many absolute values were read (`absolute`)</summary>
        public long absd;
        /// <summary>the comparison goes to the jumps and choices that read it, operands in memory first into a variable</summary>
        // rclow.py:4513
        public bool flagfold() {
            foreach (var (w, D) in list(dfn.Items)) {
                if (D[0].Item3.e!.op != "fl") continue;
                if (D.Count > 1) throw new rcfn.Unsupported("flags from two places" + (env("RC_SAY") is null ? "" : " " + string.Join(" ", D.Select(d => d.Item3 is null ? "?" : Py.x(ins[d.Item3.k].addr))) + " read at " + string.Join(" ", sts().Where(q => q.nodes().Any(n => n.op == "r" && n.i == w)).Select(q => Py.x(ins[q.k].addr) + ":" + q.kind))));
                var (i, p, s) = D[0];
                var U = useof(w);
                foreach (var u in U) {
                    var S = B[i].S;
                    long? j = u.Item1 == i ? next(range(S.Count).Where(j => ReferenceEquals(S[j], u.Item3)).Select(j => (long?)j), null) : null;
                    if (U.Count == 1 && j is not null && moves(s.e!, S, p, j.Value)) continue;
                    keep(s, i);
                    break;
                }
                foreach (var u in U) {
                    u.Item4.set(s.e!.copy());
                    foreach (var t in u.Item3.trees()) tidy(t);
                }
                drop(s);
                return true;
            }
            return false;
        }
        /// <summary>operands of the comparison s that may change before it is read get variables of their own</summary>
        // rclow.py:4537
        public void keep(St s, long i) {
            foreach (var n in s.e!.a) {
                if (n!.op is "c" or "f" or "ga" or "sa" or "fn" || n.op == "r" && dfnof(n.i).Count + (pweb.Contains(n.i) ? 1 : 0) <= 1) continue;
                long w = @new(n.T);
                var S = B[i].S;
                S.Insert(S.Index(s), new St("def", w, n.copy(), s.k));
                n.set(new N("r", null, n.T, w));
            }
        }
        // rclow.py:4547
        public long @new(Ty T) {
            long w = max(size) + 1;
            (size[w], cls[w], W[w]) = (T.n, T.c, []);
            return w;
        }
        // rclow.py:4552
        /// <summary>the most rounds settle() needed to come to rest; 0 when it ran to its end without</summary>
        internal long turnsmost;
        public void settle() {
            _loop = new();
            long top = max(2000, 4 * B.Values.Sum(b => (long)b.S.Count));       // every round removes or replaces something; 2000 is too few above 8 KB
            for (long _ = 0; _ <= top; _++) {
                if (_ == top) { if (env("RC_SETTLELOG") is { } to) lock (typeof(Lift)) System.IO.File.AppendAllText(to, $"0x{va:x} {top}\n"); break; }
                scan();
                if (dead()) continue;
                if (through() || steady()) continue;
                if (late && (consts() || readdress())) continue;
                if (opts.Get("back") != "0" && back()) {
                    backs += 1;
                    continue;
                }
                slotof();
                if (fold()) continue;
                if (flagfold()) continue;
                if (absolute()) continue;
                turnsmost = max(turnsmost, _); break;
            }
        }
        /// <summary>CgiAddPrefetchWForLockCmpXchg puts a prefetchw in front of a loop that loads a place and exchanges it</summary>
        // rclow.py:4572
        public void noprefetch() {
            var X = set(sts().SelectMany(s => s.nodes()).Where(n => n.op == "in" && n.s.StartsWith("_InterlockedCompareExchange", StringComparison.Ordinal)).Select(n => repr(n.a[0])));
            foreach (long i in order) B[i].S = [.. B[i].S.Where(s => !(s.kind == "eff" && s.e!.op == "in" && s.e.s == "_m_prefetchw" && X.Has(repr(s.e.a[0]))))];
        }
        /// <summary>multiplications that stand for x / C and x % C (MsSignedDivide, MsUnsignedDivide)</summary>
        // rclow.py:4581
        public void divs() {
            // (x, multiplier, signed) of the high half of a multiplication by a constant
            (N, Int, bool)? high(N n, Dict<long, St> one) {
                if (n.op == "r" && one.Has(n.i)) n = one[n.i].e!;
                if (n.op == "in" && n.s == "mulhi")
                    foreach (var (m, x) in both(n))
                        if (m.op == "c") return (x, (Int)m.x, n.T.c == 1);
                return null;
            }

            (N, N)[] both(N n) => [(n.a[0]!, n.a[1]!), (n.a[1]!, n.a[0]!)];

            // (value, count) of a right shift; count 0: the value itself
            (N, long) shr(N n, long cls) {
                if (n.op == "b" && n.i == SHR && n.a[1]!.op == "c" && n.T.c == cls) return (n.a[0]!, n.a[1]!.i);
                return (n, 0);
            }

            // signed quotient before the sign is added -> (x, divisor)
            (N, long)? core(N n, Dict<long, St> one) {
                var (q, s) = shr(n, 1);
                var h = high(q, one); bool add = false; N? y = null;
                bool address = q is { op: "ea", mem: { va: null or 0, so: null, s: 0, d: 0 } } && q.a[0] is not null && q.a[1] is not null;       // x + high half as an address calculation (lea)
                if (h is null && (address || q.op == "b" && (q.i == ADD || q.i == SUB)))
                    foreach (var (a, b) in q.op == "b" && q.i == ADD || q.op == "ea" ? both(q) : [both(q)[0]]) {
                        h = high(a, one);
                        if (h is not null) {
                            (add, y) = (true, b);
                            break;
                        }
                    }
                if (h is null || !h.Value.Item3) return null;
                var (x, m, _) = h.Value;
                long bits = 8 * n.T.n;
                long M = sx(m, n.T.n);
                if (add && (rclow.bare(y!) != rclow.bare(x) || (address || q.i == ADD) != (M < 0))) return null;
                long? d = divisor(M, s, add, bits, true);
                return d is null ? null : (x, d.Value);
            }

            // the terms of a sum, address calculations included; what is added to the quotient takes part in the order of the sum, so the two halves of `q + sign` need not stand next to each other
            Lst<N> terms(N n) {
                if (n.op == "b" && n.i == ADD) return terms(n.a[0]!) + terms(n.a[1]!);
                if (n.op == "b" && n.i == SUB && n.a[1]!.op == "c" && n.T.c != 5) return terms(n.a[0]!) + [C(-(Int)n.a[1]!.x, n.T.n)];
                if (n is { op: "ea", mem: { va: null or 0, so: null, s: 0 } } && n.a[0] is not null && n.a[1] is not null) return terms(n.a[0]!) + terms(n.a[1]!) + (n.mem.d != 0 ? [C(n.mem.d, 8)] : new Lst<N>());
                return [n];
            }

            // signed: q + (q >> 31), other terms in the same sum
            bool signs(N n, Dict<long, St> one) {
                var L = terms(n);
                if (L.Count < 2) return false;
                foreach (var (j, b) in enumerate(L)) {
                    var (v, c) = shr(b, 2);
                    if (c != 8 * b.T.n - 1) continue;
                    foreach (var (i, a) in enumerate(L)) {
                        if (i == j || a.T.n != b.T.n || rclow.bare(v) != rclow.bare(a)) continue;
                        long? w = a.op == "r" && one.Has(a.i) && useof(a.i).Count == 2 ? a.i : null;
                        if (core(w is not null ? one[w.Value].e! : a, one) is not var (x, d)) continue;
                        var q = rclow.B(DIV, x.copy(), C(d, a.T.n), a.T.n, 1);
                        if (w is not null) {
                            one[w.Value].e = q;
                            q = a.copy();
                        }
                        N? all = null;
                        foreach (var (k, t) in enumerate(L)) if (k != j) all = all is null ? k == i ? q : t.copy() : rclow.B(ADD, all, k == i ? q : t.copy(), n.T.n);
                        n.set(all!);
                        return true;
                    }
                }
                return false;
            }

            bool step() {
                scan();
                Dict<long, St> one = new();
                foreach (var (w, D) in dfn.Items) if (D.Count == 1 && !pweb.Contains(w)) one[w] = D[0].Item3;
                foreach (var s in sts()) {
                    foreach (var n in s.nodes()) {
                        if ((n.op == "ea" || n.op == "b" && n.i is ADD or SUB) && signs(n, one)) return true;
                        if (n.op != "b") continue;
                        long bits = 8 * n.T.n;
                        var (v, c) = shr(n, 2);
                        if (n.i == SHR && n.T.c == 2 && v.op == "b" && v.i == ADD)      // unsigned, 33-bit multiplier
                            foreach (var (a, b) in both(v)) {
                                var (z, one_) = shr(a, 2);
                                var h = high(b, one);
                                if (h is null || h.Value.Item3 || one_ != 1 || z.op != "b" || z.i != SUB || rclow.bare(z.a[1]!) != rclow.bare(b) || rclow.bare(z.a[0]!) != rclow.bare(h.Value.Item1)) continue;
                                long? d = divisor(h.Value.Item2 & Py.mask(bits), c + 1, true, bits, false);
                                if (d is not null) {
                                    n.set(rclow.B(DIV, z.a[0]!.copy(), C(d.Value, n.T.n), n.T.n, 2));
                                    return true;
                                }
                            }
                        if (n.i == SUB && n.a[1]!.op == "b" && n.a[1]!.i == MUL)              // x - x / C * C
                            foreach (var (a, b) in both(n.a[1]!)) {
                                var q = a.op == "r" && one.Has(a.i) ? one[a.i].e! : a;
                                if (q.op == "b" && q.i == DIV && b.op == "c" && q.a[1]!.op == "c" && q.a[1]!.x == b.x && rclow.bare(q.a[0]!) == rclow.bare(n.a[0]!)) {
                                    n.set(rclow.B(REM, q.a[0]!.copy(), q.a[1]!.copy(), n.T.n, q.T.c));
                                    return true;
                                }
                            }
                    }
                    foreach (var n in s.nodes()) {                       // unsigned: high half, shifted or not
                        var (v, c) = shr(n, 2);
                        if (c > 0 && v.op == "r" && one.Has(v.i) && useof(v.i).Count == 1 && one[v.i].e is { op: "in" } e && e.s == "mulhi" && e.T.c == 2 && e.T.n == n.T.n &&
                            high(e, new()) is var (y, k, _) && divisor(k & Py.mask(8 * e.T.n), c, false, 8 * e.T.n, false) is long by) {     // the high half stands in a register of its own
                            one[v.i].e = rclow.B(DIV, y.copy(), C(by, e.T.n), e.T.n, 2);
                            n.set(v.copy());
                            return true;
                        }
                        if (v.op == "in" && v.s == "mulhi" && v.T.c == 2) {
                            if (high(v, new()) is not var (x, m, _) || ReferenceEquals(n, v) && shifted(s, v)) continue;
                            long? d = divisor(m & Py.mask(8 * v.T.n), c, false, 8 * v.T.n, false);
                            if (d is not null) {
                                n.set(rclow.B(DIV, x.copy(), C(d.Value, v.T.n), v.T.n, 2));
                                return true;
                            }
                        }
                    }
                }
                return false;
            }
            if (!any(sts(), s => any(s.nodes(), n => n.op == "in" && n.s == "mulhi"))) return;
            for (long _ = 0; _ < 200; _++) if (!step()) break;
            foreach (var s in sts().ToList()) foreach (var n in s.nodes().Where(n => n.op == "in" && n.s == "mulhi" && n.T.n == 4).ToList()) n.set(new N("cv", [B(SHR, B(MUL, new N("cv", [n.a[0]], (n.T.c, 8)), new N("cv", [n.a[1]], (n.T.c, 8)), 8, n.T.c), C(32, 4), 8, n.T.c)], n.T));       // no division: the high half of a product of 8 bytes
            settle();
        }
        /// <summary>whether the high half v is shifted right where it stands</summary>
        // rclow.py:4682  (types not seen at run time)
        public static bool shifted(St s, N v) => any(s.nodes(), n => n.op == "b" && n.i == SHR && ReferenceEquals(n.a[0], v));
        /// <summary>does the loop hold a change of the exception state?  LgFindTryInLoop 10197380 marks it, LgFindLoops 10072360 the loops
        /// around it as well: such a loop is not turned round (LgZtripTest1 100496c0) and gets no loop optimization
        /// (GoptOptimizeLoopHelper 1015c4c0: no code motion, no induction variables, no scalar replacement)</summary>
        // rclow.py:4687
        public bool barred(Set<long> body) => fn.eh is not null && any(body, y => any(B[y].S, t => t.kind == "eff" && t.e!.op == "call" && ((t.e.call.t ?? 0) & ~0xffL) == 0xe000));
        /// <summary>a place in memory that a loop reads and writes and that stood in a register R meanwhile (LoptScalarReplace 1015a0d0): a
        /// load in front of the loop, R wherever the place is read, and each store as `R = value; place = R` (it stays in the loop
        /// when something else there may read the place, otherwise it stands behind the loop).  The mark is the copy: the value is used
        /// on its own besides R, a variable of the source would be one register.  -> number of such places; how: "" those with the
        /// mark are places again, "1" all, "0" none</summary>
        // rclow.py:4693
        public long promoted(string how) {
            var (LP, _) = loops(order.ToDict(i => i, goes));
            long n = 0; Set<long> done = [];

            long root(long w) {
                for (long _ = 0; _ < 8; _++) {
                    var D = dfnof(w);
                    if (D.Count != 1 || D[0].Item3.kind != "def" || D[0].Item3.e!.op != "r" || D[0].Item3.e!.T.n != 8 ||
                        dfnof(D[0].Item3.e!.i).Count > (pweb.Contains(D[0].Item3.e!.i) ? 0 : 1)) break;
                    w = D[0].Item3.e!.i;
                }
                return w;
            }

            (Lst<long?> w, Val x, long n)? key(N m) {
                if (any(m.a, c => c is not null && c.op != "r")) return null;
                return ([.. m.a.Select(c => c is not null ? root(c.i) : (long?)null)], m.x, m.T.n);
            }

            N read(N m, Ty T) {
                var q = m.copy();
                q.T = T;
                return q;
            }
            foreach (var (h, L) in sorted(LP.Items, x => x.v.Count))
                foreach (long i in !barred(L) ? order.Where(i => L.Has(i)).ToLst() : [])
                    foreach (var s in B[i].S.Copy()) {
                        if (s.kind != "store" || s.e!.op != "r" || s.dn.op != "m" || s.e.T.n != s.dn.T.n || pweb.Contains(s.e.i) || done.Has(s.e.i)) continue;
                        long v = s.e.i; var m = s.dn; var k = key(s.dn);
                        if (k is null || any(k.Value.w, d => d is not null && any(L, j => any(B[j].S, x => x.kind == "def" && x.dw == d)))) continue;
                        var D = dfnof(v);
                        if (!any(D, t => !L.Has(t.Item1)) || !any(D, t => L.Has(t.Item1))) continue;
                        Lst<(long, St, St)> pair = []; bool ok = true;
                        foreach (var (j, p0, q) in D) {
                            var S = B[j].S;
                            if (!L.Has(j)) {                        // the load in front of the loop
                                ok &= q.kind == "def" && q.e!.op == "m" && key(q.e) == k;
                                continue;
                            }
                            long? z = next(range(p0 + 1, S.Count).Where(z => S[z].kind == "store" && S[z].e!.op == "r" && S[z].e!.i == v && key(S[z].dn) == k).Select(z => (long?)z), null);
                            ok &= z is not null && q.kind == "def" && !effect(q.e!) && !any(S.Cut(p0 + 1, z), t =>
                                t.kind == "store" && alias(t.dn, m) || t.e is not null && effect(t.e) || t.kind == "def" && t.dw == v);
                            if (!ok) break;
                            pair.Add((j, q, S[z!.Value]));
                        }
                        var mine = set(pair.Select(t => new Id(t.Item3)));
                        if (!ok || any(L, j => any(B[j].S, t => !mine.Has(new(t)) && (t.kind == "store" && alias(t.dn, m) || t.e is not null && effect(t.e))))) continue;
                        Dict<long, Lst<St>> back = new();
                        foreach (var (j, _, _) in pair) back[j] = B[j].S.Copy();
                        foreach (var (j, q, z) in pair) {                      // the scheduler put the store later: it stood right behind the copy
                            var S = B[j].S;
                            var (p0, p1) = (next(enumerate(S).Where(t => ReferenceEquals(t.x, q)).Select(t => t.i)), next(enumerate(S).Where(t => ReferenceEquals(t.x, z)).Select(t => t.i)));
                            if (!any(S.Cut(p0 + 1, p1), t => t.kind != "def" || any(z.dn.a, c => c is not null && c.i == t.dw) || any(t.nodes(), r => r.op == "m" && alias(r, m))))
                                B[j].S = S.Cut(null, p0 + 1) + [z] + S.Cut(p0 + 1, p1) + S.Cut(p1 + 1);
                        }
                        scan();
                        D = dfn[v];

                        void leave() {
                            foreach (var (j, S) in back.Items) B[j].S = S;
                            scan();
                        }
                        var gen = set(D.Where(t => !L.Has(t.Item1)).Select(t => new Id(t.Item3))) | mine;
                        var kill = set(pair.Select(t => new Id(t.Item2))) | set(sts().Where(t => !gen.Has(new(t)) && (
                            t.kind == "store" && alias(t.dn, m) || t.e is not null && effect(t.e))).Select(t => new Id(t)));
                        var same = holds(gen, kill);
                        // R itself: read as the place where both agree, between the copy and its store as the value
                        Lst<(long, long, St, N)> U = []; Dict<string, Lst<(long, long, St, N)>> late = new();
                        foreach (var (j, p0, t, r) in useof(v)) {
                            if (mine.Has(new(t)) && ReferenceEquals(r, t.e)) continue;
                            (same.Has((j, p0)) && r.T.n == m.T.n ? U : late.SetDefault("no", () => [])).Add((j, p0, t, r));
                        }
                        if (any(late.Get("no") ?? [], t => L.Has(t.Item1))) {
                            leave();
                            continue;
                        }
                        bool mark = false;
                        foreach (var (j, q, z) in pair)
                            if (q.e!.op == "r" && dfnof(q.e.i).Count == 1 && any(useof(q.e.i), t => !ReferenceEquals(t.Item3, q))) mark = true;
                        if (!mark && (how != "1" || U.Count == 0)) {
                            n += U.Count > 0 && how != "0" ? 1 : 0;
                            leave();
                            continue;
                        }
                        n += 1;
                        done.Add(v);
                        if (how == "0") {
                            leave();
                            continue;
                        }
                        foreach (var (j, q, z) in pair) {
                            if (q.e!.op == "r" && dfnof(q.e.i).Count == 1) {   // the value used on its own behind the store: the place read again
                                long x = q.e.i;
                                var w = holds([new(z)], kill | set(dfn[x].Select(t => new Id(t.Item3))) | (gen - [new(z)]));
                                foreach (var (j2, p2, t, r) in useof(x).Copy())
                                    if (!ReferenceEquals(t, q) && w.Has((j2, p2)) && r.T.n == m.T.n) r.set(read(m, r.T));
                            }
                            z.e = q.e;
                            B[j].S = [.. B[j].S.Where(t => !ReferenceEquals(t, q))];
                        }
                        foreach (var (_, _, _, r) in U) r.set(read(m, r.T));
                        if (late.Count == 0)
                            foreach (var (j, _, q) in D)
                                if (!L.Has(j)) B[j].S = [.. B[j].S.Where(t => !ReferenceEquals(t, q))];
                        scan();
                    }
            return n;
        }
        /// <summary>an own object's field or a global that stands in a register at a join, read again only at the end of the ways that
        /// may have changed it: the source reads it once, behind the join; the compiler uses the value the other ways still
        /// have and puts the reading on the changed ones.  Only for places with a name: what a pointer reaches is simply read
        /// again at the join (SSA partial availability; probe pre1, rc_passes 32.6)</summary>
        // rclow.py:4807
        public void partial() {
            static N? place(N e) {
                while (e.op is "cv" or "bits" or "unbits" && e.T.n == e.a[0]!.T.n) e = e.a[0]!;
                return e.op == "m" && e.a[0] is null && e.a[1] is null && (Py.on(e.mem.va) || e.mem.so is not null) ? e : null;
            }

            bool over(N a, N b) {
                if ((a.a[0] is null) != (b.a[0] is null)) {
                    var (q, m) = a.a[0] is null ? (a, b) : (b, a);
                    if (q.mem.so is not null && m.a[0]!.op == "r" && pweb.Contains(m.a[0]!.i) && !dfn.Has(m.a[0]!.i)) return false;   // a parameter never points to an own object
                }
                return alias(a, b);
            }
            bool again = true;
            while (again) {
                again = false;
                scan();
                foreach (long j in order) {
                    var P = once(B[j].pred.Where(p => B.Has(p)));
                    if (P.Count < 2) continue;
                    Dict<(long, string), Lst<(long, St, N)>> C = new();
                    foreach (long p in P) {
                        var S = B[p].S; Lst<St> busy = [];
                        if (B[p].succ.Count != 1) continue;
                        foreach (var t in reversed(S)) {
                            var m = t.kind == "def" ? place(t.e!) : null;
                            if (t.kind == "br") break;
                            if (m is not null && !any(busy, x => any(x.nodes(), n => n.op == "r" && n.i == t.dw)) &&
                                !any(busy, x => x.kind == "def" && x.dw == t.dw || x.kind == "store" && over(x.dn, m) || effect(x.e!)))
                                C.SetDefault((t.dw, repr(t.e)), () => []).Add((p, t, m));
                            busy.Add(t);
                            if (t.e is not null && effect(t.e)) break;
                        }
                    }
                    foreach (var ((v, _), L) in C.Items) {
                        var (m, e) = (L[0].Item3, L[0].Item2.e!);
                        Lst<long> rest = [.. P.Where(p => !any(L, x => x.Item1 == p))];
                        if (rest.Count == 0 || pweb.Contains(v)) continue;
                        Set<Id> gen = [], kill = [];
                        foreach (var t in sts())
                            if (t.kind == "def" && t.dw == v) {
                                var q = place(t.e!);
                                (q is not null && repr(t.e) == repr(e) ? gen : kill).Add(new(t));
                            } else if (t.kind == "store" && t.e!.op == "r" && t.e.i == v && repr(t.dn.x) == repr(m.x) && t.dn.a[0] is null && t.dn.a[1] is null && t.dn.T.n == m.T.n) gen.Add(new(t));
                            else if (t.kind == "store" && (t.dn.op != "m" || over(t.dn, m)) || t.e is not null && effect(t.e)) kill.Add(new(t));
                        var ok = holds(gen, kill, true);
                        if (any(rest, p => !ok.Has((p, B[p].S.Count)))) continue;
                        var @new = new St("def", v, e.copy(), L[0].Item2.k);
                        foreach (var (p, t, _) in L) B[p].S = [.. B[p].S.Where(x => !ReferenceEquals(x, t))];
                        B[j].S.Insert(0, @new);
                        scan();
                        var U = useof(v);
                        var stands = holds([new(@new)], set(dfn[v].Where(t => !ReferenceEquals(t.Item3, @new)).Select(t => new Id(t.Item3))));
                        Set<Id> may = []; Lst<(long, long)> work = [(j, 1)]; Set<long> seen = [];  // readers the new reading can reach
                        while (work.Count > 0) {
                            var (i, q) = work.Pop();
                            bool stop = false;
                            for (long z = q; z < B[i].S.Count; z++) {
                                var x = B[i].S[z];
                                may.Update(x.nodes().Where(n => n.op == "r" && n.i == v).Select(n => new Id(n)));
                                if (x.kind == "def" && x.dw == v) {
                                    stop = true;
                                    break;
                                }
                            }
                            if (!stop)
                                foreach (long y in B[i].succ)
                                    if (!seen.Has(y) && B.Has(y)) {
                                        seen.Add(y);
                                        work.Add((y, 0));
                                    }
                        }
                        if (all(U, t => !may.Has(new(t.Item4)) || stands.Has((t.Item1, t.Item2)))) {
                            long w = this.@new(@new.e!.T);
                            @new.d = w;
                            foreach (var (_, _, _, n) in U) if (may.Has(new(n))) n.x = w;
                        }
                        parts += 1;
                        again = true;
                        break;
                    }
                    if (again) break;
                }
            }
            scan();
        }
        /// <summary>two neighbouring constant stores of one size that PpSsaCombineStores left alone: volatile places.  From each store
        /// on it looks for the first store of that size less than twice the size away (PpSsaBlockSIMD, 50 instructions of one
        /// block): that one completes the pair or ends the attempt (another value than a constant, the same place, an 8-byte
        /// value that is no sign-extended immediate, an access in between: PpSsaDefInRange, PpSsaUseInRange).  A volatile store
        /// is no candidate</summary>
        // rclow.py:4898
        public void lonely() {
            volst = 0;
            if (fn.eh is not null || opts.Get("vol") == "0") return;
            foreach (long i in order) {
                var S = B[i].S;
                Lst<long> K = [.. enumerate(S).Where(t => t.x is var s && s.kind == "store" && s.dn.op == "m" && s.dn.T.n is 1 or 2 or 4 && s.dn.T.c != 5 &&
                    s.dn.mem.so is null && s.dn.a[0] is not null).Select(t => t.i)];
                var key = K.ToDict(p => p, p => (repr(S[p].dn.a), S[p].dn.mem.s, S[p].dn.mem.va, S[p].dn.T.n));
                foreach (var (z, p) in enumerate(K)) {
                    var (s, n) = (S[p], S[p].dn.T.n);
                    if (s.e!.op != "c" || s.x == "vol") continue;
                    long? q = next(K.Cut(z + 1).Where(q => key[q] == key[p] && Py.abs(S[q].dn.mem.d - s.dn.mem.d) < 2 * n).Select(q => (long?)q), null);
                    if (q is null || S[q.Value].e!.op != "c" || Py.abs(S[q.Value].dn.mem.d - s.dn.mem.d) != n || Py.abs(S[q.Value].k - s.k) > 50) continue;
                    var t = S[q.Value];
                    var (lo, hi) = s.dn.mem.d < t.dn.mem.d ? ((Int)s.e.x, (Int)t.e!.x) : ((Int)t.e!.x, (Int)s.e.x);
                    Int full = lo & Py.mask(8 * n) | shl(hi & Py.mask(8 * n), 8 * n);
                    if (n == 4 && !(-(1L << 31) <= sx(full, 8) && sx(full, 8) < 1L << 31)) continue;
                    if (any(S.Cut(p + 1, q), u => u.e is not null && effect(u.e) || any(u.nodes(), w => w.op == "m" && (alias(s.dn, w) || alias(t.dn, w))))) continue;
                    s.x = t.x = "vol";
                    volst += 1;
                }
            }
        }
        /// <summary>the address of an object or function: a table pointer, never a volatile field</summary>
        // rclow.py:4932
        public static bool vtab(N e) {
            while (e.op == "cv") e = e.a[0]!;
            return e.op is "ga" or "fn" || e.op == "ea" && e.a[0] is null && e.a[1] is null;
        }
        /// <summary>a store that a later store of the same block covers, nothing reading the place in between, is deleted by
        /// GdfRemoveDeadStores (GdfInstrLiveDead 100a0490: the walk to the covering store ends at a possible use, a call and at
        /// any volatile access).  One that is still there: the place itself is volatile, or a store between the two is (the
        /// counter of a base class between two vtable stores)</summary>
        // rclow.py:4938
        public void overwritten() {
            overs = 0;
            if (fn.eh is not null || opts.Get("over") == "0") return;
            foreach (long i in order) {
                var S = B[i].S;
                foreach (var (p, s) in enumerate(S)) {
                    if (s.kind != "store" || s.dn.op != "m" || s.x == "vol" || s.dn.T.n > 8 || s.dn.mem.so is not null || s.dn.a[0] is null && !Py.on(s.dn.mem.va)) continue;
                    var (key, lo, hi) = ((repr(s.dn.a), s.dn.mem.s, s.dn.mem.va), s.dn.mem.d, s.dn.mem.d + s.dn.T.n);
                    var regs = set(s.dn.a.Where(a => a is not null).SelectMany(a => a!.walk()).Where(n => n.op == "r").Select(n => n.i));
                    for (long q = p + 1; q < S.Count; q++) {
                        var t = S[q];
                        if (t.kind is not ("store" or "def") || t.e is not null && effect(t.e) ||
                            any((t.e is not null ? new Lst<N?>([t.e]) : []) + (t.kind == "store" ? t.dn.a : []), x => x is not null && any(x.walk(), w => w.op == "m" && alias(s.dn, w))) ||
                            t.kind == "def" && regs.Has(t.dw) || t.x == "vol") break;
                        if (t.kind == "store" && t.dn.op == "m" && (repr(t.dn.a), t.dn.mem.s, t.dn.mem.va) == key &&
                            t.dn.mem.d <= lo && t.dn.mem.d + t.dn.T.n >= hi) {
                            Lst<St> M = [.. S.Cut(p + 1, q).Where(u => u.kind == "store" && u.dn.op == "m")];
                            foreach (var u in M.Count > 0 && vtab(s.e!) ? M.Cut(null, 1) : [s, t]) u.x = "vol";
                            overs += 1;
                            break;
                        }
                    }
                }
            }
        }
        /// <summary>constant stores that were joined (PpSsaCombineStores 1007de40: two neighbours of one size become one store, in the
        /// place of the first: PpSsaBlockSIMD 1007e0e0 lines 64-71).  A place in the frame is joined like any other (option fsplit; probe A1.cpp f1, f7, f8
        /// against f2): only a word written as an immediate, or a place that is not aligned for its size; bit tests and remainders that would look different had they been written as masks</summary>
        // rclow.py:4967
        public void unmerge() {
            bool full = opts.Get("split") == "1";
            wide8 = 0;

            Lst<St> split(St s) {
                var (m, e) = (s.dn, s.e!);
                long n = m.T.n;
                var (sc, disp, va, so) = m.mem;
                var x = s.k < ins.Count ? ins[s.k] : null;
                long at = m.a[0] is null ? (va ?? 0) + disp : disp;
                bool frame = so is not null;
                if (frame && opts.Get("fsplit") == "0") return [s];
                if (frame) at = so!.Value + disp;
                if (e.op != "c" || n is not (2 or 4 or 8) || frame && so >= PUN || m.a[1] is not null || m.T.c == 5) return [s];
                bool imm = n == 2 && x is not null && x.mn == "mov" && x.ops[0].k == "m" && x.ops[0].w == 16 && x.ops[1].k == "i";
                wide8 += n == 8 && !frame ? 1 : 0;
                if (!(imm || mod(at, n) != 0 || full && n == 8 && !frame)) return [s];
                long h = fdiv(n, 2);
                Int v = (Int)e.x & Py.mask(8 * n);
                Lst<St> @out = [];
                foreach (long j in (long[])[0, 1]) {
                    long w = sx(shr(v, 8 * h * j) & Py.mask(8 * h), h);
                    Mem a = frame ? new(sc, disp, va, so + h * j) : Py.on(va) ? new(sc, disp, va + h * j, so) : new(sc, disp + h * j, va, so);
                    @out += split(new St("store", Val.Of(new N("m", m.a.Select(y => y?.copy()), (m.T.c, h), a)), new N("c", null, (e.T.c, h), w), s.k, s.x));
                }
                return @out;
            }
            foreach (long i in order) {
                var b = B[i];
                if (opts.Get("split") != "0") b.S = [.. b.S.SelectMany(s => s.kind == "store" && s.dn.op == "m" ? split(s) : [s])];
                foreach (var s in b.S)
                    foreach (var n in list(s.nodes()))
                        if (n.op == "cmp" && n.i is 1 or 2 && n.a[1]!.op == "c" && n.a[1]!.x == 0) {
                            var a = n.a[0]!;
                            if (a.op == "b" && a.i == AND && a.T.n is 2 or 4 or 8 && a.a[1]!.op == "c" && 0 < (Int)a.a[1]!.x && (Int)a.a[1]!.x < 0x80 &&
                                a.a[0]!.op == "b" && a.a[0]!.i == SHR && a.a[0]!.a[1]!.op == "c")
                                n.set(new N("cmp", [rclow.B(AND, cv((2, 1), a.a[0]!), C(a.a[1]!.i, 1), 1), C(0, 1)], (n.T.c, 1), n.x));
                        } else if (n.op == "b" && n.i == AND && n.T.n == 1 && n.a[1]!.op == "c" && n.a[0]!.op == "b" &&
                            n.a[0]!.i == SHR && n.a[0]!.T is (2, 1) && n.a[0]!.a[1]!.op == "c" && n.a[0]!.a[0]!.op == "m") {
                            var q = n.a[0]!.a[0]!;                       // a field of a 2-byte unit: the shift was narrowed (SizeOpt)
                            var w = new N("m", q.a, (2, 2), q.x);
                            n.set(rclow.B(AND, cv((2, 1), rclow.B(SHR, w, C(n.a[0]!.a[1]!.i, 2), 2, 2)), n.a[1]!, 1, 2));
                        }
            }
            scan();
        }
        /// <summary>text of a statement with its own variables numbered in the order they appear (m: web -> number, None = shared)</summary>
        // rclow.py:5014
        public static string show(St x, Dict<long, string> m) {
            string t(N? n) {
                if (n is null) return "-";
                if (n.op == "r") {
                    string v = n.isi && m.TryGet(n.i, out var w) ? w : str(n.x);
                    return $"r{v}:{n.T}";
                }
                string x = n.x.Is<Call>() ? repr(n.call).ReplaceN($"'k': {n.call.k}, ", "", 1) : str(n.x);
                return $"{n.op}.{x}:{n.T}({",".Join(n.a.Select(t))})";
            }
            string d = x.d.Is<N>() ? t(x.dn) : !x.d.IsNone ? "w" + (m.TryGet(x.dw, out var w) ? w : str(x.d)) : "";
            return $"{x.kind} {d} = {t(x.e)} -> {str(x.x)}";
        }
        /// <summary>number of statements at the end of both blocks that say the same</summary>
        // rclow.py:5027
        public long same_tail(Lst<St> A, Lst<St> B_) {
            long best = 0;
            for (long k = 1; k < min(A.Count, B_.Count) + 1; k++) {
                Lst<Lst<string>> T = [];
                foreach (var S in (Lst<St>[])[A.Cut(-k), B_.Cut(-k)]) {
                    var ids = set(S.Select(q => new Id(q)));
                    Dict<long, string> m = new();
                    foreach (var x in S)
                        foreach (long w in new Lst<long>(x.kind == "def" ? [x.dw] : []) + new Lst<long>(x.nodes().Where(n => n.op == "r").Select(n => n.i)))
                            if (!m.Has(w) && !pweb.Contains(w) && all(dfnof(w), q => ids.Has(new(q.Item3))) && all(useof(w), q => ids.Has(new(q.Item3)))) m[w] = $"L{m.Count}";
                    T.Add([.. S.Select(x => show(x, m))]);
                }
                if (T[0] == T[1]) best = k;
                else if (k > best + 2) break;
            }
            return best;
        }
        /// <summary>FgEarlyTailDup 1016b3f0 copies the block in front of the exit behind the ways to it, the register numbers are placed by then:
        /// a store in both copies that takes its value out of the same register, set to another constant on each way, was one store of
        /// a variable (a constant that belongs to the store alone stands in the store, NColFoldTooCheap 10066040)</summary>
        // rclow.py:5047
        public void vtail() {
            (vtails, vweb) = (0, Val.Of(new Set<long>()));
            if (opts.Get("vtail") == "0") return;
            scan();

            // the register a store takes its constant from
            string? loose(St x) {
                if (x.kind != "store" || x.dn.op != "m" || x.e!.op != "c" || x.x == "vol" || x.k >= ins.Count) return null;
                var i = ins[x.k];
                return i.mn == "mov" && i.ops.Count == 2 && i.ops[0].k == "m" && i.ops[1].k == "r" ? i.ops[1].reg : null;
            }
            Lst<long> R = [.. order.Where(i => B[i].S.Count > 0 && B[i].S[-1].kind == "ret")];
            foreach (long a in R) {
                if (own_ends.Has(a)) continue;
                Lst<(long, Lst<St>, long)> W = [.. R.Where(b => b > a).Select(b => (b, B[b].S, 0L)),
                    .. R.Where(j => j != a).SelectMany(j => B[j].pred.Where(b => b != a && b != j && B[b].succ == [j] && B[b].S.Count > 0).Select(b => (b, B[b].S, j)))];
                foreach (var (b, T, j) in W) {
                    var A = B[a].S;
                    var B_ = T + (j != 0 ? B[j].S : []);
                    Lst<(long, St, St, N, N, long, string)> H = [];
                    for (long n = 1; n < min(A.Count, B_.Count) + 1; n++) {
                        var (x, y) = (A[-n], B_[-n]);
                        string? r = loose(x);
                        if (r is null || r != loose(y) || x.e!.x == y.e!.x || ins[x.k].text != ins[y.k].text || x.e.T.n != y.e.T.n) continue;
                        long w = @new((x.e.T.c, x.e.T.n));
                        H.Add((n, x, y, x.e, y.e, w, r));
                        (x.e, y.e) = (new N("r", null, x.e.T, w), new N("r", null, x.e.T, w));
                    }
                    if (H.Count == 0) continue;
                    long k = same_tail(A, B_);
                    Lst<(long, St, St, N, N, long, string)> done = k >= 1 + (j == 0 ? 1 : 0) ? [.. H.Where(h => h.Item1 <= k)] : [];
                    foreach (var h in H)
                        if (!done.Contains(h)) (h.Item2.e, h.Item3.e) = (h.Item4, h.Item5);
                    foreach (var (n, x, y, e, g, w, r) in done) {
                        foreach (var (S, s, c) in ((Lst<St>, St, N)[])[(A, x, e), (T, y, g)]) {
                            long? at = lastwrite(r, s.k, B0[blk[s.k]].start);
                            S.Insert(S.Count - (ReferenceEquals(S, A) ? k : k - B_.Count + T.Count), new St("def", w, c.copy(), at is null ? s.k : at.Value));
                        }
                        vmade.Add(w);
                        vtails += 1;
                    }
                    if (done.Count > 0) {
                        scan();
                        vmore();
                        return;
                    }
                }
            }
        }
        // rclow.py:5095  (types not seen at run time)
        public void vmore() {
            var (n, w) = (vtails, vmade);
            vtail();
            (vtails, vweb) = (vtails + n, Val.Of(vmade | w));
        }
        /// <summary>the block in front of the exit stands behind every way to it when it is short (FgEarlyTailDup): one again</summary>
        // rclow.py:5100
        public void tails() {
            vtail();
            bool ch = true;
            while (ch) {
                ch = false;
                scan();
                Lst<long> R = [.. order.Where(i => B[i].S.Count > 0 && B[i].S[-1].kind == "ret")];
                foreach (var (p, a) in enumerate(R)) {
                    foreach (long b in R.Cut(p + 1)) {
                        var (A, B_) = (B[a], B[b]);
                        if (own_ends.Has(a) || own_ends.Has(b)) continue;
                        long k = same_tail(A.S, B_.S), J;
                        if (k < 2) continue;
                        if (k == B_.S.Count) J = b;
                        else {
                            J = max(B) + 1;
                            var q = new Blk(J);
                            (q.S, q.succ, q.pred, q.term) = (B_.S.Cut(-k), [], [b], "ret");
                            B[J] = q;
                            order.Insert(order.Index(b) + 1, J);
                            B_.S = B_.S.Cut(null, -k);
                            (B_.succ, B_.term, B_.next) = ([J], "fall", J);
                        }
                        A.S = A.S.Cut(null, -k);
                        (A.succ, A.term, A.next) = ([J], "jmp", J);
                        B[J].pred.Add(a);
                        tailed = ch = true;
                        break;
                    }
                    if (ch) break;
                }
            }
            latedup();
            thread();
        }
        /// <summary>store t writes every byte of store s</summary>
        // rclow.py:5134
        public bool covers(St t, St s) => t.kind == s.kind && s.kind == "store" && t.dn.op == s.dn.op && s.dn.op == "m" &&
            (repr(t.dn.a), t.dn.mem.s, t.dn.mem.va, t.dn.mem.so) == (repr(s.dn.a), s.dn.mem.s, s.dn.mem.va, s.dn.mem.so) &&
            t.dn.mem.d <= s.dn.mem.d && t.dn.mem.d + t.dn.T.n >= s.dn.mem.d + s.dn.T.n;
        /// <summary>the short block in front of the exit is copied behind every way to it after the dead stores went (FgEarlyTailDup
        /// 1016b3f0): a store right in front of such a copy that the copy covers proves that the copy was one block with
        /// the other way's</summary>
        // rclow.py:5140
        public void latedup() {
            lated = 0;
            var how = opts.Get("late", "");
            if (how == "0") return;
            bool ch = true;
            while (ch) {
                ch = false;
                scan();
                Lst<long> R = [.. order.Where(i => B[i].S.Count > 0 && B[i].S[-1].kind == "ret")];
                foreach (long a in R) {
                    var A = B[a];
                    foreach (long j in R) {
                        foreach (long b in j != a ? B[j].pred.Copy() : []) {
                            var (B_, J) = (B[b], B[j]);
                            if (b == a || b == j || B_.succ != [j] || B_.S.Count == 0) continue;
                            long k = same_tail(A.S, B_.S + J.S), n = k - J.S.Count, c;
                            if (n < 1 || how != "all" && !(k < A.S.Count && any(A.S.Cut(-k), t => covers(t, A.S[-k - 1]))) &&
                                !any(A.S.Cut(-k), t => any(t.nodes(), q => q.op == "r" && vmade.Has(q.i)))) continue;
                            if (n < B_.S.Count) {
                                c = max(B) + 1;
                                var q = new Blk(c);
                                (q.S, q.succ, q.pred, q.term, q.next) = (B_.S.Cut(-n), [j], [b], B_.term, B_.next);
                                B[c] = q;
                                order.Insert(order.Index(b) + 1, c);
                                B_.S = B_.S.Cut(null, -n);
                                (B_.succ, B_.term, B_.next) = ([c], "fall", c);
                                J.pred[J.pred.Index(b)] = c;
                            } else c = b;
                            A.S = A.S.Cut(null, -k);
                            (A.succ, A.term, A.next) = ([c], "jmp", c);
                            B[c].pred.Add(a);
                            lated += 1;
                            tailed = ch = true;
                            break;
                        }
                        if (ch) break;
                    }
                    if (ch) break;
                }
            }
        }
        /// <summary>ways through empty blocks go straight on</summary>
        // rclow.py:5187
        public void thread() {
            foreach (long i in order.Copy()) {
                var b = B[i];
                if (b.S.Count > 0 || b.next is null || b.next == i || i == order[0]) continue;
                long n = b.next.Value;
                foreach (long p in b.pred.Copy()) {
                    var P_ = B[p];
                    if (P_.S.Count > 0 && P_.S[-1].kind == "br" && P_.S[-1].x == i) P_.S[-1].x = n;
                    if (P_.S.Count > 0 && P_.S[-1].kind == "sw") {
                        var x = (Tup)P_.S[-1].x; var (T, d) = (x[0].As<Lst<Val>>()!, x[1]);
                        P_.S[-1].x = new Tup([Val.Of(new Lst<Val>(T.Select(t => t == i ? n : t))), d == i ? n : d, .. x.Cut(2)]);
                    }
                    if (P_.next == i) P_.next = n;
                    P_.succ = [.. P_.succ.Select(x => x == i ? n : x)];
                    if (!B[n].pred.Contains(p)) B[n].pred.Add(p);
                }
                if (B[n].pred.Contains(i)) B[n].pred.Remove(i);
                order.Remove(i);
                B.Del(i);
            }
        }
        /// <summary>successors of a block: [the next one, jump targets ..]</summary>
        // rclow.py:5211
        public Lst<long> goes(long i) {
            var b = B[i];
            Lst<long> @out = b.next is null ? [] : [b.next.Value];
            foreach (var s in b.S)
                if (s.kind == "br") @out.Add((long)s.x);
                else if (s.kind == "sw") @out.AddRange(((Lst<Val>)[.. s.x[0].As<Lst<Val>>()!, s.x[1]]).Where(t => !t.IsNone).Select(t => (long)t));
            return once(@out);
        }
        /// <summary>one step of the chain a small switch becomes: block q ends with the test of (w - d) == 0, w left out for the
        /// first one.  -> (operand, d, web that holds the difference or None, block of the case, block of the rest)</summary>
        // rclow.py:5222
        public (N, Int, long?, long, long)? link(long q, long? w) {
            var b = B[q];
            var s = b.S.Count > 0 ? b.S[-1] : null;
            if (s is null || s.kind != "br" || s.e!.op != "cmp" || s.e.i is not (1 or 2) || s.e.a[1]!.op != "c" || b.next is null ||
                s.x == b.next || s.e.T.n is not (4 or 8)) return null;
            var (@case, rest) = s.e.i == 1 ? ((long)s.x, b.next.Value) : (b.next.Value, (long)s.x);
            var (e, d) = (s.e.a[0]!, (Int)s.e.a[1]!.x);
            long? t = null; St? D = null;
            long? v = e.op == "r" ? Lift.var(e) : null;
            if (v is not null && d == 0 && b.S.Count > 1 && b.S[-2].kind == "def" && b.S[-2].dw == v &&
                (b.S[-2].e!.op == "b" && (b.S[-2].e!.i == ADD || b.S[-2].e!.i == SUB) && b.S[-2].e!.a[1]!.op == "c" || w is not null)) {
                (t, D) = (v, b.S[-2]);                                 // (a call's result tested in front of the chain is the operand itself)
                e = D.e!;
            }
            if (e.op == "b" && (e.i == ADD || e.i == SUB) && e.a[1]!.op == "c") {
                d += e.i == SUB ? (Int)e.a[1]!.x : -(Int)e.a[1]!.x;
                e = e.a[0]!;
            } else if (t is not null) return null;
            if (w is not null && (Lift.var(e) != w || b.S.Count != (t is not null ? 2 : 1))) return null;
            return (e, d, t, @case, rest);
        }
        /// <summary>is nothing read of what instruction j (`dec`, `sub` or `cmp` of a register) leaves, neither the register nor the flags</summary>
        // rclow.py:5247  (types not seen at run time)
        public bool wasted(long j) {
            string r = ins[j].ops[0].reg!; Lst<(long, long, bool, bool)> todo = [(blk[j], j + 1, ins[j].mn != "cmp", true)]; Set<(long, bool, bool)> seen = [];
            while (todo.Count > 0) {
                var (i, k, value, flags) = todo.Pop();
                var b = B0[i];
                while (k < b.end && (value || flags)) {
                    var y = ins[k];
                    if (flags && (y.mn.At(0) == 'j' && y.mn != "jmp" || y.mn.StartsWith(["set", "cmov"]) || y.mn is "adc" or "sbb") ||
                        value && (reads(y).Has(r) || y.mn == "ret" && r == "rax" && ret is not null)) return false;
                    flags = flags && (y.mn.StartsWith("mov", StringComparison.Ordinal) || y.mn is "lea" or "push" or "pop" or "jmp" or "nop" or "xchg");
                    value = value && !written(y).Contains(r);             // a call destroys what `written` says: the callee's own set when the code behind it relies on it (13.53)
                    k += 1;
                }
                if (value || flags)
                    foreach (long q in b.succ)
                        if (B0.Has(q) && !seen.Has((q, value, flags))) {
                            seen.Add((q, value, flags));
                            todo.Add((q, B0[q].start, value, flags));
                        }
            }
            return true;
        }
        /// <summary>the compare chain of a small switch: SwMdLowerSubSwitch 10155690 keeps x - (last value) in one register and tests
        /// it for 0, `dec` or `sub` in between; chosen by SwMdDoCmpAsSub 10165bb0 for ascending single values from 0 on
        /// when that is shorter than plain compares.  No other source gives differences of differences</summary>
        // rclow.py:5268
        public void chains() {
            foreach (long q in order.Copy()) {
                if (!B.Has(q)) continue;
                var f = link(q, null);
                if (f is null) continue;
                var (e, d, t, @case, rest) = f.Value;
                N x = e; Lst<(Int, long?)> C = [(d, @case)]; Lst<long> Z = []; long at = q; long? w = t;
                if (w is null) {                                     // the first value is 0: x itself is tested
                    w = Lift.var(e);
                    if (w is null || d != 0) continue;
                }
                while (rest != q && B[rest].pred == [at]) {
                    var g_ = link(rest, w);
                    if (g_ is not var (_, g1, g2, g3, g4) || g1 < 0 || w == t && useof(w.Value).Count != 2) break;
                    Z.Add(rest);
                    C.Add((C[-1].Item1 + g1, g3));
                    (at, rest, w, t) = (rest, g4, g2, g2);
                    if (w is null) break;
                }
                var z = B[at].S[-1];                              // a case that leads where the rest goes: its jump is gone, the
                long j = z.e!.i == 1 ? z.k + 1 : B0.Has(rest) ? B0[rest].start : ins.Count;      // `dec` stays
                long J = C.Count;
                while (w is not null || t is not null || C.Count > 1) {
                    var (y, o) = (j < ins.Count ? ins[j] : null, ins[z.k - 1].ops);
                    if (y is null || y.mn is not ("dec" or "sub" or "cmp") || o.Count == 0 || o[0].k != "r" || y.ops[0].k != "r" ||
                        y.ops[0].reg != o[0].reg || y.mn != "dec" && y.ops[1].k != "i" || any(sts(), x_ => x_.k == j)) break;
                    C.Add((C[-1].Item1 + (y.mn == "dec" ? 1 : y.ops[1].val), null));
                    j += 1;
                }
                while (C.Count > J && !wasted(j - 1)) {      // still read: an operation of the rest, no leftover of a test
                    C.Pop();
                    j -= 1;
                }
                Lst<Int> V = [.. C.Select(t => t.Item1)]; Int old = 0; long score = 0;
                foreach (var v in V) {                                       // the choice of SwMdDoCmpAsSub
                    score += (v - old == 1 ? 1 : 0) + 3 * (!(-128 <= v && v < 128) && -128 <= v - old && v - old < 128 ? 1 : 0);
                    old = v;
                }
                if (C.Count < 2 || score == 0 || V != sorted(set(V)) || V[0] < 0 || C.Count > 5 || w is not null && w == t && useof(w.Value).Count != 1) continue;
                for (long i = 0; i < C.Count; i++) {
                    var (v, c) = C[i];
                    if (c is null) {                                 // the same statements as in the rest, once more: merged after
                        long n = max(B) + 1;                         // the last dead `dec` had been looked for
                        var r = B[rest];
                        var X = B[n] = new Blk(n);
                        X.S = [.. r.S.Select(y => new St(y.kind, y.d.Is<N>() ? Val.Of(y.dn.copy()) : y.d, y.e?.copy(), y.k, y.x))];
                        (X.next, X.term) = (r.next, r.term);
                        order.Insert(order.Index(rest), n);
                        C[i] = (v, n);
                    }
                }
                var b = B[q];
                long k = b.S[-1].k;
                b.S.DelCut(f.Value.Item3 is null ? -1 : -2);
                b.S.Add(new St("sw", default, x.copy(), k, new Tup(Val.Of(new Lst<Val>(C.Select(t => (Val)t.Item2))), rest, Val.Of(new Lst<Val>(V.Select(v => (Val)v))))));
                (b.next, b.term) = (null, "switch");
                order = [.. order.Where(i => !Z.Contains(i))];
                foreach (long i in Z) B.Del(i);
                foreach (long i in order) B[i].succ = goes(i);
                foreach (long i in order) B[i].pred = [.. order.Where(i2 => B[i2].succ.Contains(i))];
                scan();
            }
        }
        /// <summary>({header: blocks of the loop} of the edges that go back to a block that dominates them, {block: its dominators})</summary>
        // rclow.py:5338
        public (Dict<long, Set<long>>, Dict<long, Set<long>>) loops(Dict<long, Lst<long>> succ) {
            long head = order[0];
            Dict<long, Set<long>> pred = new();
            foreach (var (i, L) in succ.Items) foreach (long t in L) pred.SetDefault(t, () => []).Add(i);
            Lst<long> ids = new(succ);
            var dom = ids.ToDict(i => i, i => set(ids));
            dom[head] = [head];
            bool ch = true;
            while (ch) {
                ch = false;
                foreach (long i in ids) {
                    Lst<Set<long>> P = [.. (pred.Get(i) ?? []).Select(p => dom[p])];
                    if (i != head && P.Count > 0) {
                        var d = P[0];
                        foreach (var q in P.Cut(1)) d &= q;
                        d |= [i];
                        if (d != dom[i]) (dom[i], ch) = (d, true);
                    }
                }
            }
            Dict<long, Set<long>> @out = new();
            foreach (var (i, L) in succ.Items)
                foreach (long h in L)
                    if (dom[i].Has(h)) {
                        Set<long> body = @out.SetDefault(h, () => [h]); Lst<long> todo = [i];
                        while (todo.Count > 0) {
                            long q = todo.Pop();
                            if (!body.Has(q)) {
                                body.Add(q);
                                todo.AddRange(pred.Get(q) ?? []);
                            }
                        }
                    }
            return (@out, dom);
        }
        /// <summary>(x, values) when the comparison e asks for ((x + C) &amp; ~bits) == 0: x is -C plus any part of the bits</summary>
        // rclow.py:5370
        public static (N, Lst<long>, long)? values(N e) {
            if (e.op != "cmp" || e.i is not (1 or 2) || e.a[1]!.op != "c" || Py.on(e.a[1]!.x) || e.a[0]!.op != "b" || e.a[0]!.i != AND) return null;
            var (m, t) = (e.a[0]!.a[1]!, e.a[0]!.a[0]!);
            if (m.op != "c" || t.op != "b" || !(t.i == ADD || t.i == SUB) || t.a[1]!.op != "c" || t.T.c == 5) return null;
            long n = t.T.n;
            Int top = Py.mask(8 * n);
            Int free = ~(Int)m.x & top, a = (t.i == SUB ? (Int)t.a[1]!.x : -(Int)t.a[1]!.x) & top;
            Lst<Int> B = [.. range(8 * n).Where(k => (shr(free, k) & 1) != 0).Select(k => shl(1, k))];
            if (!(1 <= B.Count && B.Count <= 3) || free == 1) return null;
            Lst<Int> V = [a];
            foreach (var b in B) V += [.. V.Select(v => v + b & top)];
            return (t.a[0]!, sorted(V.Select(v => sx(v, n))), n);
        }
        /// <summary>the third form of BtCodeGen 10043d60 (BtOptimalSplit 100436f0, written by BtCodeGenBasedOnMatch 10043370): `w = v - base; w above the highest bit of the mask -> out; bt mask, w`.  The set is
        /// base plus the number of every bit of the mask; base is 0 when the lowest value is not negative and the highest below 64.  The source is a chain of equality tests or the cases of a switch: which one and in
        /// which order does not show.  A test `(mask >> x) & 1` written in the source stays `shr; test` (PpGenBitTest 10080fb0 wants the 1 shifted), so `bt constant,r` behind the range test proves the pass.
        /// </summary>
        // probe: runs/low/claude/pr/B_c6.cpp b1, b4, b5
        Mask? maskset(Blk b) {
            if (opts.Get("mask") == "0" || b.S.Count == 0 || b.S[-1] is not { kind: "br" } s || b.next is not long nx || s.e!.op != "cmp" || s.e.a.Count != 2 || s.e.a[1]!.op != "c" || s.e.T.c != 2 || s.e.i is not (4 or 5)) return null;
            var (m, o) = s.e.i == 4 ? (nx, (long)s.x) : ((long)s.x, nx);
            if (m == o || !B.Has(m) || B[m].S.Count != 1 || B[m].S[0] is not { kind: "br" } t || B[m].next is not long mx || order.Count(i => goes(i).Contains(m)) != 1) return null;
            if (t.e!.op != "cmp" || t.e.i is not (1 or 2) || t.e.a[1]!.op != "c" || Py.on(t.e.a[1]!.x) || t.e.a[0]! is not { op: "b" } q || q.i != AND) return null;
            N? mask = null, by = null;
            if (q.a[0]!.op == "c" && q.a[1]! is { op: "b" } l && l.i == SHL && l.a[0]!.op == "c" && (Int)l.a[0]!.x == 1) (mask, by) = (q.a[0], l.a[1]);
            else if (q.a[1]!.op == "c" && (Int)q.a[1]!.x == 1 && q.a[0]! is { op: "b" } r && r.i == SHR && r.a[0]!.op == "c") (mask, by) = (r.a[0], r.a[1]);
            if (mask is null || by is null) return null;
            var (yes, no) = t.e.i == 2 ? ((long)t.x, mx) : (mx, (long)t.x);
            if (no != o || yes == no) return null;
            // the instruction in front of `bt` that widens the number tells its sign
            long at = next(range(B0[blk[t.k]].start, t.k + 1).Where(k => ins[k].mn == "bt"), -1), c = 0;
            if (at < 0 || ins[at].ops[1].k != "r") return null;
            for (long k = at - 1; k >= B0[blk[t.k]].start; k--)
                if (written(ins[k]).Contains(ins[at].ops[1].reg!)) {
                    c = ins[k].mn is "movsxd" or "movsx" ? 1 : ins[k].mn == "movzx" || ins[k].mn == "mov" && ins[k].ops[1].k == "r" ? 2 : 0;
                    break;
                }
            // .. or the load of the value itself, followed back over what is taken off (`movzx ecx,[p]; lea eax,[rcx-base]`, `sub al,base`)
            if (c == 0) {
                string g = ins[at].ops[1].reg!; long bk = blk[t.k];
                for (long k = at - 1, left = 40; left > 0; k--, left--) {
                    if (k < B0[bk].start) {
                        if (B0[bk].pred.Count != 1 || B0[B0[bk].pred[0]].end > B0[bk].start) break;
                        bk = B0[bk].pred[0]; k = B0[bk].end - 1;
                    }
                    if (!written(ins[k]).Contains(g)) continue;
                    var y = ins[k];
                    if (y.mn is "movzx" or "movsx" or "movsxd") { c = y.mn == "movzx" ? 2 : 1; break; }
                    if (y.mn == "lea" && y.ops[1].index is null && y.ops[1].@base is string g1 && g1 is not ("rsp" or "rip")) g = g1;
                    else if (y.mn == "mov" && y.ops[1].k == "r") g = y.ops[1].reg!;
                    else if (!(y.mn is "add" or "sub" && y.ops[1].k == "i" || y.mn is "inc" or "dec")) break;
                }
            }
            static N bare(N e) { while (e.op is "cv" or "bits") e = e.a[0]!; return e; }
            var (v, u) = (bare(s.e.a[0]!), bare(by));
            if (v.op == "r" ? u.op != "r" || u.i != v.i : repr(v) != repr(u)) return null;
            Int hi = (Int)s.e.a[1]!.x, M = (Int)mask.x & Py.mask(8 * q.T.n), @base = 0;
            if (hi >= 8 * q.T.n || M == 0 || bitlen(M) - 1 != hi) return null;                // the range test ends at the highest bit
            long n = s.e.a[0]!.T.n; St? diff = null;
            if (v.op == "r" && !pweb.Contains(v.i) && dfnof(v.i) is { Count: 1 } D && useof(v.i).Count == 2 && b.S.Contains(D[0].Item3) && D[0].Item3.e is { } de) {   // v - base, a value made for the two tests
                de = bare(de);
                if (de.op == "b" && de.i is ADD or SUB && de.a[1]!.op == "c") {
                    @base = de.i == ADD ? -(Int)de.a[1]!.x : (Int)de.a[1]!.x;
                    if ((M & 1) == 0) return null;                                            // the lowest value is the base
                    (v, diff) = (de.a[0]!, D[0].Item3);
                }
            }
            while (v.op == "cv" && v.T.n >= n && v.a[0]!.T.n >= n && v.a[0]!.T.c != 5) v = v.a[0]!;       // the low bytes of a widened value are the value
            Lst<long> V = [.. range((long)hi + 1).Where(k => (shr(M, k) & 1) != 0).Select(k => sx(@base + k & Py.mask(8 * n), n))];
            return new(v, V, n, c, m, yes, no, diff);
        }
        /// <summary>a bit test by a mask: variable or expression, values, bytes, class, block of the bit test, way of the set, other way, the statement that takes the base off</summary>
        sealed record Mask(N e, Lst<long> V, long n, long c, long m, long yes, long no, St? diff);
        /// <summary>how many masks were read back</summary>
        public long masks;

        /// <summary>the bit-test pass (btopt 10102b70, once behind the sweeps) looks at a chain of blocks that compare one variable
        /// with constants and leave it by two ways, works out the set of values of one way and asks for all of them at once.
        /// Any chain with the same set gives the same code: equality tests one after the other</summary>
        // rclow.py:5388
        public void bitsets() {
            foreach (long i in order.Copy()) {
                if (!order.Contains(i)) continue;             // the bit test of a mask, gone with its range test
                var b = B[i];
                var s = b.S.Count > 0 ? b.S[-1] : null;
                var q = s is not null && s.kind == "br" && b.next is not null && s.x != b.next ? values(s.e!) : null;
                var w0 = q is null ? maskset(b) : null;
                if (q is null && w0 is null) continue;
                var (e, V, n) = q ?? (w0!.e, w0.V, w0.n);
                var (yes, no) = q is null ? (w0!.yes, w0.no) : s!.e!.i == 1 ? ((long)s.x, b.next!.Value) : (b.next!.Value, (long)s.x);
                long cl = w0?.c ?? 0;
                if (w0 is not null) {
                    masks += 1;
                    order = [.. order.Where(j => j != w0.m)];
                    B.Pop(w0.m);
                    if (w0.diff is { } d) {
                        if (e.op == "r" && dfnof(e.i).Count + (pweb.Contains(e.i) ? 1 : 0) <= 1) b.S.Remove(d);
                        else (d.e, e) = (e, new N("r", null, (0, n), d.d));           // the value itself stays in the variable that held the difference
                    }
                }
                b.S.Pop();
                if (e.op != "r") {
                    long w = @new((0, n));
                    b.S.Add(new St("def", w, e.copy(), s!.k));
                    e = new N("r", null, (0, n), w);
                }
                sets += 1;
                Lst<(long, long)> runs = [];                  // mask=run: three and more neighbours as a range (two order tests).  Not the default: six functions, all with more rows than one test per value
                foreach (long v in V)
                    if (w0 is not null && opts.Get("mask") == "run" && runs.Count > 0 && runs[-1].Item2 + 1 == v) runs[-1] = (runs[-1].Item1, v);
                    else runs.Add((v, v));
                runs = [.. runs.SelectMany(q => q.Item2 - q.Item1 >= 2 ? [q] : range(q.Item1, q.Item2 + 1).Select(v => (v, v)))];
                foreach (var (k, (v, v2)) in enumerate(runs)) {
                    bool last = k == runs.Count - 1;
                    b.S.Add(v < v2 ? new St("br", default, new N("cmp", [e.copy(), C(v, n), C(v2, n)], (cl == 0 ? 1 : cl, n), last ? 4 : 5), s!.k, last ? no : yes)
                        : new St("br", default, new N("cmp", [e.copy(), C(v, n)], (cl, n), last ? 2 : 1), s!.k, last ? no : yes));
                    if (last) b.next = yes;
                    else {
                        var x = new Blk(max(B) + 1);
                        B[x.id] = x;
                        order.Insert(order.Index(b.id) + 1, x.id);
                        (x.term, b.next) = (b.term, x.id);
                        b = x;
                    }
                }
            }
        }
        /// <summary>registers an instruction reads (64-bit names); a call: the argument registers it is known to take</summary>
        // rclow.py:5418
        public Set<string> reads(rcfn.Ins x) {
            Set<string> @out = [];
            foreach (var (i, o) in enumerate(x.ops))
                if (o.k == "m") @out.Update([o.@base!, o.index!]);
                else if (o.k == "r" && (i != 0 || x.mn is not ("mov" or "lea" or "movzx" or "movsx" or "movsxd" or "pop") && !x.mn.StartsWith("set", StringComparison.Ordinal))) @out.Add(o.reg!);
            string mn = x.rep ? x.mn.Words()[-1] : x.mn;
            if (mn == "xor" && x.ops[0].k == "r" && x.ops[1].k == "r" && x.ops[0].reg == x.ops[1].reg) @out = [];
            if (mn == "call") @out.Update(["rcx", "rdx", "r8", "r9"]);
            else if (mn == "ret") @out.Add("rax");
            else if (mn is "cdq" or "cqo" or "cdqe" or "cwde" or "cmpxchg") @out.Add("rax");
            else if (mn is "mul" or "div" or "idiv" || mn == "imul" && x.ops.Count == 1) @out.Update(["rax", "rdx"]);
            else if (mn == "cpuid") @out.Update(["rax", "rcx"]);
            else if (x.rep) @out.Update(["rcx", "rdi", "rsi", "rax"]);
            return @out - [null!, "rsp", "rip"];
        }
        /// <summary>NColor hands out the registers before Schedule puts the instructions in their last order.  A value that goes on in
        /// register r (a copy to r, or an operation with r as its result) is offered r first (partner list of
        /// NColDeterminePhysregUseable) and gets it when r is free over its whole life.  Where the bytes show r free and the
        /// value in another register, r was still to be read behind the value's definition: -> [(definition, last read of r)]</summary>
        // rclow.py:5441
        public Lst<(long, long)> earlier() {
            Lst<(long, long)> @out = []; var I = ins;
            foreach (var b in fn.blocks)
                for (long d = b.start; d < b.end; d++) {
                    var x = I[d];
                    if (x.mn is not ("mov" or "lea" or "movzx" or "movsx" or "movsxd") || x.ops[0].k != "r" || x.ops[0].reg == "rsp") continue;
                    string v = x.ops[0].reg!;
                    long? u = d + 1; var c = b;
                    rcfn.Ins y;
                    while (true) {                                   // the value's next reader, over blocks with one way in
                        if (u == c.end) {
                            Lst<rcfn.Block> n = [.. fn.blocks.Where(q => q.start == u)];
                            if (n.Count == 0 || n[0].pred.Count != 1 || !c.succ.Contains(n[0].idx)) {
                                u = null;
                                break;
                            }
                            c = n[0];
                        }
                        y = I[u!.Value];
                        if (reads(y).Has(v) || y.mn == "call" || written(y).Contains(v)) break;
                        u += 1;
                        if (u - d > 14) {
                            u = null;
                            break;
                        }
                    }
                    if (u is null || I[u.Value].mn == "call" || !reads(I[u.Value]).Has(v)) continue;
                    y = I[u.Value];
                    if (!(y.mn == "mov" && y.ops[1].k == "r" || y.mn == "lea" && y.ops[1].index is null && y.ops[1].@base == v) ||
                        y.ops[0].k != "r" || y.ops[0].reg == v || KEPT.Has(y.ops[0].reg!)) continue;
                    string r = y.ops[0].reg!;
                    if (any(range(d, u.Value), k => reads(I[k]).Has(r) || written(I[k]).Contains(r))) continue;
                    long k = d - 1;
                    while (k >= b.start && !reads(I[k]).Has(r) && !written(I[k]).Contains(r) && I[k].mn != "call") k -= 1;
                    if (k >= b.start && reads(I[k]).Has(r) && I[k].mn != "call" && !reads(I[k]).Has(v) && !written(I[k]).Contains(v)) @out.Add((d, k));
                }
            return @out;
        }
        /// <summary>the scratch register that instruction d fills by free choice: a load or an address, never copied on</summary>
        // rclow.py:5489
        public string? chosen(long d) {
            var x = ins[d];
            if (x.mn is not ("mov" or "lea" or "movzx" or "movsx" or "movsxd") || x.ops[0].k != "r" || x.ops[1].k != "m") return null;
            string r = x.ops[0].reg!;
            if (!WALK.Contains(r) || reads(x).Has(r) || x.mn == "lea" && x.ops[1].@base == "rsp") return null;
            for (long k = d + 1; k < B0[blk[d]].end; k++) {
                var y = ins[k];
                if (y.mn == "call") break;
                if (reads(y).Has(r))
                    if (y.mn == "mov" && y.ops[0].k == y.ops[1].k && y.ops[1].k == "r" || r == "rcx" && bycl(y) ||
                        y.rep || y.mn is "div" or "idiv" or "mul" or "cdq" or "cqo" || y.mn == "lea" && y.ops[0].reg != r) return null;
                if (written(y).Contains(r)) break;
            }
            return r;
        }
        /// <summary>the scratch registers in the order of the walk</summary>
        static readonly Lst<string> WALK = rcfn.VOLATILE.Cut(null, 7);
        /// <summary>is x a copy from register to register?</summary>
        static bool copy(rcfn.Ins x) => x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == x.ops[1].k && x.ops[1].k == "r";
        // rclow.py:5510
        public static bool bycl(rcfn.Ins x) => SHIFTS.Contains(x.mn) && x.ops[-1].k == "r" && x.ops[-1].reg == "rcx" && x.ops.Count > 1;
        /// <summary>may a preference window lie over register q at instruction d?</summary>
        // rclow.py:5513
        public bool window(string q, long d) {
            for (long k = max(0, d - 20); k < min(ins.Count, d + 17); k++) {
                var x = ins[k];
                if (copy(x) && x.ops[k < d ? 1 : 0].reg == q) return true;
            }
            return false;
        }
        /// <summary>is instruction d run within 18 instructions behind a copy out of register q?  Blocks may stand elsewhere in the tuple list</summary>
        // rclow.py:5521
        public bool behind(string q, long d) {
            Lst<(long, long, long)> todo = [(blk[d], d - 1, 18)]; Dict<long, long> best = new();
            while (todo.Count > 0) {
                var (i, j, n) = todo.Pop();
                var b = B0[i];
                while (j >= b.start && n != 0) {
                    var x = ins[j];
                    if (copy(x) && x.ops[1].reg == q) return true;
                    (j, n) = (j - 1, n - 1);
                }
                if (n != 0)
                    foreach (long p in b.pred)
                        if (best.Get(p, 0) < n) {
                            best[p] = n;
                            todo.Add((p, B0[p].end - 1, n));
                        }
            }
            return false;
        }
        /// <summary>instructions in front of k that are always run directly before it, nearest first, up to a call</summary>
        // rclow.py:5539
        public IEnumerable<long> chain(long k) {
            var b = B0[blk[k]]; long j = k - 1;
            for (long _ = 0; _ < 200; _++) {
                while (j < b.start) {
                    if (b.pred.Count != 1 || b.pred[0] == b.idx) yield break;
                    b = B0[b.pred[0]];
                    j = b.end - 1;
                }
                if (ins[j].mn == "call") yield break;
                yield return j;
                j -= 1;
            }
        }
        /// <summary>a value was put into a register behind r in the walk although nothing reads r before the call k: r was busy</summary>
        // rclow.py:5553
        public bool passes(string r, long k) {
            var W = WALK;
            Lst<long> L = [];
            foreach (long j in chain(k)) {
                if (reads(ins[j]).Has(r) || written(ins[j]).Contains(r)) break;
                L.Add(j);
            }
            foreach (long j in L.Count > 1 ? L.Cut(null, -1) : []) {
                string? q = chosen(j);
                if (q is not null && W.Index(q) > W.Index(r) && !window(r, j) &&
                    (!rcfn.ARG_G.Contains(q) || any(L.Cut(null, L.Index(j)), i => written(ins[i]).Contains(q)) || ins[k].ops[0].k == "m" && ins[k].ops[0].@base == q)) return true;
            }
            return false;
        }
        /// <summary>the value for register r lies in r from the start although a register in front of r in the walk was free</summary>
        // rclow.py:5568
        public bool sits(string r, long k) {
            var W = WALK; Lst<long> L = [];

            // goes on to the instruction in front of k that writes r; false when there is none
            bool set(long k) {
                foreach (long j in chain(k)) {
                    L.Add(j);
                    if (written(ins[j]).Contains(r)) return true;
                }
                return false;
            }
            if (!set(k)) return false;
            long d = L[-1];
            Lst<long> U = [.. L.Cut(null, -1).Where(j => reads(ins[j]).Has(r))];
            var x = ins[d];
            while (x.mn is "and" or "or" or "add" or "sub" or "shl" or "shr" or "inc" or "dec" && x.ops[0].k == "r") {  // worked on in place
                U.Add(d);
                if (!set(d)) return false;
                d = L[-1];
                x = ins[d];
            }
            if (U.Count == 0 || x.mn is not ("mov" or "lea" or "movzx" or "movsx" or "movsxd") || x.ops[1].k != "m" || reads(x).Has(r)) return false;
            long u = L[L.Index(max(U, j => -L.Index(j)))];     // the last reader
            long at = L.Index(u);
            var S = L.Cut(at) + [.. chain(d).Take(2)];
            foreach (string q in W.Cut(null, W.Index(r))) {
                if (any(S, j => reads(ins[j]).Has(q) || written(ins[j]).Contains(q)) || window(q, d)) continue;
                long? nx = next(reversed(L.Cut(null, at)).Where(j => reads(ins[j]).Has(q) || written(ins[j]).Contains(q)).Select(j => (long?)j), null);
                if (nx is not null && !reads(ins[nx.Value]).Has(q)) return true;
            }
            return false;
        }
        /// <summary>does register q still hold the value of instruction j at a call?  Then it is an argument: a partner, no free choice</summary>
        // rclow.py:5603
        public bool passed(string q, long j, rcfn.Block b) {
            if (!rcfn.ARG_G.Contains(q)) return false;
            Lst<(long, rcfn.Block)> todo = [(j + 1, b)]; Set<long> seen = [];
            while (todo.Count > 0) {
                var (k, c) = todo.Pop();
                bool stop = false;
                while (k < c.end) {
                    var x = ins[k];
                    if (x.mn == "call" || x.mn == "jmp" && c.term is not ("jmp" or "switch")) return true;
                    if (written(x).Contains(q) || x.mn == "ret") {
                        stop = true;
                        break;
                    }
                    k += 1;
                }
                if (!stop)
                    foreach (long i in c.succ)
                        if (!seen.Has(i)) {
                            seen.Add(i);
                            todo.Add((B0[i].start, B0[i]));
                        }
            }
            return false;
        }
        /// <summary>scratch registers read in block i before anything writes them</summary>
        // rclow.py:5624
        public Set<string> livein(long i) {
            Set<string> @out = [], had = [];
            for (long k = B0[i].start; k < B0[i].end; k++) {
                @out.Update(reads(ins[k]) - had);
                had.Update(written(ins[k]));
                if (ins[k].mn == "call") break;
            }
            return @out;
        }
        /// <summary>rax was not taken for a value behind the last place that fills it: the function returns what lies there</summary>
        // rclow.py:5634
        public bool skipsrax(Lst<St> R) {
            Set<long> seen = []; Lst<(long, long)> todo = [.. R.Select(s => (blk[s.k], s.k - 1))];
            while (todo.Count > 0) {
                var (i, j) = todo.Pop();
                var b = B0[i];
                bool stop = false;
                while (j >= b.start) {
                    var x = ins[j];
                    if (reads(x).Has("rax") || written(x).Contains("rax") || x.mn == "call") {
                        // an int widened in another register: the short new value would have stayed in eax
                        if (x.mn == "mov" && x.ops[0].k == x.ops[1].k && x.ops[1].k == "r" && x.ops[1].reg == "rax" && rcfn.VOLATILE.Cut(1, 7).Contains(x.ops[0].reg!)) {
                            string q_ = x.ops[0].reg!; long? n = next(chain(j).Select(n => (long?)n), null);
                            Lst<long> U = [.. range(j + 1, b.end).Where(k => reads(ins[k]).Has(q_))];
                            if (U.Count > 0 && n is not null && !written(ins[n.Value]).Contains("rax") &&
                                !(q_ == "rcx" && any(U, k => bycl(ins[k]))) &&
                                all(b.succ, i => !livein(i).Has(q_) || B0[i].pred.Count == 1)) return true;
                        }
                        stop = true;
                        break;
                    }
                    string? q = chosen(j);
                    if (q is not (null or "rax") && (j == b.start || !reads(ins[j - 1]).Has("rax"))) {
                        Lst<long> U = [.. range(j + 1, b.end).Where(k => reads(ins[k]).Has(q))];
                        if (U.Count > 0 && gone(q, U[-1], b) && !passed(q, j, b) &&
                            !any(ins.Cut(j + 1, j + 17), y => y.mn == "mov" && y.ops[0].k == y.ops[1].k && y.ops[1].k == "r" && y.ops[0].reg == "rax")) return true;       // (a window in front of a copy into rax)
                    }
                    j -= 1;
                }
                if (!stop)
                    foreach (long p in b.pred)
                        if (!seen.Has(p)) {
                            seen.Add(p);
                            todo.Add((p, B0[p].end - 1));
                        }
            }
            return false;
        }
        /// <summary>rax was not taken for a value although nothing touches it until the constant of the return is put there: the variable
        /// that is returned got this constant further up -> text of the constant or None</summary>
        // rclow.py:5667
        public long? early() {
            if (opts.Get("early") == "0" || ret is null || ret.Value.Item1 is 5 or 12) return null;
            Set<long> found = [];
            foreach (var b in B0.Values) {
                if (b.end <= b.start || ins[b.end - 1].mn != "ret") continue;
                long? c = null;
                long j;
                for (j = b.end - 1; j > b.start - 1; j--) {
                    var x = ins[j];
                    if (written(x).Contains("rax")) {
                        if (x.mn == "xor" && x.ops[0].k == x.ops[1].k && x.ops[1].k == "r" && x.ops[0].reg == x.ops[1].reg) c = 0;
                        else if (x.mn == "mov" && x.ops[1].k == "i" && x.ops[0].k == "r") c = x.ops[1].val;
                        break;
                    }
                    if (reads(x).Has("rax") && x.mn != "ret") break;
                }
                if (c is null) continue;
                Set<long> seen = []; Lst<(long, long)> todo = [(b.idx, j - 1)];
                while (todo.Count > 0) {
                    (long i, j) = todo.Pop();
                    var a = B0[i];
                    bool stop = false;
                    while (j >= a.start) {
                        var x = ins[j];
                        if (reads(x).Has("rax") || written(x).Contains("rax") || x.mn == "call") {
                            stop = true;
                            break;
                        }
                        string? q = chosen(j);
                        if (q is not (null or "rax") && !window("rax", j) && !behind("rax", j) && (j == a.start || !(
                            reads(ins[j - 1]).Has("rax") || written(ins[j - 1]).Contains("rax")) && ins[j - 1].mn != "call")) {
                            Lst<long> U = [.. range(j + 1, a.end).Where(k => reads(ins[k]).Has(q))];
                            if (U.Count > 0 && gone(q, U[-1], a) && !passed(q, j, a)) found.Add(c.Value);
                        }
                        j -= 1;
                    }
                    if (!stop)
                        foreach (long p in a.pred)
                            if (!seen.Has(p)) {
                                seen.Add(p);
                                todo.Add((p, B0[p].end - 1));
                            }
                }
            }
            return found.Count == 1 ? found.Pop() : null;
        }
        /// <summary>NColor (NColPrioritizeCandidates 10184d70) serves the shorter of two one-block lifetimes first, and the first one
        /// gets the first free register of rax rcx rdx r8 r9 r10 r11.  In `mov [p+c], v` with p and v both made for this store
        /// alone both end here, so the one loaded LAST in front of the scheduler has the earlier register.  The compiler loads
        /// the address of a store before a value that is a plain place in memory; v in the later register: the value was loaded
        /// first, it stood in a variable of its own -> {instruction that loads v}</summary>
        // rclow.py:5711
        public Set<long> valuefirst() {
            if (_vf is not null) return _vf;
            _vf = []; var I = ins;
            Lst<string> W = ["rax", "rcx", "rdx", "r8", "r9", "r10", "r11"];
            foreach (var b in fn.blocks)
                for (long u = b.start; u < b.end; u++) {
                    var x = I[u];
                    if (x.mn != "mov" || x.ops[0].k != "m" || x.ops[1].k != "r" || x.ops[0].index is not null) continue;
                    string p = x.ops[0].@base!, v = x.ops[1].reg!;
                    if (!W.Contains(p) || !W.Contains(v) || W.Index(v) < W.Index(p)) continue;
                    Dict<string, long> D = new();
                    foreach (string r in (string[])[p, v]) {
                        long k = u - 1;
                        while (k >= b.start && !written(I[k]).Contains(r) && !reads(I[k]).Has(r) && I[k].mn != "call") k -= 1;
                        if (k >= b.start && I[k].mn == "mov" && I[k].ops[0].k == "r" && I[k].ops[0].reg == r && I[k].ops[1].k == "m") D[r] = k;
                    }
                    if (D.Count < 2) continue;
                    long lo = min(D.Values);                          // p's register was free for v as well, on both sides
                    if (any(range(max(b.start, lo), u), k => k != D[p] && (reads(I[k]).Has(p) || written(I[k]).Contains(p)))) continue;
                    if (reads(I[D[p]]).Has(v) || reads(I[D[v]]).Has(p) || !gone(p, u, b) || !gone(v, u, b)) continue;
                    _vf.Add(D[v]);
                }
            return _vf;
        }
        /// <summary>is r not read any more behind instruction u?  Looked at up to the end of the block and in the blocks behind it</summary>
        // rclow.py:5746
        public bool gone(string r, long u, rcfn.Block b) {
            Lst<(long, rcfn.Block)> todo = [(u + 1, b)]; Set<long> seen = [];
            while (todo.Count > 0) {
                var (k, c) = todo.Pop();
                bool stop = false;
                while (k < c.end) {
                    if (reads(ins[k]).Has(r) && ins[k].mn is not ("call" or "ret")) return false;
                    if (written(ins[k]).Contains(r) || ins[k].mn == "call") {
                        stop = true;
                        break;
                    }
                    k += 1;
                }
                if (!stop)
                    foreach (long i in c.succ)
                        if (!seen.Has(i)) {
                            seen.Add(i);
                            todo.Add((B0[i].start, B0[i]));
                        }
            }
            return true;
        }
        /// <summary>the definitions of `earlier` go in front of the statement that reads the register last</summary>
        // rclow.py:5764
        public void prior() {
            priors = 0;
            foreach (var (d, k) in earlier())
                foreach (var b in B.Values) {
                    Lst<long> P = [.. enumerate(b.S).Where(t => t.x.k == d && t.x.kind == "def").Select(t => t.i)];
                    if (P.Count != 1) continue;
                    long j = P[0];
                    long i = next(enumerate(b.S).Where(t => t.x.k >= k).Select(t => t.i), j);
                    if (i < j && moves(b.S[j].e!, b.S, i - 1, j) &&
                        !any(b.S.Cut(i, j), s => s.d == b.S[j].d || any(s.nodes(), n => n.op == "r" && n.x == b.S[j].d))) {
                        b.S.Insert(i, b.S.Pop(j));
                        priors += 1;
                    }
                    break;
                }
        }
        /// <summary>the address of a table is made for its store alone and lies in rax, the 0 for other stores in a register behind rax:
        /// both were alive together (a 0 that is first used later would have found rax free again and taken it), so a store of 0
        /// stands in front of the store of the address in the source.  The scheduler hides that, the registers do not</summary>
        // rclow.py:5780
        public void zerofirst() {
            var (W, I) = (WALK, ins);
            foreach (var b in B0.Values)
                for (long z = b.start; z < b.end; z++) {
                    var x = I[z];
                    if (x.mn != "xor" || x.ops[0].k != "r" || x.ops[1].k != "r" || x.ops[0].reg != x.ops[1].reg || !W.Cut(1).Contains(x.ops[0].reg!)) continue;
                    string q = x.ops[0].reg!; Lst<long> U = []; long k = z + 1;
                    while (k < b.end && !written(I[k]).Contains(q) && I[k].mn != "call") {
                        if (reads(I[k]).Has(q)) U.Add(k);
                        k += 1;
                    }
                    if (U.Count == 0 || k < b.end && I[k].mn == "call" || any(U, u => I[u].mn != "mov" || I[u].ops[0].k != "m" || I[u].ops[1].k != "r" ||
                        I[u].ops[1].reg != q) || window("rax", z) &&
                        any(range(b.start, z), j => I[j].mn == "mov" && I[j].ops[0].k == I[j].ops[1].k && I[j].ops[1].k == "r" && I[j].ops[1].reg == "rax")) continue;
                    for (long j = b.start; j < U[-1]; j++) {
                        if (I[j].mn != "lea" || I[j].ops[0].reg != "rax" || I[j].ops[1].@base != "rip") continue;
                        Lst<long> T = [.. range(j + 1, b.end).Where(i => I[i].mn != "ret" && (reads(I[i]).Has("rax") || written(I[i]).Contains("rax")))];
                        if (T.Count == 0 || I[T[0]].mn != "mov" || I[T[0]].ops[0].k != "m" || !reads(I[T[0]]).Has("rax") ||
                            I[T[0]].ops[0].@base == "rax" || T.Count > 1 && reads(I[T[1]]).Has("rax")) continue;
                        if (any(range(z, U[-1]), j2 => j2 != T[0] && !(T.Count == 2 && j2 == T[1] && I[b.end - 1].mn == "ret") &&
                            j2 != j && (reads(I[j2]).Has("rax") || written(I[j2]).Contains("rax")))) continue;      // rax had another value in the life of the 0
                        swapzero(T[0], U);
                        break;
                    }
                }
        }
        // rclow.py:5811  (types not seen at run time)
        public void swapzero(long t, Lst<long> U) {
            foreach (var b in B.Values) {
                long? i_ = next(enumerate(b.S).Where(q => q.x.k == t && q.x.kind == "store").Select(q => (long?)q.i), null);
                if (i_ is not long i) continue;
                Lst<long> Z = [.. enumerate(b.S).Where(q => U.Contains(q.x.k) && q.x.kind == "store").Select(q => q.i)];
                if (Z.Count > 0 && Z[0] > i && b.S[i].dn.op == "m" && all(enumerate(b.S.Cut(i, Z[0] + 1), i), q =>
                        q.x.kind == "store" && q.x.dn.op == "m" && q.x.e!.op is "c" or "sa" or "ga" or "f" || q.i == i) &&
                    !any(b.S.Cut(i, Z[0]), s => alias(b.S[Z[0]].dn, s.dn))) {
                    b.S.Insert(i, b.S.Pop(Z[0]));
                    zeros += 1;
                }
            }
        }
        /// <summary>A variable that only ever holds what lies in one place of memory (every definition loads the place or is stored there at
        /// once) is the place itself: the optimizer kept its value in a register over the join (SSA partial availability, section 10).
        /// The sign in the bytes: the value is computed in a register of its own and copied into the one that is carried on</summary>
        // rclow.py:5823
        public void carry() {
            foreach (long w in list(dfn)) {
                scan();
                var D = dfnof(w);
                if (D.Count < 2 || pweb.Contains(w)) continue;
                Lst<(long, long, St)> LD = [.. D.Where(d => d.Item3.e!.op == "m" && d.Item3.e.T.n == size[w])];
                Lst<(long, long, St)> SD = [.. D.Where(d => !LD.Contains(d))];
                if (LD.Count == 0 || SD.Count == 0) continue;
                var M = LD[0].Item3.e!;
                if (M.mem.so is not null || any(LD, d => repr(d.Item3.e) != repr(M)) || any(M.a, n => n is not null && n.op != "r") ||
                    any(M.a, n => n is not null && (dfnof(n.i).Count + (pweb.Contains(n.i) ? 1 : 0) != 1 || n.i == w))) continue;
                Lst<(long, St, St)> P = [];                                            // definition -> its store
                foreach (var (i, k, d) in SD) {
                    var S = B[i].S;
                    for (long j = k + 1; j < S.Count; j++) {
                        var q = S[j];
                        if (q.kind == "store" && q.dn.op == "m" && q.x != "vol" && place(q.dn) == place(M)) {
                            if (q.e!.op == "r" && q.e.i == w) P.Add((i, d, q));
                            break;
                        }
                        if (q.kind == "def" && q.dw == w || any(q.trees(), effect) || any(q.nodes(), n => n.op == "m" && alias(n, M))) break;
                    }
                }
                if (P.Count != SD.Count) continue;
                long seen = 0;
                foreach (var (i, d, q) in P) {
                    var a = ins[d.k];
                    seen += d.e!.op != "r" && a.mn == "mov" && a.ops[0].k == "r" && a.ops[1].k == "r" ? 1 : 0;
                }
                if (seen == 0 && opts.Get("carry") != "all") continue;
                var own = set(P.Select(t => new Id(t.Item3)));
                var kill = set(sts().Where(q => !own.Has(new(q)) && (
                    any(q.trees(), effect) || q.kind == "store" && (q.dn.op != "m" || alias(q.dn, M)))).Select(q => new Id(q)));
                var ok = holds(set(D.Select(d => new Id(d.Item3))), kill);
                if (!all(useof(w), t => ok.Has((t.Item1, t.Item2)))) continue;
                var drop = set(P.Select(t => new Id(t.Item3))) | set(LD.Select(d => new Id(d.Item3)));
                foreach (var (i, k, q, n) in useof(w))
                    if (!drop.Has(new(q))) n.set(new N("m", M.a.Select(a => a?.copy()), (n.T.c != 0 ? n.T.c : M.T.c, n.T.n), M.x));
                foreach (var (i, d, q) in P) {
                    var S = B[i].S;
                    S[next(enumerate(S).Where(t => ReferenceEquals(t.x, d)).Select(t => t.i))] = new St("store", q.d, d.e, d.k, q.x);
                }
                foreach (long i in order) B[i].S = [.. B[i].S.Where(x => !drop.Has(new(x)))];
                carries += 1;
            }
            scan();
        }
        // rclow.py:5879
        public static (string, long, long, long?, long?, long) place(N m) => (repr(m.a), m.mem.s, m.mem.d, m.mem.va, m.mem.so, m.T.n);
        /// <summary>the blocks in source order: arms in front of their join, loops in one piece, exits behind them.  The place
        /// in the bytes is the work of FgDFOReorderLoopRecogEx and of the late flow steps.</summary>
        // rclow.py:5882
        public void natural() {
            Lst<long> V = [.. order.Where(i => B[i].S.Count > 0 && B[i].S[-1].kind == "ret" && B[i].S[-1].e is null)];
            if (V.Count > 1) {                                       // the ways out of a void function are one place
                long end = V[-1];
                if (B[end].S.Count > 1) {
                    var q = new Blk(max(B) + 1);
                    (q.S, q.term) = ([B[end].S.Pop()], "ret");
                    B[q.id] = q;
                    order.Add(q.id);
                    B[end].next = q.id;
                    end = q.id;
                }
                foreach (long i in V)
                    if (i != end && B[i].S.Count > 0 && B[i].S[-1].kind == "ret") {
                        B[i].S.Pop();
                        B[i].next = end;
                    }
            }

            long skip(long i) {                                      // a block without statements is only a jump
                Set<long> seen = [];
                while (B[i].S.Count == 0 && B[i].next is not null && !seen.Has(i)) {
                    seen.Add(i);
                    i = B[i].next!.Value;
                }
                return i;
            }
            foreach (var b in B.Values) {
                if (b.next is not null) b.next = skip(b.next.Value);
                foreach (var s in b.S)
                    if (s.kind == "br") s.x = skip((long)s.x);
                    else if (s.kind == "sw") s.x = new Tup([Val.Of(new Lst<Val>(s.x[0].As<Lst<Val>>()!.Select(t => (Val)skip((long)t)))), s.x[1].IsNone ? Val.None : skip((long)s.x[1]), .. ((Tup)s.x).Cut(2)]);
            }
            long first = skip(order[0]);
            Dict<long, Lst<long>> succ; Dict<long, long> at;

            Dict<long, Lst<long>> reach() {
                Dict<long, Lst<long>> succ = new(); Lst<long> todo = [first];
                while (todo.Count > 0) {
                    long i = todo.Pop();
                    if (!succ.Has(i)) {
                        succ[i] = goes(i);
                        todo.AddRange(succ[i]);
                    }
                }
                return succ;
            }

            // (ways out of a loop, the block where it goes on)
            (Lst<(long, long)>, long?) follow(long h, Set<long> L) {
                Lst<(long i, long t)> @out = [.. sorted(L, i => at[i]).SelectMany(i => succ[i].Where(t => !L.Has(t)).Select(t => (i, t)))];
                Lst<long> T = [.. @out.Where(q => succ[q.i].Contains(h)).Select(q => q.t), .. @out.Where(q => q.i == h).Select(q => q.t)];
                T.AddRange(new Counter<long>(@out.Select(q => q.t)).MostCommon().Select(q => q.k));
                return (@out, T.Count > 0 ? T[0] : null);
            }
            succ = reach();
            var keep = order; order = [first, .. order.Where(i => i != first)];
            at = enumerate(keep).ToDict(t => t.x, t => t.i);
            var (LP, dom) = loops(succ);
            foreach (long h in sorted(LP, h => LP[h].Count)) {        // `return x;` inside a loop: a statement of its own
                var L = LP[h];
                long? F = follow(h, L).Item2;
                foreach (long i in sorted(L)) {
                    var b = B[i];
                    var s = b.S.Count > 0 ? b.S[-1] : null;
                    if (s is null || s.kind != "br") continue;
                    foreach (long? t_ in (long?[])[(long)s.x, b.next]) {
                        if (t_ is not long t || t == F || L.Has(t) || B[t].S.Count != 1 || B[t].S[0].kind != "ret" ||
                            B[t].S[0].e is null || count(succ, p => succ[p].Contains(t)) < 2) continue;
                        var r = B[t].S[0];
                        var q = new Blk(max(B) + 1);
                        (q.S, q.term) = ([new St("ret", default, r.e!.copy(), r.k)], "ret");
                        B[q.id] = q;
                        keep.Insert(keep.Index(t), q.id);
                        if (s.x == t) s.x = q.id;
                        else b.next = q.id;
                    }
                }
            }
            at = enumerate(keep).ToDict(t => t.x, t => t.i);
            succ = reach();
            order = [first];
            (LP, dom) = loops(succ);
            var own = LP.ToDict(h => h, h => LP[h].Copy());
            Dict<long, long> main = new();                              // where a loop goes on
            Set<long> arm = [];                                         // ways out of a loop that stand inside it: return, break
            foreach (long h in sorted(LP, h => LP[h].Count)) {
                var L = own[h];
                var (@out, F) = follow(h, L);
                if (F is not null) main[h] = F.Value;
                foreach (long t in once(@out.Where(q => q.Item2 != F).Select(q => q.Item2))) {
                    var R_ = set(succ.Where(b => dom[b].Has(t)));
                    if (F is not null && R_.Has(F.Value) || !R_.IsDisjoint(L) || any(succ, p => succ[p].Contains(t) && !L.Has(p) && !R_.Has(p))) continue;
                    arm.Add(t);
                    foreach (long g in LP)
                        if (L <= own[g]) LP[g].Update(R_);
                }
            }
            Lst<long> post = []; Set<long> seen = [];
            var inn = succ.ToDict(i => i, i => LP.Items.Where(q => q.v.Has(i)).Select(q => q.k).ToLst());

            (long, bool, long, long) rank(long i, long t) {
                long @out = count(inn[i], h => !LP[h].Has(t));          // leaves how many loops
                return (-@out, arm.Has(t), t == B[i].next ? 1 : 0, -at[t]);
            }
            Lst<(long, IEnumerator<long>)> st = [(first, sorted(succ[first], t => rank(first, t)).GetEnumerator())];
            seen.Add(first);
            while (st.Count > 0) {
                var (i, it) = st[-1];
                if (!it.MoveNext()) {
                    post.Add(i);
                    st.Pop();
                } else if (it.Current is var t && !seen.Has(t)) {
                    seen.Add(t);
                    st.Add((t, sorted(succ[t], q => rank(t, q)).GetEnumerator()));
                }
            }
            Lst<long> R = [.. reversed(post)];
            foreach (long h in sorted(LP, h => -LP[h].Count)) {
                var L = LP[h];
                Lst<long> p = [.. enumerate(R).Where(t => L.Has(t.x)).Select(t => t.i)];
                if (p.Count > 0 && p[-1] - p[0] + 1 != p.Count) {
                    var (a, z) = (p[0], p[-1] + 1);
                    R.SetCut(a, z, [.. R.Cut(a, z).Where(i => L.Has(i)), .. R.Cut(a, z).Where(i => !L.Has(i))]);
                }
            }
            Lst<long> old = [.. keep.Where(i => succ.Has(i))];
            placed = R != old;
            if (opts.Get("place") == "0") R = old;
            if (opts.Get("place") != "0") R = landings(R, LP, main.Copy());
            order = R;
            B = R.ToDict(i => i, i => B[i]);
            foreach (var (n, i) in enumerate(R)) {
                var b = B[i];
                b.succ = goes(i);
                long? f = n + 1 < R.Count ? R[n + 1] : null;
                if (b.next is not null && b.next != f && b.S.Count > 0 && b.S[-1].kind == "br" && b.S[-1].x == f && b.S[-1].e!.op == "cmp") {
                    var s = b.S[-1];
                    s.e = new N("cmp", s.e!.a, s.e.T, INV[s.e.i]);
                    (s.x, b.next) = (b.next, f);
                }
            }
            foreach (long i in R) B[i].pred = [.. R.Where(p => B[p].succ.Contains(i))];
            scan();
        }
        /// <summary>the variable a node reads as a whole, or None</summary>
        // rclow.py:6023
        public static long? var(N n) {
            while (n.op == "cv" && n.T.n == n.a[0]!.T.n) n = n.a[0]!;
            return n.op == "r" ? n.i : null;
        }
        /// <summary>[(block, branch, outcome)] of the tests whose outcome the assertions of the optimizer give: a variable an access
        /// goes through is not 0 behind it, a comparison holds on a way behind it that has no other entrance
        /// (GdfInsertAssertions 100c0280, GdfInsertAssertion 100bf0f0); where ways meet, what holds on all of them</summary>
        // rclow.py:6029
        public Lst<(long, St, bool)> facts() {
            var succ = order.ToDict(i => i, goes);
            var pred = order.ToDict(i => i, i => order.Where(p => succ[p].Contains(i)).ToLst());

            (long, bool, Int, long)? key(N e) {
                var (v, b) = (Lift.var(e.a[0]!), e.a[1]!);
                if (v is null) return null;
                Int? u = b.op == "c" ? (Int)b.x : Lift.var(b);
                return u is null ? null : (v.Value, b.op == "c", u.Value, e.T.n);
            }

            Dict<long, Dict<(long, bool, Int, long), Set<char>>> run(long i, Dict<(long, bool, Int, long), Set<char>> F, Lst<(long, St, bool)>? @out = null) {
                F = F.Copy();
                St? s;
                foreach (var s_ in B[i].S) {
                    s = s_;
                    var D = set(s.nodes().Where(n => n.op == "m" && n.a[0] is not null && n.a[1] is null).Select(n => Lift.var(n.a[0]!)));
                    if (@out is not null && s.kind == "br" && s.e!.op == "cmp" && s.e.T.c != 5) {
                        var (W, f) = (set(REL[s.e.i]), key(s.e) is { } q ? F.Get(q) : null);
                        if (Py.on(f) && (f <= W || (f & W).Count == 0)) @out.Add((i, s, f <= W));
                    }
                    if (s.kind == "def") {
                        foreach (var k in F.Where(k => k.Item1 == s.dw || !k.Item2 && k.Item3 == s.dw).ToLst()) F.Del(k);
                        long? u = Lift.var(s.e!);
                        if (u is not null && u != s.dw) F.Update(F.Items.Where(t => t.k.Item1 == u).Select(t => ((s.dw, t.k.Item2, t.k.Item3, t.k.Item4), t.v)).ToLst());
                        D.Discard(s.dw);
                    }
                    foreach (long? v in D) if (v is not null) F[(v.Value, true, 0, 8)] = ['<', '>'];
                }
                var G = succ[i].ToDict(q => q, q => F);
                s = B[i].S.Count > 0 ? B[i].S[-1] : null;
                if (s is not null && s.kind == "br" && s.e!.op == "cmp" && s.e.T.c != 5 && s.x != B[i].next) {
                    var (k, W) = (key(s.e), set(REL[s.e.i]));
                    foreach (long q in succ[i])
                        if (k is not null && pred[q].Count == 1) {
                            var w = s.x == q ? W : new Set<char>("<=>") - W;
                            var x = w & F.Get(k.Value, w);
                            G[q] = F.Copy();
                            G[q][k.Value] = x.Count > 0 ? x : w;
                        }
                }
                return G;
            }
            Dict<long, Dict<(long, bool, Int, long), Set<char>>> IN = new(); IN[order[0]] = new(); Lst<long> work = [order[0]];
            while (work.Count > 0) {
                long i = work.Pop(0);
                foreach (var (q, G) in run(i, IN[i]).Items) {
                    var o = IN.Get(q);
                    var m = o is null ? G : new(o.Where(k => G.Has(k) && (o[k] | G[k]).Count < 3).Select(k => (k, o[k] | G[k])));
                    if (m != o) {
                        IN[q] = m;
                        if (!work.Contains(q)) work.Add(q);
                    }
                }
            }
            Lst<(long, St, bool)> @out = [];
            foreach (long i in order) if (IN.Has(i)) run(i, IN[i], @out);
            return @out;
        }
        /// <summary>a test whose outcome the optimizer knows is gone in the bytes; one that is there was of another variable: the
        /// value was computed again, or it is the result of an inlined function (r = v on the way that found it, r = 0 on
        /// the others) that the caller put into a variable of its own.  A test against a negative constant: the two tests are
        /// of different signedness (an index searched as int, taken over as unsigned).  how: "" again where that is possible, else the result
        /// variable; res = always the result variable; 0 = left as they are.  -> number of such tests</summary>
        // rclow.py:6086
        public long vain(string how) {
            Set<Id> done = []; long n = 0;
            flip = [];
            while (true) {
                Lst<(long, St, bool?)> H = [.. facts().Where(t => t is var (q, s, @out) && !done.Has(new(s)) && s.e!.i is 1 or 2 &&
                    s.e.a[1]!.op == "c" && @out == (s.e.i == 2) && Lift.var(s.e.a[0]!) is not null).Select(t => (t.Item1, t.Item2, (bool?)true))];
                H.AddRange(kept().Where(t => !done.Has(new(t.Item2))).Select(t => (t.Item1, t.Item2, (bool?)false)));
                if (opts.Get("below") != "0")
                    H.AddRange(facts().Where(t => t is var (q, s, @out) && !done.Has(new(s)) && s.e!.i is 1 or 2 &&
                        s.e.a[1]!.op == "c" && s.e.a[1]!.x == 0 && @out == (s.e.i == 1) && Lift.var(s.e.a[0]!) is not null).Select(t => (t.Item1, t.Item2, (bool?)null)));
                if (H.Count == 0) return n;
                var (q, s, al) = H[0];
                done.Add(new(s));
                long v = Lift.var(s.e!.a[0]!)!.Value;
                if (al is null) {
                    n += below(v, q, s, how != "0") ? 1 : 0;
                    continue;
                }
                var c = s.e.a[1]!;
                if (how is "" or "new" && s.e.i is 1 or 2 && c.op == "c" && (Int)c.x < 0 && s.e.T.n >= 4) {
                    flip.Add(s);                           // Tuple::CmpLeafs: -1 and 0xffffffff are different constants
                    if (how == "") {
                        n += 1;
                        continue;
                    }
                }
                string how_ = how == "new" ? "" : how;
                if (al.Value && how_ == "" && opts.Get("zero2") != "0" && loopguard(v, q, s)) {
                    s.e = new N("cmp", [s.e.a[0], C(0, s.e.T.n)], (2, s.e.T.n), s.e.i == 2 ? 4 : 5);
                    anew(v, q, s, true);
                    n += 1;
                    continue;
                }
                if (!al.Value && twins(q, s, how_ == "") || how_ is not ("res" or "two" or "again") && anew(v, q, s, how_ == "") ||
                    al.Value && how_ is not ("res" or "again") && opts.Get("two") != "0" && twoload(v, q, s, how_ is "" or "two") ||
                    how_ is not ("res" or "two") && opts.Get("again") != "0" && again(v, q, s, how_ is "" or "again") ||
                    (al.Value ? found(v, q, s, how != "0") : copied(v, q, s, how != "0"))) n += 1;
            }
        }
    }
}
