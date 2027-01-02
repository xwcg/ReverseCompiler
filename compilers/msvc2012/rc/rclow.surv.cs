/// <summary>rclow: a test that is still in the bytes though its outcome is known on one way to it</summary>
public static partial class rclow {
    public partial class Lift {
        /// <summary>RC_OFF=name,name: rules of this file switched off for a whole run</summary>
        static readonly Set<string> OFF = new((Environment.GetEnvironmentVariable("RC_OFF") ?? "").Split(',')); bool off(string name) => opts.Get(name) == "0" || OFF.Has(name);
        /// <summary>how many first tests latefact() gave their constant from a variable</summary>
        public long limits;
        /// <summary>`test r,r; jle X; .. test r,r; cmovs r,0`: behind r > 0 the optimizer knows that r < 0 does not hold and takes such a test out (GdfInsertAssertion 100bf0f0 writes the fact with the operands the first test has at that moment, the sweep finds it by its
        /// operands and their order).  The second test is there, so the first one was no test of r against this constant when the facts were written: its constant was a value that the sweep itself found, and stood on the left, `limit &lt; r` (`if (capacity &lt; n) n = max(n, 2 * capacity)` of a list that was
        /// just made).  The first test gets it from a variable.  Only for two order relations that are neither the same nor the opposite of each other: those go by GoptConstantFoldCompareBlk 101119f0, whatever the order of the operands is.  Option limf: "0" off</summary>
        // probes: runs/low/claude/pr/g_rel.cpp, g_rel2.cpp
        void latefact() {
            limits = 0; if (off("limf")) return; var done = new HashSet<St>(ReferenceEqualityComparer.Instance);
            while (true) {
                var hit = facts().Where(t => !done.Contains(t.Item2) && t.Item2.e!.i is >= 3 and <= 6 && t.Item2.e.a[1]!.op == "c" && Lift.var(t.Item2.e.a[0]!) is not null).Select(t => ((long, St)?)(t.Item1, t.Item2)).FirstOrDefault(); if (hit is not var (q, s)) return; done.Add(s);
                long v = Lift.var(s.e!.a[0]!)!.Value; var c = s.e.a[1]!; var (_, dom) = loops(order.ToDict(i => i, i => goes(i))); (long d, St t)? first = null;
                foreach (long d in dom[q].Where(d => d != q && B[d].S.Count > 0 && B[d].S[-1] is { kind: "br", e: { op: "cmp" } }).OrderByDescending(d => dom[d].Count)) {
                    var t = B[d].S[-1]; var e = t.e!; if (e.i is < 3 or > 6 || e.T != s.e.T || e.a[1]!.op != "c" || (Int)e.a[1]!.x != (Int)c.x || Lift.var(e.a[0]!) != v || t.x == B[d].next) continue; bool taken = dom[q].Contains((long)t.x), other = B[d].next is long n9 && dom[q].Contains(n9); if (taken == other) continue;
                    var F = new Set<char>(REL[e.i]); if (!taken) F = ALL - F; var W = new Set<char>(REL[s.e.i]); if (F.Count != 1 || F == W || F == ALL - W) continue; first = (d, t); break;
                }
                if (first is not var (at, u)) continue;
                long w = @new((u.e!.T.c, u.e.T.n)); var old = u.e; B[at].S.Insert((int)B[at].S.Count - 1, new St("def", w, new N("c", [], old.T, old.a[1]!.x), u.k)); u.e = new N("cmp", [new N("r", [], old.T, w), old.a[0]], old.T, old.i switch { 3 => 4, 4 => 3, 5 => 6, _ => 5 }); limits++; scan();
            }
        }
        /// <summary>how many places viamember() gave a pointer to the member</summary>
        public long thrus;
        /// <summary>`or [p+C],2; .. test p,p; je ..`: behind an access through a pointer the optimizer knows that the pointer is not 0 and takes the test out (GdfInsertAssertions 100c0280: the pointer has to be a variable of the source, or one plus a constant).  The test is there, so the access went
        /// through another variable: the address of the member, `r = &amp;p->m` (`this` of an expanded function of the member).  The accesses that every way to the test has passed go through such a variable, one for each block and offset.  It has to be read twice, or have an assertion
        /// behind it: GoptSingleUseCopyProp 1010c770 puts it back into a single reader.  Not when one of these accesses is to offset 0, the pointer itself.  Option thru: "0" off</summary>
        // probes: runs/low/claude/pr/g_np.cpp (b3, b4 keep the test, twelve other forms lose it)
        void viamember() {
            thrus = 0; if (off("thru") || fn.eh is not null) return; scan(); var done = new HashSet<St>(ReferenceEqualityComparer.Instance);
            while (true) {
                var hit = facts().Where(t => !done.Contains(t.Item2) && t.Item2.e is { T.n: 8 } e && e.i is 1 or 2 && e.a[1] is { op: "c" } c && c.x == 0 && t.Item3 == (e.i == 2) && Lift.var(e.a[0]!) is not null).Select(t => ((long, St)?)(t.Item1, t.Item2)).FirstOrDefault(); if (hit is not var (q, s)) return; done.Add(s);
                long v = Lift.var(s.e!.a[0]!)!.Value; long at = B[q].S.Index(s); var kill = ids(dfn.Get(v, []).Select(d => d.Item3)); var L = new Lst<Spot>();
                foreach (var a in spots().Get(v, [])) if (a.s != s && holds([new(a.s)], kill).Has((q, at))) L.Add(a);
                if (L.Count == 0 || L.Any(a => a.n.mem.d == 0 || a.s.x == "vol")) continue;
                foreach (var g in L.GroupBy(a => (a.i, a.n.mem.d)).ToList()) {
                    var G = g.OrderBy(a => a.j).ToLst(); var S = B[g.Key.i].S; long j0 = G[0].j; if (range(j0, G[-1].j).Any(j => S[j].kind == "def" && S[j].d.IsInt && S[j].dw == v)) continue;
                    long w = @new((2, 8)); foreach (var a in G) { a.n.a = [new N("r", [], (0, 8), w), null]; a.n.x = new Mem(0, 0, a.n.mem.va, null); }
                    int to = (int)S.Index(G[0].s); S.Insert(to, new St("def", w, new N("b", [new N("r", [], (0, 8), v), C(g.Key.d, 8)], (0, 8), ADD), G[0].s.k)); if (G.Count == 1) S.Insert(to + 1, new St("eff", default, new N("in", [C(1, 4)], (8, 0), "__assume"), G[0].s.k)); thrus++;
                }
                scan();
            }
        }
        /// <summary>how many places readagain() read as volatile</summary>
        public long volats;
        /// <summary>how many places loadedtwice() read as volatile</summary>
        public long vlds;
        /// <summary>frame cells read as volatile locals (the frame scan in rclow.cs) and how many accesses volframe() marked</summary>
        public Set<long> volcells = []; public long vlos;
        void volframe() {
            vlos = 0; if (volcells.Count == 0) return;
            foreach (var s in sts().ToList()) {
                if (s.kind == "store" && s.dn is { op: "m" } dm && dm.mem.so is long ds && volcells.Contains(ds)) { s.x = "vol"; vlos++; }       // the store is volatile too (rclow.c.cs: store x "vol")
                foreach (var n in s.nodes().ToList()) if (n is { op: "m" } && n.mem.so is long so && volcells.Contains(so) && !(s.kind == "store" && ReferenceEquals(n, s.dn))) { n.set(new N("vol", [n.copy()], n.T)); vlos++; }
            }
        }
        /// <summary>A global place loaded by a `mov` of its own while the value of an earlier load of it in the same block still stands in that load's register, with nothing between that writes memory: the compiler read it again although the
        /// value was there.  The optimizer's value numbering joins two reads of a place nobody writes in between, and the allocator never reloads a value that a register still holds (NColExtraLoad 100c9bc0 loads only a value without a register);
        /// a volatile read keeps its own load (MscConvertVolatileOps 100974a0, Volatilize 10099400: ch12 12.4, 12.8).  All reads of the place are volatile then.  Probe runs/low/claude/leafold/vo.cpp v1.  A fence ends the stretch; `_ReadWriteBarrier`
        /// leaves no instruction and gives the same bytes as a volatile place (review 8, runs/low/review8/vl.cpp vl1): the text with volatile is exact for the function, but the place is not volatile elsewhere.  Option vld: "0" off</summary>
        void loadedtwice() {
            vlds = 0; if (opts.Get("vld") == "0") return; var K = new HashSet<long>();
            foreach (var b in fn.blocks) {
                var seen = new Dictionary<(long, long), (long k, string r)>();
                for (long k = b.start; k < b.end; k++) {
                    var x = ins[k]; bool mov = x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == "r" && x.ops[1].k == "m" && x.ops[1].target is long;
                    if (mov) { var key = (x.ops[1].target!.Value, x.ops[1].w); if (seen.TryGetValue(key, out var f) && ins[f.k].ops[0].reg == f.r) K.Add(key.Item1); else seen[key] = (k, x.ops[0].reg!); }
                    bool store = x.mn == "call" || x.@lock || x.rep || x.mn is "xchg" or "cmpxchg" or "xadd" or "movs" or "stos" or "mfence" or "lfence" or "sfence" || x.ops.Count > 0 && x.ops[0].k == "m" && x.mn is not ("cmp" or "test" or "bt" or "prefetchnta" or "prefetcht0" or "prefetcht1" or "prefetcht2" or "prefetchw" or "lea" or "nop");
                    if (store) { seen.Clear(); continue; }
                    foreach (var r in written(x)) foreach (var q in seen.Where(q => q.Value.r == r && q.Value.k != k).Select(q => q.Key).ToList()) seen.Remove(q);
                }
            }
            if (Environment.GetEnvironmentVariable("RC_WHY") == "vld") { Console.Error.WriteLine($"vld {addr} {string.Join(",", K.Select(q => q.ToString("x")))}"); foreach (var s in sts()) foreach (var n in s.nodes()) if (n.op == "m") Console.Error.WriteLine($"  m {s.kind} va {n.mem.va:x} T {n.T}"); }
            if (K.Count == 0) return;
            foreach (var s in sts().ToList()) foreach (var n in s.nodes().ToList()) if (n is { op: "m" } && n.mem.va is long va && K.Contains(va) && !(s.kind == "store" && ReferenceEquals(n, s.dn))) { n.set(new N("vol", [n.copy()], n.T)); vlds++; }
        }
        /// <summary>`test [p+C],1; jne X; .. test [p+C],1; jne Y` with no store and no call in between: two loads of one place are one value in the sweep, and the second test of it goes (GoptConstantFoldCompareBlk 101119f0, still()).  Only a volatile place is read and tested again.
        /// All reads of this place in the function are volatile then.  Option vtwo: "1" on; off by default, met in one function only (0x1403bf440)</summary>
        // probe: runs/low/claude/pr/g8.py (0x1403bf440)
        void readagain() {
            volats = 0; if (opts.Get("vtwo") != "1") return; scan(); var succ = order.ToDict(i => i, i => goes(i)); var pred = order.ToDict(i => i, i => order.Where(p => succ[p].Contains(i)).ToLst()); var (_, dom) = loops(succ); var K = new HashSet<(long, long, long)>();
            foreach (long q in order) {
                if (B[q].S.Count == 0 || B[q].S[-1] is not { kind: "br", e: { op: "cmp" } c } s || s.x == B[q].next) continue; var M = c.a.SelectMany(a => a!.walk()).Where(n => n.op == "m").ToList(); if (M.Count != 1 || M[0] is not { a: [{ op: "r" } r, null] } m || Py.on(m.mem.va) || m.mem.so is not null || c.T.c == 5) continue;
                if (still(q, succ, pred, dom)) K.Add((r.i, m.mem.d, m.T.n));
            }
            if (Environment.GetEnvironmentVariable("RC_WHY") == "vtwo") foreach (var k in K) Console.Error.WriteLine($"vtwo {addr} {k}");
            if (K.Count == 0) return; foreach (var s in sts().ToList()) foreach (var n in s.nodes().ToList()) if (n is { op: "m", a: [{ op: "r" } r, null] } && !Py.on(n.mem.va) && n.mem.so is null && K.Contains((r.i, n.mem.d, n.T.n)) && !(s.kind == "store" && ReferenceEquals(n, s.dn))) { n.set(new N("vol", [n.copy()], n.T)); volats++; } scan();
        }
        /// <summary>how many conditional moves share() read as a question</summary>
        public long shares;
        /// <summary>`test n,n; cmove r,s; jne X`: the jump that ends the block asks the same question again (the flags of one compare, or the compare once more).  With an `if` around the assignment the way through it would have been led past the second test
        /// (GoptConstantFoldCompareBlk 101119f0: the block of the test holds nothing but the load of the tested variable and the compare).  A question is one row and no way: `r = n == 0 ? s : r`.  With a statement in between both sources give the same bytes, so the question is
        /// always a possible form.  Option csame: "0" off</summary>
        // probe: runs/low/claude/pr/g_cs.cpp c1, c7, c9 (if: led past), c2, c3, c8 (question: stays), c5 = c6 (statement in between)
        public bool share(long k) {
            if (off("csame")) return false; var b = B0[blk[k]]; long e = b.end - 1; if (e <= k || ins[e].mn == "jmp" || cc(ins[e]) is not { } d || cc(ins[k]) is not { } c || c != d && c != NCC[d]) return false;
            long j = k - 1; while (j >= b.start && !SETS.Has(ins[j].mn)) j--; if (j < b.start || ins[j].ops.Count < 2 || !(ins[j].mn is "test" or "cmp")) return false;
            long i = e - 1; while (i > k && !SETS.Has(ins[i].mn)) i--;
            if (i > k) {
                var R = ins[j].ops.SelectMany(o => new[] { o.reg, o.@base, o.index }).Where(r => r is not null).ToHashSet(); string word(rcfn.Ins q) => q.mn + " " + q.text.SplitBy(" ", 1)[^1];
                if (word(ins[i]) != word(ins[j]) || ins[j].ops.Any(o => o.k == "m") || any(range(j + 1, i), q => written(ins[q]).Any(r => R.Contains(r)))) return false;
            }
            shares++; return true;
        }
        /// <summary>how many arms slotarms() turned into a write of the slot</summary>
        public long arrears;
        /// <summary>`mov r,[f]; je J; mov r,[slot]; J: .. mov [slot],..`: an arm that only loads a variable of the frame would be a conditional move (SsaSearchCmovs 1009bd50, SsaValidateCmovBlock 1009bef0), and there is a jump, so an arm held more: `if (c) slot = f;` and the slot is read
        /// behind the join.  The value goes from the write to the read in a register, and the write itself has gone (GdfRemoveDeadStores 1009ea20: by probe, the routine not verified in the code), because the slot is written again behind the join before anything reads it.  With one value in each arm (`je X; r = f; jmp J; X: mov r,[slot]`)
        /// the same.  Only when that second write is there, with no call and no other reading of the slot in front of it.  Option slot: "0" off</summary>
        // probe: runs/low/claude/pr/g16.py (0x1405419a0, 0x14279b790)
        void slotarms() {
            arrears = 0; if (off("slot") || fn.eh is not null) return; scan(); static N bare(N x) { while (x is { op: "cv" } && x.a[0]!.T.n == x.T.n) x = x.a[0]!; return x; }
            foreach (long a in order.ToList()) {
                if (!B0.Has(a) || !B.Has(a) || B[a].S.Count != 1 || B[a].S[0] is not { kind: "def", e: { } x0 } d || !d.d.IsInt || !d.alt.IsNone || B[a].pred.Count != 1 || goes(a).Count != 1 || range(B0[a].start, B0[a].end).Count(k => ins[k].mn is not ("nop" or "jmp")) != 1) continue;
                if (bare(x0) is not { op: "m", a: [null, null] } m || m.mem.so is not long f0) continue; f0 += m.mem.d; long p = B[a].pred[0], j = goes(a)[0], v = d.dw; if (j == p || B[j].pred.Count != 2 || B[p].S.Count == 0 || B[p].S[-1] is not { kind: "br" } br || bycmov(br)) continue;
                bool slot(N n) => n.op == "m" && n.mem.so is long f && f + n.mem.d < f0 + m.T.n && f0 < f + n.mem.d + n.T.n;
                bool again = false; foreach (var q in B[j].S) { if (q.trees().Any(t => effect(t)) || (q.e?.walk().Any(slot) ?? false) || q.kind is "br" or "sw" or "ret") break; if (q.kind == "store" && slot(q.dn)) { again = q.dn is { a: [null, null] } && q.dn.mem.so + q.dn.mem.d == f0 && q.dn.T.n == m.T.n; break; } } if (!again) continue;
                long b = B[j].pred.First(q => q != a); int at = -1; if (b == p) at = B[p].S.ToList().FindLastIndex(q => q.kind == "def" && q.d.IsInt && q.dw == v); else if (B[b].S.Count == 1 && B[b].pred.Count == 1 && B[b].pred[0] == p && goes(b).Count == 1) at = 0; if (at < 0) continue;
                var o = B[b].S[at]; if (o.kind != "def" || !o.d.IsInt || o.dw != v || !o.alt.IsNone || o.e!.T.n != m.T.n || o.e.T.c == 5) continue; if (b == p && (effect(o.e) || B[p].S.Skip(at + 1).Any(q => q.nodes().Any(n => n.op == "r" && n.isi && n.i == v) || q.kind == "store"))) continue;
                var w = new St("store", Val.Of(m.copy()), o.e.copy(), o.k); if (b == p) { B[p].S.RemoveAt(at); var Z = new Blk(max(B.Keys) + 1); (Z.S, Z.next, Z.term) = ([w], j, "fall"); B[Z.id] = Z; order.Insert(order.Index(j), Z.id); lead(p, j, Z.id); } else B[b].S[0] = w;
                B[a].S.Clear(); B[j].S.Insert(0, new St("def", v, x0, d.k)); arrears++; foreach (long i in order) B[i].succ = goes(i); foreach (long i in order) B[i].pred = new(order.Where(q => B[q].succ.Contains(i))); scan();
            }
        }
        /// <summary>how many forks botharms() gave a second arm</summary>
        public long forks;
        /// <summary>`test r,r; jne J; mov r,[global]; J: add r,C`: an arm that only copies a variable, a global or a constant becomes a conditional move (SsaSearchCmovs 1009bd50, SsaValidateCmovBlock 1009bef0: the block is one assignment 0x510); with a calculation or a load through a pointer in the arm the jump stays.  There is a jump, so
        /// the arm held more: the calculation behind the join stood in both arms, `w = r ? r + C : global + C`, and the equal tails were joined behind the register allocation (FgTryTailMerge 100b6d60: by probe, the routine not verified in the code).  Only when the value is read once behind the join, by an assignment without a side effect.
        /// Option arms: "0" off</summary>
        // probes: runs/low/claude/pr/g_leaf.cpp m3, m4 (global: cmov), m1, m6, m7 (calculation, load: jump), m5 (both arms with + C: this form); g9.py (0x142808840, 0x1424865c0)
        void botharms() {
            forks = 0; if (off("arms") || fn.eh is not null) return; scan();
            foreach (long a in order.ToList()) {
                if (!B0.Has(a) || B[a].S.Count != 1 || B[a].S[0] is not { kind: "def", e: { } x } d || !d.d.IsInt || !d.alt.IsNone || B[a].pred.Count != 1 || goes(a).Count != 1 || range(B0[a].start, B0[a].end).Count(k => ins[k].mn is not ("nop" or "jmp")) != 1) continue;
                while (x is { op: "cv" } && x.a[0]!.T.n == x.T.n) x = x.a[0]!; if (!(x.op is "r" or "ga" or "sa" || x.op == "m" && x.a[0] is null && x.a[1] is null)) continue;
                long p = B[a].pred[0], j = goes(a)[0], v = d.dw; if (!B[p].S.Any() || B[p].S[-1] is not { kind: "br" } br || br.x == B[p].next || bycmov(br) || B[j].pred.Count != 2 || !B[j].pred.Contains(p) || j == p) continue;
                var U = reached(v, d, ids(dfn.Get(v, []).Select(q => q.Item3).Where(q => q != d))); var R = use.Get(v, []).Where(u => U.Has((u.Item1, u.Item2))).ToList(); if (R.Count != 1 || R[0].Item1 != j) continue;
                var S = B[j].S; int at = (int)R[0].Item2; var t = S[at]; if (t.kind != "def" || !t.d.IsInt || !t.alt.IsNone || t.e is not { op: "b" } sum || !(sum.i is ADD or SUB) || effect(sum) || sum.a[1] is not { op: "c" } || sum.a[0] is not { } l || Lift.var(l) != v || dfn.Get(t.dw, []).Count != 1) continue;
                long w = t.dw; if (S.Take(at).Any(q => q.kind == "def" && q.d.IsInt && (q.dw == v || q.dw == w) || q.nodes().Any(n => n.op == "r" && n.isi && n.i == w))) continue;
                S.RemoveAt(at); var one = sum.copy(); one.a[0] = d.e!.copy(); if (one.a[0]!.T.n != sum.T.n) { S.Insert(at, t); continue; } B[a].S[0] = new St("def", w, one, d.k);
                var Z = new Blk(max(B.Keys) + 1); (Z.S, Z.next, Z.term) = ([new St("def", w, sum, t.k)], j, "fall"); B[Z.id] = Z; order.Insert(order.Index(j), Z.id); lead(p, j, Z.id); forks++;
                foreach (long i in order) B[i].succ = goes(i); foreach (long i in order) B[i].pred = new(order.Where(q => B[q].succ.Contains(i))); scan();
            }
        }
        /// <summary>how many one-armed branches keptarm() gave an arm for the value that stays</summary>
        public long keptarms;
        /// <summary>`mov r8,[b+d]; ..; jne J; lea rdx,[b+k]; J: call g(.., rdx, r8)`: a value loaded in front of a branch although only the call behind the join reads it.  NColProcessCandidateRegion 10068680 puts such a load back into its one reader (the load costs no less than the reader
        /// gains: NColBenefitOfUsesInRange 100c7580, MdmDefCost 1019bc00, NColFoldAwayRegion 1009aa20), unless the address register b is dead there and cannot be kept until then: NColCanExtendAlreadyProcessed 100c8a70 asks NColExternalFlowEntersRange 100c8bd0 whether a way leads
        /// into the blocks behind b's last reader that comes from somewhere else.  With `if (c) v = q;` the other way comes from the block of the test, where b is still alive, and the load goes down.  With a second arm for the value that stays, `if (!c) w = v; else w = q;` (or `?:`, or a
        /// small function with two returns), the way comes out of that arm, where b is dead, and the load stays in front.  The copy in the arm and its jump leave nothing in the bytes.  Only when the arm is the last reader of b and nothing between the load and the call can change the
        /// place.  Option kept: "0" off; RC_KEPTARM=0</summary>
        // probes: one function per branch, rc_passes 102.45
        void keptarm() {
            keptarms = 0; if (!KEPTARM || off("kept")) return; scan();
            foreach (long a in order.ToList()) {
                if (!B0.Has(a) || B[a].S.Count != 1 || B[a].S[0] is not { kind: "def", e: { } q } d || !d.d.IsInt || !d.alt.IsNone || B[a].pred.Count != 1 || goes(a).Count != 1 || effect(q)) continue;
                long p = B[a].pred[0], j = goes(a)[0], v = d.dw; if (j == p || j == a || B[j].pred.Count != 2 || !B[j].pred.Contains(p) || B[p].next != a || B[p].S.Count == 0 || B[p].S[^1] is not { kind: "br", e: { op: "cmp" } c } br || c.T.c == 5 || br.x != j || bycmov(br)) continue;
                // the reader: a call behind the join with nothing in front of it that writes
                var S = B[j].S; int at = S.ToList().FindIndex(s => s.kind != "def" || s.trees().Any(t => effect(t))); if (at < 0 || S[at].e is not { op: "call" } g) continue;
                bool reads(St s, long w) => s.nodes().Any(n => n.op == "r" && n.isi && n.i == w);
                bool early = false; for (int k = B[p].S.Count - 2; k >= 0 && !early; k--) {
                    var l = B[p].S[k]; if (l.kind != "def" || l.trees().Any(t => effect(t))) break;
                    if (!l.d.IsInt || l.e is not { op: "m", a: [{ op: "r", isi: true } b, null] } m || Py.on(m.mem.va) || m.mem.so is not null || m.T.c == 5 || l.dw == v || dfnof(l.dw).Count != 1 || useof(l.dw) is not { Count: 1 } U || U[0].Item1 != j || U[0].Item2 != at) continue;
                    if (!g.a.Any(x => x is { op: "r", isi: true } && x.i == l.dw && x.T.n == m.T.n)) continue;
                    // b: read in the arm, and nowhere on the way behind it
                    early = reads(d, b.i) && b.i != v && !after(j, b.i);
                }
                if (!early) continue;
                // the chosen value gets a variable of its own, when the block of the join holds every reader
                var at_ = reached(v, d, ids(dfnof(v).Select(x => x.Item3).Where(x => x != d))); var R = useof(v).Where(u => at_.Has((u.Item1, u.Item2))).ToList(); if (R.Count == 0 || R.Any(r => r.Item1 != j)) continue; var T = q.T; var N = R.Select(u => u.Item4).ToList(); if (N.Any(n => n.T.n != T.n)) continue;
                long w = @new((cls.Get(v) is 2 ? 2 : 1, T.n)); foreach (var n in N) n.x = w; B[a].S[0] = new St("def", w, q, d.k);
                var Z = new Blk(max(B.Keys) + 1); (Z.S, Z.next, Z.term) = ([new St("def", w, new N("r", [], T, v), d.k)], j, "jmp"); B[Z.id] = Z; order.Insert(order.Index(a), Z.id);
                br.e = new N("cmp", c.a, c.T, INV[c.i]); br.x = a; B[p].next = Z.id; keptarms++;
                foreach (long i in order) B[i].succ = goes(i); foreach (long i in order) B[i].pred = new(order.Where(x => B[x].succ.Contains(i))); scan();
            }
            // is the value of w read in block j or behind it, before it is set again?
            bool after(long j, long w) {
                var seen = new HashSet<long>(); var K = new Stack<long>([j]); while (K.Count > 0) {
                    long i = K.Pop(); if (!seen.Add(i)) continue; bool set = false; foreach (var s in B[i].S) { if (s.nodes().Any(n => n.op == "r" && n.isi && n.i == w)) return true; if (s.kind == "def" && s.d.IsInt && s.dw == w) { set = true; break; } } if (!set) foreach (long t in goes(i)) K.Push(t);
                }
                return false;
            }
        }
        static readonly bool KEPTARM = env("RC_KEPTARM") != "0";
        /// <summary>how many tests surviving() put an address in front of</summary>
        public long survs;
        /// <summary>`je X; ..; mov r,[q]; jmp J; X: xor r,r; J: test r,r; je ..`: on the way over X the value is a constant, and GoptConstantFoldCompareBlk 101119f0 leads such a way past the test: it walks from the start of the block over labels, jumps, marks, artificial statements and one
        /// load of a variable to the first real statement, which has to be the compare.  It does so in every sweep, so a statement stood in front of the compare until the optimizer was done, and it left no instruction: the address of a member behind the tested pointer (`&amp;v->m` for an
        /// expanded function that takes it by reference), which AddrModes 10062620 writes into the accesses later.  GoptSingleUseCopyProp 1010c770 takes an address with one reader away earlier, unless an assertion stands behind it (rc_passes 67.2), so it is written with one.
        /// Which member it was the bytes do not say: the first one behind the test is taken.  Not for functions with __try or setjmp (another condition there).  Option surv: "0" off</summary>
        // probes: runs/low/claude/pr/g_thr.cpp, g_thr2.cpp, g_thr3.cpp, g_thr4.cpp
        void surviving() {
            survs = 0; if (off("surv")) return; scan(); var (LP, dom) = loops(order.ToDict(i => i, i => goes(i)));
            foreach (long i in order.ToList()) {
                if (!B0.Has(i) || i == order[0]) continue; var b = B0[i]; if (b.pred.Count < 2 || b.pred.Any(p => !B0.Has(p) || B0[p].start >= b.start)) continue;
                long k = b.start; while (k < b.end && ins[k].mn == "nop") k++; if (k + 1 >= b.end || ins[k + 1].mn[0] != 'j' || ins[k + 1].mn == "jmp" || ins[k].ops.Count < 2) continue;
                var x = ins[k]; if (x.ops[0] is not { k: "r", w: 64 } o || !(x.mn == "test" && x.ops[1].k == "r" && x.ops[1].reg == o.reg)) continue; string r = o.reg!;
                if (!b.pred.Any(p => B0[p].succ.Distinct().Count() == 1 && setto(r, p, B0[p].end - 1))) continue;
                var S = B[i].S; if (S.Count == 0 || S[^1] is not { kind: "br", e: { op: "cmp" } c } t || S.Take((int)S.Count - 1).Any(s => s.kind != "def" || s.e is not { op: "r" or "cv" })) continue; if (c.a[1] is not { op: "c" } z || !z.x.IsInt || (Int)z.x != 0) continue;
                var a = c.a[0]; while (a is { op: "cv", T.n: 8 } && a.a[0]!.T.n == 8) a = a.a[0]; if (a is not { op: "r", isi: true } v) continue; long w = v.i;
                if (dfn.Get(w, []).Any(d => d.Item1 != i && dom[d.Item1].Has(i))) continue;
                var L = spots().Get(w, []).Where(q => q.i != i && dom[q.i].Has(i) && q.n.mem.d != 0 && q.s.x != "vol").ToLst(); if (L.Count == 0) continue; var first = L.MinBy(q => (q.s.k, q.j))!; long at = first.n.mem.d;
                long p9 = @new((2, 8)); foreach (var q in L.Where(q => q.n.mem.d == at)) { q.n.a = [new N("r", [], (0, 8), p9), null]; q.n.x = new Mem(0, 0, q.n.mem.va, null); }
                int e = (int)S.Count - 1; S.Insert(e, new St("def", p9, new N("b", [new N("r", [], (0, 8), w), C(at, 8)], (0, 8), ADD), t.k)); S.Insert(e + 1, new St("eff", default, new N("in", [C(1, 4)], (8, 0), "__assume"), t.k)); survs++; scan();
            }
        }
    }
}
