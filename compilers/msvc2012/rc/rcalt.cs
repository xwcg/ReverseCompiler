using Match = (rcalt.Tree t, Lst<rcalt.Nd> L, long i, rcalt.Nd? up);

/// <summary>rcalt: alternatives of the reader (rcread) that change the flow of the printed text.
///
/// The text is read into a tree of blocks; every function here undoes one step of the compiler that joins or copies
/// paths, so the bytes cannot tell on which side of it the source stood:
///
///   exit   ways that end with the same return: one statement behind an if / else, or one per way
///          (FgEarlyTailDup, FgReturnValueMerge, FgTryTailMerge)
///   split  `if (C) { v = ..; w = ..; }` came from one `if (C)` per variable: the second test of a known condition is
///          folded and the paths are joined (GoptConstantFoldCompareBlk; begin() / end() of an array that may be empty)
///   else   `v = Y; if (C) v = X;` against `if (C) v = X; else v = Y;` (SsaSearchCmovs, block placement)
///   known  behind `X == K` a register that holds X serves for the constant K (GoptFindCopyValue)
///   result returns on several ways came from one variable returned at the end, with or without a value in front
///          (FgEarlyTailDup, FgReturnValueMerge)
///   volatile  a place that is loaded again although its value is still known, or that an interlocked operation uses
///          (MscConvertVolatileOps: such an access is never shared)
///   swap   t = X; X = Y; Y = t  against  t = Y; Y = X; X = t
///   head   a statement in front of an if stood at the head of both arms (FgTryHeadMerge)
///   tail   a statement behind an if / else stood at the end of both arms (FgTryTailMerge, FgTryCommonTailMerge)
///   own    a variable that takes over from another one is the same variable (live ranges that do not overlap)
///   home   a variable that shadows a memory place: load and store sharing across blocks (GoptOptimizeBlock)
///
/// Every alternative is only a proposal: the compiler's bytes decide.</summary>
public static partial class rcalt {
    public static readonly Rx DEF = re.compile(@"^(?:auto )?(v\d+|a\d+) = (.*);$");
    public static readonly Rx STORE = re.compile(@"^(\*\((?:volatile )?\w+\*\).*?) = (.*);$");
    public static readonly Rx CALL = rcmem.CALLS;
    public static readonly Rx JUMP = re.compile(@"^(return\b|goto\b|break;|continue;)");
    public static readonly Rx ONE = re.compile(@"^if \((.*)\) (return\b.*;|goto \w+;|break;|continue;)$");
    public static readonly Rx LEAVE = re.compile(@"^return\b");

    /// <summary>`if (c) {`</summary>
    static string iff(string c) => $"if ({c}) {{";
    static Rx word(string v) => re.compile($@"\b{v}\b");
    /// <summary>an assignment to v that is no store through it</summary>
    static Rx sets(string v) => re.compile($@"(?<![\w.)]){v} = (?!=)");
    /// <summary>is the line an assignment to v (DEF.match(t) and DEF.match(t).group(1) == v)</summary>
    static bool defines(string t, string v) => DEF.match(t) is M m && m[1] == v;
    static Lst<Nd> nodes(IEnumerable<string> L) => new(L.Select(x => new Nd(x)));

    // ---- tree: a line, or [head line, body, else body or None, last line]
    static readonly Rx VOID = re.compile(@"\bvoid rt_fn\(");
    // rcalt.py:43
    public static Tree tree(Src s) => new(parse(s.body)) { up = VOID.Has(s.head[-1L]) ? new Nd("return;") : null };

    /// <summary>lines -> nodes</summary>
    // rcalt.py:49
    public static Lst<Nd> parse(Lst<string> B) {
        (Lst<Nd>, long) seq(long i) {
            var L = new Lst<Nd>();
            while (i < B.Count) {
                string ln = B[i];
                if (ln.StartsWith('}')) return (L, i);
                if (rcread.opens(ln)) {
                    var (T, j) = seq(i + 1);
                    Lst<Nd>? E = null;
                    if (j < B.Count && B[j] == "} else {") (E, j) = seq(j + 1);
                    L.Add(new Nd(ln, T, E, j < B.Count ? B[j] : "}"));
                    i = j + 1;
                }
                else {
                    var m = ONE.match(ln);                    // a jump behind a test on one line is a block as well
                    L.Add(m is not null ? new Nd(iff(m.g(1)), [new Nd(m.g(2))], null, "}") : new Nd(ln));
                    i++;
                }
            }
            return (L, i);
        }
        return seq(0).Item1;
    }

    static void put(Lst<Nd> L, Lst<string> @out) {
        foreach (var n in L) {
            if (n.line) @out.Add(n.h);
            else if (n.e is null && isif(n) && n.b!.Count == 1 && n.b[0].line && JUMP.Is(n.b[0].h)) @out.Add($"if ({cond(n)}) {n.b[0].h}");
            else {
                @out.Add(n.h);
                put(n.b!, @out);
                if (n.e is not null) {
                    @out.Add("} else {");
                    put(n.e, @out);
                }
                @out.Add(n.z!);
            }
        }
    }
    // rcalt.py:72
    public static Lst<string> lines(Lst<Nd> L) {
        var @out = new Lst<string>();
        put(L, @out);
        return @out;
    }

    /// <summary>(list, index, continuation: the node behind the end of the list or None)</summary>
    // rcalt.py:89
    public static IEnumerable<(Lst<Nd> L, long i, Nd? up)> walk(Lst<Nd> L, Nd? up = null) {
        if (L is Tree T) up = T.up;
        for (int i = 0; i < L.Count; i++) {
            var n = L[i];
            yield return (L, i, up);
            if (n.line) continue;
            var nx = i + 1 < L.Count ? L[i + 1] : up;
            bool loop = !n.h.StartsWith("if (") && !n.h.StartsWith('{');
            foreach (var x in walk(n.b!, loop ? null : nx)) yield return x;
            if (n.e is not null) foreach (var x in walk(n.e, nx)) yield return x;
        }
    }
    // rcalt.py:102
    public static string cond(Nd n) => n.h.Cut(4, -3);
    // rcalt.py:106
    public static bool isif(Nd n) => !n.line && n.h.StartsWith("if (") && n.h.EndsWith(") {");
    /// <summary>the text of !(c)</summary>
    // rcalt.py:117
    public static string deny(string c) => c.StartsWith("!(") && match(c, 1) == c.Length - 1 ? c.Cut(2, -1) : $"!({c})";
    // rcalt.py:117
    public static long match(string e, long i) {
        long d = 0;
        for (long j = i; j < e.Length; j++) {
            char c = e.At(j);
            if (c == '(') d++;
            else if (c == ')') {
                d--;
                if (d == 0) return j;
            }
        }
        return -1;
    }

    static readonly Rx VNAME = re.compile(@"\bv\d+\b"), VDECL = re.compile(@"^.*\b(v\d+);$");
    /// <summary>the declarations of the variables that are still used</summary>
    static Lst<string> used(Lst<string> decl, Lst<string> body) {
        var U = VNAME.findall("\n".Join(body)).ToSet();
        return new(decl.Where(d => VDECL.match(d) is not M m || U.Has(m.g(1))));
    }
    // rcalt.py:129
    public static Src made(Src s, Lst<Nd> body, Lst<string>? extra = null) {
        var o = s.copy();
        o.body = lines(body);
        o.decl = used(o.decl, o.body);
        if (extra is not null) o.decl.Extend(extra);
        return o;
    }

    /// <summary>the place k = (first line of a block, how many equal ones stand before it), None when it is gone or does not
    /// fulfil ok(list, index, continuation) any more</summary>
    // rcalt.py:138
    public static (Lst<Nd> L, long i, Nd? up)? at(Lst<Nd> tree, (string, long) k, Func<Lst<Nd>, long, Nd?, bool>? ok = null) {
        long n = 0;
        foreach (var (L, i, up) in walk(tree))
            if (!L[i].line && L[i].h == k.Item1) {
                if (n == k.Item2) return ok is null || ok(L, i, up) ? (L, i, up) : null;
                n++;
            }
        return null;
    }
    /// <summary>an assignment to a variable without a call</summary>
    // rcalt.py:150
    public static bool isset(Nd y) => y.line && DEF.Is(y.h) && !CALL.Has(y.h);

    /// <summary>f(tree, list, index, continuation) at the place k of a text; None when the place is gone</summary>
    static Alt placed((string, long) k, Func<Lst<Nd>, long, Nd?, bool> ok, Func<Src, Match, Src?> f) => s => {
        var t = tree(s);
        var w = at(t, k, ok);
        return w is null ? null : f(s, (t, w.Value.L, w.Value.i, w.Value.up));
    };
    static bool anyif(Lst<Nd> L, long i, Nd? up) => isif(L[i]);

    // ---- paths through the printed text
    /// <summary>nodes = evaluated texts (statements, conditions) with their successors</summary>
    // rcalt.py:159
    public partial class Flow {
        public long end, first;
        public Lst<string> text = [];
        public Lst<Lst<long>> succ = [];
        public Lst<(Lst<Nd> L, long i, long? part)?> @ref = [];
        public Dict<string, long> lab = new();
        public Lst<(long, string)> jump = [];
        static readonly Rx LABEL = re.compile(@"^(L\d+): ;$"), GOTO = re.compile(@"\bgoto (L\d+);$"), CASE = re.compile(@"^(case|default)\b");

        // rcalt.py:159
        public Flow(Lst<Nd> tree) {
            end = node("", null);
            first = seq(tree, end, null, null);
            foreach (var (k, l) in jump) if (lab.TryGet(l, out long q)) succ[k].Add(q);
        }
        // rcalt.py:167
        public long node(string text, (Lst<Nd>, long, long?)? @ref, Lst<long>? succ = null) {
            this.text.Add(text);
            this.@ref.Add(@ref);
            this.succ.Add(succ is null ? [] : succ.Copy());
            return this.text.Count - 1;
        }
        // rcalt.py:173
        public long seq(Lst<Nd> L, long e, long? brk, long? cont) {
            for (int i = L.Count - 1; i >= 0; i--) {
                var n = L[i]; long k, a;
                if (n.line) {
                    string x = n.h;
                    var m = LABEL.match(x);
                    k = node(x, (L, i, null));
                    if (m is not null) lab[m.g(1)] = k;
                    var j = GOTO.search(x);
                    if (j is not null) jump.Add((k, j.g(1)));
                    if (x.StartsWith("return") || x.StartsWith("goto")) { }
                    else if (x == "break;") succ[k] = brk is null ? [] : [brk.Value];
                    else if (x == "continue;") succ[k] = cont is null ? [] : [cont.Value];
                    else {
                        succ[k].Add(e);
                        if (x.StartsWith("if (") && x.EndsWith(" break;") && brk is not null) succ[k].Add(brk.Value);
                        if (x.StartsWith("if (") && x.EndsWith(" continue;") && cont is not null) succ[k].Add(cont.Value);
                    }
                    e = k;
                }
                else if (isif(n)) {
                    k = node(n.h, (L, i, 0));
                    a = seq(n.b!, e, brk, cont);
                    long b = n.e is not null ? seq(n.e, e, brk, cont) : e;
                    succ[k].Add(a);
                    succ[k].Add(b);
                    e = k;
                }
                else if (n.h.StartsWith("do")) {
                    k = node(n.z!, (L, i, 3));
                    a = seq(n.b!, k, e, k);
                    succ[k].Add(a);
                    succ[k].Add(e);
                    e = a;
                }
                else if (n.h.StartsWith("while") || n.h.StartsWith("for")) {
                    k = node(n.h, (L, i, 0));
                    a = seq(n.b!, k, e, k);
                    succ[k].Add(a);
                    if (!n.h.StartsWith("for (;;")) succ[k].Add(e);
                    e = k;
                }
                else if (n.h.StartsWith("switch")) {
                    k = node(n.h, (L, i, 0));
                    long z = text.Count;
                    seq(n.b!, e, e, cont);
                    foreach (long q in range(z, text.Count)) if (CASE.Is(text[q])) succ[k].Add(q);
                    succ[k].Add(e);
                    e = k;
                }
                else e = seq(n.b!, e, brk, cont);
            }
            return e;
        }
        /// <summary>the text of node k becomes u in the tree</summary>
        internal void write(long k, string u) {
            var (L, i, part) = @ref[k]!.Value;
            if (part is null) L[i] = new Nd(u);
            else if (part == 0) L[i].h = u;
            else L[i].z = u;
        }
    }

    public static readonly Dict<string, long> SIZE = new([("s1", 1), ("u1", 1), ("s2", 2), ("u2", 2), ("s4", 4), ("u4", 4), ("f4", 4), ("s8", 8), ("u8", 8), ("f8", 8)]);
    public static readonly Rx SET = re.compile(@"(?<![\w.)])([av]\d+(?:\.\w+)*) = (?!=)");

    /// <summary>is every use of v reached from its assignment (node d) with the value of e unchanged</summary>
    // rcalt.py:230
    public static bool lasting(Flow fl, long d, string v, string e, rcmem.Ctx? ctx = null) {
        ctx ??= rcmem.NONE;
        var rx = word(v);
        var P = rcmem.refs(e, ctx);
        var seen = new Set<(long, bool)>();
        var todo = new Lst<(long, bool)>(fl.succ[d].Select(q => (q, false)));
        while (todo.Count > 0) {
            var (k, dirty) = todo.Pop();
            if (seen.Has((k, dirty)) || k == d) continue;
            seen.Add((k, dirty));
            string t = fl.text[k];
            if (dirty && rx.Has(t)) return false;
            dirty = dirty || rcmem.kills(t, e, P, ctx);
            foreach (long q in fl.succ[k]) todo.Add((q, dirty));
        }
        return true;
    }

    public static readonly Rx FIELD = re.compile(@"^\*\([suf]\d\*\)(?:\(\(s8\)[av]\d+ \+ -?\d+i64\)|\(s8\)[av]\d+)$|^DAT_[0-9a-f]+$");
    public static readonly Rx ADDR = re.compile(@"^\(?(?:\(s8\))?[av]\d+ \+ -?\d+i64\)?$|^&?DAT_[0-9a-f]+(?: \+ \d+i64)?$");

    static readonly Rx NLOAD = re.compile(@"\*\((?:volatile )?[suf](\d)\*\)"), NREST = re.compile(@"\((?:[suf]\d|P)\)|[() ]");
    static readonly Rx FIRST = re.compile(@"^\((?:[suf]\d|P)\)"), TCAST = re.compile(@"\((?:[suf]\d|P)\)"), PLUS = re.compile(@" [-+&] -?\d+\w*$");
    /// <summary>without casts, brackets and signs: are two texts the same place or value</summary>
    // rcalt.py:252
    public static string norm(string e) => NREST.sub("", NLOAD.sub(@"*\1:", e));

    /// <summary>without outer casts, brackets and an added constant</summary>
    // rcalt.py:258
    public static string bare(string e) {
        while (true) {
            string q = FIRST.sub("", e);
            if (q == e && e.StartsWith('(') && match(e, 0) == e.Length - 1) q = e.Cut(1, -1);
            if (q == e) {
                string p = PLUS.sub("", e);
                q = FIELD.Is(bare2(p)) ? p : e;
            }
            if (q == e) return e;
            e = q;
        }
    }
    // rcalt.py:271
    public static string bare2(string e) {
        while (true) {
            string q = FIRST.sub("", e);
            if (q == e && e.StartsWith('(') && match(e, 0) == e.Length - 1) q = e.Cut(1, -1);
            if (q == e) return e;
            e = q;
        }
    }

    static readonly Rx INNER = re.compile(@"\((v\d+) = ");
    /// <summary>an assignment inside a condition: (v = X, rest) -> (start, end of 'v = X, ', v, X)</summary>
    // rcalt.py:281
    public static (long a, long b, string v, string e)? comma(string tx) {
        var m = INNER.search(tx);
        if (m is null) return null;
        long d = 0;
        for (long j = m.end(); j < tx.Length; j++) {
            char c = tx.At(j);
            if (c is '(' or '[') d++;
            else if (c is ')' or ']') {
                d--;
                if (d < 0) return null;
            }
            else if (c == ',' && d == 0) return (m.start() + 1, j + 2, m.g(1), tx.Cut(m.end(), j));
        }
        return null;
    }

    /// <summary>values the compiler may have shared itself (GoptOptimizeBlock, HshEnterAssign) written out at every use.
    /// A value that has to live across a change of its memory is a variable of the source.  mode: load = fields, globals
    /// and addresses, with a constant added; all = every expression</summary>
    // rcalt.py:299
    public static Alt unshare(string mode, long most = 60) => s => {
        var t = tree(s);
        long n = 0;
        var skip = new Set<string>();
        var ctx = rcmem.of(s);
        foreach (long _ in range(most)) {
            var fl = new Flow(t);
            var count = new Dict<string, long>();
            foreach (string x in fl.text) foreach (var m in SET.finditer(x)) count[m.g(1)] = count.Get(m.g(1), 0) + 1;
            string all = "\n".Join(fl.text);
            bool hit = false;
            foreach (long d in range(fl.text.Count - 1, -1, -1)) {        // nodes are made from the end to the front
                string tx = fl.text[d], v, e;
                var m = DEF.match(tx);
                var c = m is not null ? null : comma(tx);
                if (m is not null) (v, e) = (m.g(1), m.g(2));
                else if (c is not null) (v, e) = (c.Value.v, c.Value.e);
                else continue;
                if (v[0] != 'v' || skip.Has(v) || count.Get(v, 0) != 1 || CALL.Has(e) || e.Contains("volatile")) continue;
                var (T, arr) = s.type(v);
                var rx = word(v);
                string b = bare(e);
                if (T is null || arr || all.Takes(v) || rx.Has(e) || mode == "load" && !(FIELD.Is(b) || ADDR.Is(b)) ||
                    !lasting(fl, d, v, e, ctx) || c is not null && rx.Has(tx.Cut(null, c.Value.a))) {
                    skip.Add(v);
                    continue;
                }
                string val = $"(({T})({e}))";
                foreach (var (k, x) in enumerate(fl.text)) {
                    string u = x;
                    if (fl.@ref[k] is null || !rx.Has(u) || k == d && m is not null) continue;
                    if (k == d) u = u.Cut(null, c!.Value.a) + u.Cut(c.Value.b);
                    fl.write(k, rx.sub(_ => val, u));
                }
                if (m is not null) {
                    var (L, i, _) = fl.@ref[d]!.Value;
                    L.Del(i);
                }
                n++;
                hit = true;
                break;
            }
            if (!hit) break;
        }
        return n != 0 ? made(s, t) : null;
    };
    // rcalt.py:363
    public static Alt both(params Alt[] F) => s => {
        var o = s;
        foreach (var g in F) o = g(o) ?? o;
        return ReferenceEquals(o, s) ? null : o;
    };

    // ---- returns
    /// <summary>`if (C) { A; return X; } B; return X;` -> `if (C) { A } else { B } return X;`</summary>
    // rcalt.py:374
    public static Alt share((string, long) k) => placed(k, canshare, (s, w) => {
        var (t, L, i, up) = w;
        var n = L[i]; var R = L.Cut(i + 1);
        var x = n.b![-1L];
        Lst<Nd> tail = [];
        if (R.Count > 0 && alike(R[-1L], x)) {
            tail = [R[-1L]];
            R = R.Cut(null, -1);
        }
        else if (!alike(up, x)) return null;
        var A = n.b.Cut(null, -1);
        Nd q;
        if (A.Count > 0 && R.Count > 0) q = new(n.h, A, R, "}");
        else if (R.Count > 0) q = new(iff(deny(cond(n))), R, null, "}");
        else if (A.Count > 0) q = new(n.h, A, null, "}");
        else return null;
        L.SetCut(i, null, [q, .. tail]);
        return made(s, t);
    });

    /// <summary>all of them, the last one first</summary>
    // rcalt.py:403
    public static Src? shares(Src s) {
        var o = s;
        foreach (long _ in range(12)) {
            var P = places_of(tree(o)).Where(p => canshare(p.w.L, p.w.i, p.w.up)).Select(p => p.k).ToLst();
            if (P.Count == 0) break;
            var q = share(P[-1L])(o);
            if (q is null) break;
            o = q;
        }
        o = ended(o);
        return ReferenceEquals(o, s) ? null : o;
    }

    static readonly Rx PASSED = re.compile(@"^L\d+: ;$|^goto ");
    /// <summary>a return at the end of a block behind which the same return follows anyway is dropped</summary>
    // rcalt.py:418
    public static Src ended(Src s) {
        var t = tree(s);
        var seen = new Set<Id>(); bool hit = false;
        foreach (var (L, _, _) in walk(t).ToLst()) {
            if (seen.Has(new Id(L)) || L.Count == 0 || !L[-1L].line || !LEAVE.Is(L[-1L].h)) continue;
            seen.Add(new Id(L));
            var x = L[-1L];
            L[-1L] = new Nd("nop;");
            var fl = new Flow(t);
            long k = fl.text.Index("nop;");
            while (fl.succ[k].Count > 0 && (fl.text[k] == "nop;" || PASSED.Is(fl.text[k]))) k = fl.succ[k][0];
            if (alike(new Nd(fl.text[k]), x)) {
                L.Del(-1);
                hit = true;
            }
            else L[-1L] = x;
        }
        return hit ? made(s, t) : s;
    }
    /// <summary>the same statement, casts and brackets left out</summary>
    // rcalt.py:439
    public static bool alike(Nd? x, Nd? y) => x is { line: true } && y is { line: true } && (x.h == y.h || norm(x.h) == norm(y.h));
    // rcalt.py:444
    public static bool canshare(Lst<Nd> L, long i, Nd? up) {
        var n = L[i];
        return isif(n) && n.e is null && n.b!.Count > 0 && n.b[-1L].line && LEAVE.Is(n.b[-1L].h) &&
            (i + 1 < L.Count && alike(L[-1L], n.b[-1L]) || alike(up, n.b[-1L]) && (i + 1 < L.Count || n.b.Count > 1));
    }
    // rcalt.py:450
    public static bool canpart(Lst<Nd> L, long i, Nd? up) {
        var x = L[i];
        var y = i + 1 < L.Count ? L[i + 1] : isif(x) && on(x.e) ? up : null;
        return isif(x) && y is { line: true } && LEAVE.Is(y.h) && x.b!.Count > 0 && !jumps(x.b);
    }
    /// <summary>is the last statement of the list a jump</summary>
    static bool jumps(Lst<Nd> L) => L.Count > 0 && L[-1L].line && JUMP.Is(L[-1L].h);
    /// <summary>[(key, (list, index, continuation))] of the blocks</summary>
    // rcalt.py:457
    public static IEnumerable<((string, long) k, (Lst<Nd> L, long i, Nd? up) w)> places_of(Lst<Nd> tree) {
        var had = new Dict<string, long>();
        foreach (var (L, i, up) in walk(tree))
            if (!L[i].line) {
                long n = had[L[i].h] = had.Get(L[i].h, -1) + 1;
                yield return ((L[i].h, n), (L, i, up));
            }
    }

    /// <summary>`if (C) { A } else { B } return X;` -> a return on every way</summary>
    // rcalt.py:466
    public static Alt part((string, long) k) => placed(k, canpart, (s, w) => {
        var (t, L, i, up) = w;
        var n = L[i]; var x = i + 1 < L.Count ? L[i + 1] : up!;
        L[i] = new Nd(n.h, [.. n.b!, x], null, "}");
        L.SetCut(i + 1, i + 1, n.e ?? []);
        return made(s, t);
    });

    // ---- one condition for several variables
    static readonly Rx NAMES = re.compile(@"\bv\d+\b|\ba\d+\b");
    /// <summary>assignments of an arm: [(variable, value in terms of what was before the arm)] or None</summary>
    // rcalt.py:482
    public static Dict<string, string?>? arms(Lst<Nd> L) {
        var env = new Dict<string, string?>();
        foreach (var x in L) {
            var m = x.line ? DEF.match(x.h) : null;
            if (m is null || CALL.Has(m.g(2)) || m.g(2).Contains("volatile") || env.Has(m.g(1))) return null;
            env[m.g(1)] = NAMES.sub(q => env.Has(q.g()) ? $"({env[q.g()]})" : q.g(), m.g(2));
        }
        return env;
    }

    /// <summary>one `if` per variable; inv: with the condition turned round; free: names used only here written out</summary>
    // rcalt.py:494
    public static Alt split((string, long) k, bool inv, bool free) => placed(k, (L, i, up) => cansplit(L, i), (s, w) => {
        var (t, L, i, _) = w;
        var n = L[i];
        var A = arms(n.b!); var B = arms(n.e ?? []);
        if (A is null || B is null) return null;
        string c = cond(n);
        var pre = new Dict<string, (long, string)>();
        long j = i - 1;
        while (j >= 0 && L[j].line && DEF.match(L[j].h) is M m && !CALL.Has(L[j].h) && !L[j].h.Contains("volatile")) {
            if (pre.Has(m.g(1))) break;
            pre[m.g(1)] = (j, m.g(2));
            j--;
        }
        var V = once(A.Keys.Concat(B.Keys));
        var gone = new Set<long>(); var ty = new Dict<string, string>();
        foreach (string v in V)
            foreach (var X in new[] { A, B })
                if (!X.Has(v)) {
                    if (!pre.Has(v)) {
                        X[v] = null;
                        continue;
                    }
                    var (q, e) = pre[v];
                    var rx = word(v);
                    if (any(lines(L.Cut(q + 1, i)), y => rx.Has(y)) || rx.Has(c)) return null;
                    X[v] = e;
                    gone.Add(q);
                }
        string text = "\n".Join(s.body);
        if (free)
            foreach (var (z, (q, e)) in sorted(pre.Items, p => -p.v.Item1)) {
                if (gone.Has(q)) continue;
                var rx = word(z);
                var here = lines([n]);
                here.Extend(lines(L.Cut(q, i)));
                if (z[0] == 'a' || rx.findall(text).Count != sum(here, y => rx.findall(y).Count) || count(s.body, y => defines(y, z)) != 1) continue;
                var (T, arr) = s.type(z);
                if (T is null || arr) continue;
                ty[z] = $"(({T})({e}))";
                gone.Add(q);
            }

        string put(string e) {
            foreach (long _ in range(4)) {
                string e2 = VNAME.sub(q => ty.Get(q.g(), q.g()), e);
                if (e2 == e) break;
                e = e2;
            }
            return e;
        }
        c = put(c);
        var @out = new Lst<Nd>();
        foreach (string v in V) {
            Lst<Nd>? X = A[v] is string a ? [new Nd($"{v} = {put(a)};")] : null, Y = B[v] is string b ? [new Nd($"{v} = {put(b)};")] : null;
            if (X is null) @out.Add(new Nd(iff(deny(c)), Y!, null, "}"));
            else if (Y is null) @out.Add(new Nd(iff(c), X, null, "}"));
            else if (inv) @out.Add(new Nd(iff(deny(c)), Y, X, "}"));
            else @out.Add(new Nd(iff(c), X, Y, "}"));
        }
        L.SetCut(i, i + 1, @out);
        foreach (long q in sorted(gone, reverse: true)) L.Del(q);
        return made(s, t);
    });
    // rcalt.py:571
    public static bool cansplit(Lst<Nd> L, long i) {
        var n = L[i];
        if (!isif(n)) return false;
        var A = arms(n.b!); var B = arms(n.e ?? []);
        return A is not null && B is not null && once(A.Keys.Concat(B.Keys)).Count > 1;
    }

    // ---- default value or else
    /// <summary>how: in = the default in front goes into an else, first = into the first arm; out = the else goes in front; turn = both arms change places</summary>
    // rcalt.py:580
    public static Alt orelse((string, long) k, string how) => placed(k, anyif, (s, w) => {
        var (t, L, i, _) = w;
        var n = L[i];
        if (how is "in" or "first") {
            if (on(n.e) || i == 0 || !isset(L[i - 1]) || word(DEF.match(L[i - 1].h)!.g(1)).Has(cond(n))) return null;
            var p = L[i - 1];
            L.SetCut(i - 1, i + 1, [how == "in" ? new Nd(n.h, n.b!, [p], "}") : new Nd(iff(deny(cond(n))), [p], n.b, "}")]);
        }
        else if (!on(n.e) || how == "out" && !all(n.e!, isset) || how == "over" && !all(n.b!, isset)) return null;
        else if (how == "out") L.SetCut(i, i + 1, [.. n.e!, new Nd(n.h, n.b!, null, "}")]);
        else if (how == "over") L.SetCut(i, i + 1, [.. n.b!, new Nd(iff(deny(cond(n))), n.e!, null, "}")]);
        else L[i] = new Nd(iff(deny(cond(n))), n.e!, n.b, "}");
        return made(s, t);
    });

    // ---- a value known from a test
    public static readonly Rx EQ = re.compile(@"^(!\()?(?:\((?:[su]\d|P)\))?([av]\d+) (==|!=) (\((?:[su]\d)\)(?:\([su]\d\))?-?\d+|-?\d+\w*)(\))?$");

    /// <summary>on the way where X == K holds, K is written for X</summary>
    // rcalt.py:609
    public static Alt known((string, long) k) => placed(k, anyif, (s, w) => {
        var (t, L, i, _) = w;
        var n = L[i];
        var m = EQ.match(cond(n));
        if (m is null || on(m[1]) != on(m[5])) return null;
        bool eq = m[3] == "==" != on(m[1]);
        string x = m.g(2), c = m.g(4);
        string? T = s.type(x).Item1;
        if (!on(T)) T = s.formals().Get(x);
        var ln = eq ? n.b : n.e is not null ? n.e : jumps(n.b!) ? L.Cut(i + 1) : null;
        if (!on(ln) || T is null) return null;
        var rx = word(x);
        var F = lines(ln!);
        long hit = 0; var G = new Lst<string>();
        foreach (var (j, y) in enumerate(F)) {
            if (defines(y, x) || y.Takes(x) || y.StartsWith('L')) {
                G.Extend(F.Cut(j));
                break;
            }
            string z = rx.sub($"(({T}){c})", y);
            hit += z != y ? 1 : 0;
            G.Add(z);
        }
        if (hit == 0) return null;
        var @new = parse(G);
        if (eq) n.b = @new;
        else if (n.e is not null) n.e = @new;
        else L.SetCut(i + 1, null, @new);
        return made(s, t);
    });

    /// <summary>`known` at every test: a constant that a register is known to hold is taken from the register (GoptFindCopyValue)</summary>
    // rcalt.py:652
    public static Src knowns(Src s) {
        long n = 0;
        while (true) {
            var P = places_of(tree(s)).Select(p => p.k).ToLst();
            if (n >= P.Count) return s;
            s = known(P[n])(s) ?? s;
            n++;
        }
    }

    // ---- a variable that shadows memory
    static readonly Rx TYPED = re.compile(@"^\*\((?:volatile )?(\w+)\*\)");
    /// <summary>v is read from and written to the place M</summary>
    // rcalt.py:665
    public static Alt home(string v, string M) => s => {
        var (T, arr) = s.type(v);
        if (T is null || arr) return null;
        var rx = word(v);
        string rd = $"(({T}){M})", tm = TYPED.match(M)!.g(1);
        var o = s.copy();
        var @out = new Lst<string>();
        bool pend = false;                                    // a value on its way to the store
        foreach (string ln in s.body) {
            var m = DEF.match(ln); var st = STORE.match(ln);
            if (st is not null && st[1] == M && rx.Has(st.g(2)) && !CALL.Has(st.g(2))) {
                string e = st.g(2);
                if (!pend && TCAST.sub("", e) == v) continue;
                @out.Add($"{M} = ({tm})({rx.sub(_ => rd, e)});");
                pend = false;
                continue;
            }
            if (m is not null && m[1] == v) {
                string e = m.g(2);
                if (norm(e) == norm(M)) continue;
                @out.Add($"{M} = ({tm})({rx.sub(_ => rd, e)});");
                pend = true;
                continue;
            }
            @out.Add(rx.sub(_ => rd, ln));
        }
        if (any(@out, x => rx.Has(x))) return null;
        o.body = new(@out.Where(x => !(STORE.match(x) is M m && norm(m.g(2)) == norm(M) && norm(M) == norm(m.g(1)))));
        o.decl = new(o.decl.Where(d => !rx.Has(d)));
        return o;
    };

    // ---- one result variable
    public static readonly Rx RET = re.compile(@"^return (.*);$");
    public static readonly Rx IFRET = re.compile(@"^if \((.*)\) return (.*);$");        // the lifter's short form of a way out

    /// <summary>is there a return in this node (not counting those inside loops, which stay)</summary>
    // rcalt.py:709
    public static bool returns(Nd n) => n.line ? RET.Is(n.h) : isif(n) && (any(n.b!, returns) || n.e is not null && any(n.e, returns));
    /// <summary>does every way through the list end with a return</summary>
    // rcalt.py:716
    public static bool always(Lst<Nd> L) => L.Count > 0 && (L[-1L].line && RET.Is(L[-1L].h) ||
        isif(L[-1L]) && L[-1L].e is not null && always(L[-1L].b!) && always(L[-1L].e!));

    /// <summary>the value of `return X;` behind `v = E;` in out when X is v: the assignment is taken out</summary>
    static string? taken(string? last, string x) => last is not null && DEF.match(last) is M p && p.g(1)[0] == 'v' && bare2(x) == p[1] ? p.g(2) : null;

    /// <summary>the statements from here to the end of the function with `R = X;` for every `return X;`, or None</summary>
    // rcalt.py:722
    public static Lst<Nd>? ends(Lst<Nd> L, string R) {
        var @out = new Lst<Nd>();
        foreach (var (i, n) in enumerate(L)) {
            if (n.line) {
                var m = RET.match(n.h);
                if (m is not null) {
                    string x = m.g(1);
                    string? e = taken(@out.Count > 0 && @out[-1L].line ? @out[-1L].h : null, x);
                    if (e is not null) {
                        @out.Pop();                           // v = E; return v;
                        x = e;
                    }
                    if (x != R) @out.Add(new Nd($"{R} = {x};"));
                    return @out;
                }
                @out.Add(n);
                continue;
            }
            if (!returns(n)) {
                @out.Add(n);
                continue;
            }
            if (!isif(n)) return null;
            Lst<Nd> rest = L.Cut(i + 1), A = n.b!, B = n.e ?? [];
            bool ja = always(A), jb = always(B);
            if (!(ja || jb) && rest.Count > 0 && !(rest.Count == 1 && rest[0].line)) return null;
            var a = ends(ja ? A.Copy() : [.. A, .. rest], R);
            var b = ends(jb ? B.Copy() : [.. B, .. rest], R);
            if (a is null || b is null) return null;
            @out.Add(a.Count > 0 ? new Nd(n.h, a, b.Count > 0 ? b : null, "}") : new Nd(iff(deny(cond(n))), b, null, "}"));
            return @out;
        }
        return @out;
    }

    /// <summary>the tree without a line; arms that become empty go away</summary>
    // rcalt.py:754
    public static Lst<Nd> without(Lst<Nd> L, string ln) {
        var @out = new Lst<Nd>();
        foreach (var n in L) {
            if (n.line) {
                if (n.h != ln) @out.Add(n);
            }
            else if (isif(n)) {
                var a = without(n.b!, ln); var b = without(n.e ?? [], ln);
                if (a.Count > 0) @out.Add(new Nd(n.h, a, b.Count > 0 ? b : null, "}"));
                else if (b.Count > 0) @out.Add(new Nd(iff(deny(cond(n))), b, null, "}"));
                else if (CALL.Has(n.h) || n.h.Contains("volatile") || n.h.Contains(" = ")) @out.Add(new Nd(n.h, [], null, "}"));
            }
            else @out.Add(n);
        }
        return @out;
    }

    static readonly Rx CONSTS = re.compile(@"(?:\((?:[suf]\d|P)\))*-?[\d.]+\w*");
    /// <summary>texts of the returned constants, most frequent first, and the number of return statements</summary>
    // rcalt.py:774
    public static (Lst<string>, long) values(Src s) {
        var V = s.body.Select(x => RET.match(x) ?? IFRET.match(x)).Where(m => m is not null).Select(m => m!.g((int)m.lastindex!.Value)).ToLst();
        var C = V.Where(x => CONSTS.fullmatch(x) is not null).ToLst();
        return (sorted(once(C), x => (-C.CountOf(x), C.Index(x))), V.Count);
    }

    static readonly Rx LABELS = re.compile(@"\bL(\d+)\b");
    /// <summary>the body with one variable for the result, whatever its flow (loops, jumps, switches): `R = X; goto end;` on every
    /// way.  The jumps are gone in the compiler's first list; what stays is the lifetime of R, from its first value on: it
    /// keeps rax busy in the allocator's walk (NColDeterminePhysregAvail 10069570)</summary>
    // rcalt.py:781
    public static Lst<string>? leaving(Src s, string R, string? d, bool late) {
        string E = "L" + str(1 + maxOr(LABELS.findall("\n".Join(s.body)).Select(x => int64(x)), 0));
        var @out = new Lst<string>();
        string? same = d is not null ? rcread_bare(d) : null;
        foreach (var (i, ln) in enumerate(s.body)) {
            var m = RET.match(ln); var c = m is null ? IFRET.match(ln) : null;
            if (m is null && c is null) {
                @out.Add(ln);
                continue;
            }
            string x = m is not null ? m.g(1) : c!.g(2);
            if (c is not null) @out.Add(iff(c.g(1)));
            else if (@out.Count > 0 && taken(@out[-1L], x) is string e) {
                @out.Pop();                                   // v = E; return v;
                x = e;
            }
            if ((same is null || rcread_bare(x) != same) && x != R) @out.Add($"{R} = {x};");
            if (c is not null || i < s.body.Count - 1) @out.Add($"goto {E};");
            if (c is not null) @out.Add("}");
        }
        @out.Add($"{E}: ;");
        @out.Add($"return {R};");
        if (d is not null) {
            long j = 0;
            if (late) {
                long n = 0, at = 0;
                var rx = re.compile($@"\b({R}|{E})\b");
                foreach (var (i, x) in enumerate(@out)) {
                    if (x.StartsWith('}')) n--;
                    if (n == 0) at = i;
                    if (rx.Has(x)) {
                        j = at;
                        break;
                    }
                    if (x.EndsWith('{')) n++;
                }
                if (j == 0) return null;
            }
            @out.Insert(j, $"{R} = {d};");
        }
        return @out;
    }
    /// <summary>a constant without its casts</summary>
    // rcalt.py:830
    public static string rcread_bare(string x) => TCAST.sub("", x).Strip("() ");
    /// <summary>`if (c) return X;` on three lines</summary>
    // rcalt.py:835
    public static Src spread(Src s) {
        if (!any(s.body, x => IFRET.Is(x))) return s;
        var o = s.copy();
        o.body = [];
        foreach (string x in s.body) {
            if (IFRET.match(x) is M m) {
                o.body.Add(iff(m.g(1)));
                o.body.Add($"return {m.g(2)};");
                o.body.Add("}");
            }
            else o.body.Add(x);
        }
        return o;
    }
    static readonly Rx RETN = re.compile(@"^return \((\w+)\)(v\d+);$");
    static readonly Rx RETV = re.compile(@"^return (v\d+(?:\.o)?);$");
    /// <summary>the variable the last return gives back</summary>
    // rcalt.py:844
    public static string? lastvar(Src s) => s.body.Count > 0 ? RETV.match(s.body[-1L])?.g(1) : null;

    static readonly Rx RTYPE = re.compile(@"^(?:extern ""C"" )?(\w+) rt_fn\("), GOTOS = re.compile(@"\bgoto\b");
    /// <summary>returns on several ways came from one variable that is returned at the end (FgEarlyTailDup copies the return,
    /// FgReturnValueMerge); d: its value before anything else, late: set in front of the first test instead of at the top;
    /// own: the variable of the last return takes the values of the others too</summary>
    // rcalt.py:850
    public static Alt result(string? d = null, bool late = false, bool own = false) => s => {
        var m = RTYPE.match(s.head[-1L]);
        if (m is null || m[1] == "void") return null;
        s = spread(s);
        string? R = own ? lastvar(s) : s.@new();
        if (R is null) return null;
        var t = any(s.body, x => GOTOS.Has(x)) ? null : ends(tree(s), R);
        string back = $"return {R};";
        if (own) {
            t ??= leaving(s, R, null, false) is Lst<string> q ? nodes(q) : null;
            if (!on(t)) return null;                          // (an empty list in Python: a body that is only the return)
            if (!(t![-1L].line && t[-1L].h == back)) t.Add(new Nd(back));
            return made(s, t);
        }
        Lst<string> extra = [$"    {m[1]} {R};"];
        if (t is null) {
            t = leaving(s, R, d, late) is Lst<string> q ? nodes(q) : null;
            return t is null ? null : made(s, t, extra);
        }
        if (d is not null) {
            string ln = $"{R} = {d};";
            t = without(t, ln);
            long j = 0;
            if (late) {
                var rx = word(R);
                j = next(range(t.Count).Where(i => rx.Has("\n".Join(lines([t[i]])))), t.Count);
                if (j == 0) return null;
            }
            t.Insert(j, new Nd(ln));
        }
        t.Add(new Nd(back));
        return made(s, t, extra);
    };

    // ---- volatile places
    public static readonly Rx PLACE = re.compile(@"\*\((\w+)\*\)");
    public static readonly Rx LOCKED = re.compile(@"\b_Interlocked\w+\(");

    static readonly Rx OCAST = re.compile(@"\((?:[suf]\d|P|PC|B\d+\*|\w+\*)\)|\*(?=\()"), ONAME = re.compile(@"&?[\w.]+");
    /// <summary>end of the operand that starts at t[i]: casts and stars, then a bracket or a name</summary>
    // rcalt.py:890
    public static long? operand(string t, long i) {
        while (i < t.Length) {
            var m = OCAST.match(t, i);
            if (m is not null && !(m.g()[0] == '(' && t.Cut(m.end(), m.end() + 1) is "" or " " or ")" or "," or ";")) {
                i = m.end();
                continue;
            }
            if (t.At(i) == '(') return match(t, i) + 1;
            m = ONAME.match(t, i);
            return m?.end();
        }
        return null;
    }
    /// <summary>[(start, end, type, address text without casts)] of the plain accesses in a text</summary>
    // rcalt.py:908
    public static Lst<(long a, long b, string T, string x)> memory(string t) {
        var @out = new Lst<(long, long, string, string)>();
        foreach (var m in PLACE.finditer(t)) {
            long? e = operand(t, m.end());
            if (on(e) && SIZE.Has(m.g(1))) @out.Add((m.start(), e!.Value, m.g(1), norm(t.Cut(m.end(), e.Value))));
        }
        return @out;
    }

    static readonly Rx LPLACE = re.compile(@"\((?:unsigned )?\w+ (?:volatile )?\*\)");
    /// <summary>places that are read although their value is still known from an earlier read: only a volatile place is loaded
    /// again (MscConvertVolatileOps); and the places of interlocked operations</summary>
    // rcalt.py:918
    public static Lst<string> unshared(Src s) {
        var @out = new Lst<string>();
        foreach (string ln in s.body)
            foreach (var m in LOCKED.finditer(ln)) {
                var q = LPLACE.match(ln, m.end());
                long? e = q is not null ? operand(ln, q.end()) : null;
                if (on(e)) {
                    string a = norm(ln.Cut(q!.end(), e));
                    if (!@out.Contains(a)) @out.Add(a);
                }
            }
        var ctx = rcmem.of(s);
        var fl = new Flow(tree(s));
        int N = fl.text.Count;
        var pred = new Lst<long>[N];
        for (int k = 0; k < N; k++) pred[k] = [];
        for (int k = 0; k < N; k++) foreach (long q in fl.succ[k]) pred[q].Add(k);
        var reads = new Dict<(string, string), Lst<(long, string)>>();
        foreach (var (k, t) in enumerate(fl.text)) {
            var w = STORE.match(t);
            foreach (var (a, b, T, x) in memory(t))
                if (!(w is not null && a == 0 && b == w.end(1))) reads.SetDefault((x, T), []).Add((k, t.Cut(a, b)));
        }
        foreach (var ((x, T), R) in reads.Items) {
            if (@out.Contains(x)) continue;
            var gen = new Set<long>(R.Select(r => r.Item1));
            if (R.Count != gen.Count) {
                @out.Add(x);
                continue;
            }
            if (R.Count < 2) continue;
            var P = rcmem.refs(R[0].Item2, ctx);
            var kill = new Set<long>(range(N).Where(k => rcmem.kills(fl.text[k], R[0].Item2, P, ctx) || CALL.Has(fl.text[k])));
            var inn = new bool[N];
            Array.Fill(inn, true);
            inn[fl.first] = false;
            bool ch = true;
            while (ch) {
                ch = false;
                for (int k = N - 1; k >= 0; k--) {
                    bool v = k != fl.first && pred[k].Count > 0 && all(pred[k], p => (inn[p] || gen.Has(p)) && !kill.Has(p));
                    if (v != inn[k]) {
                        inn[k] = v;
                        ch = true;
                    }
                }
            }
            if (any(gen, k => inn[k])) @out.Add(x);
        }
        return @out;
    }
    // rcalt.py:970
    public static Alt @volatile(string x) => s => {
        var o = s.copy(); long n = 0;
        for (int j = 0; j < o.body.Count; j++) {
            string ln = o.body[j];
            foreach (var (a, b, T, y) in sorted(memory(ln), reverse: true))
                if (y == x) {
                    ln = ln.Cut(null, a) + $"*(volatile {T}*)" + ln.Cut(a + T.Length + 4);
                    n++;
                }
            o.body[j] = ln;
        }
        return n != 0 ? o : null;
    };

    // ---- order of an exchange, statements in front of a test
    public static readonly Rx KEEP = re.compile(@"^(v\d+) = \1 \? \1 : \1;$");
    public static readonly Rx WHERE = re.compile(@"^(?:\([suf]\d\)|\()*(?:\*\((?:volatile )?\w+\*\)|v\d+\.|DAT_|[av]\d+\)*$)");
    public static readonly Rx ASSIGN = re.compile(@"^(?:auto )?(.+?) = (?!=)(.+);$");
    public static readonly Dict<(long, long), string> CLASS = new([((1, 1), "s1"), ((1, 2), "s2"), ((1, 4), "s4"), ((1, 8), "s8"), ((2, 1), "u1"), ((2, 2), "u2"), ((2, 4), "u4"), ((2, 8), "u8"),
        ((5, 4), "f4"), ((5, 8), "f8")]);

    static readonly Rx MEMBER = re.compile(@"\.m\d+_(\d+)_(\d+)\.f$"), ISV = re.compile(@"^v\d+$"), ISA = re.compile(@"^a\d+$");
    /// <summary>the cast that makes a value fit the place M</summary>
    // rcalt.py:991
    public static string fits(Src s, string M) {
        var m = TYPED.match(M);
        if (m is not null) return $"({m[1]})";
        m = MEMBER.search(M);
        string? T = m is not null ? CLASS.Get((int64(m.g(1)), int64(m.g(2)))) : ISV.Is(M) ? s.type(M).Item1 : ISA.Is(M) ? s.formals().Get(M) : null;
        return on(T) ? $"({T})" : "";
    }

    /// <summary>[(lines, t, T, X, Y)] of `t = X; X = Y; Y = t;`, also with both values loaded first (`t = X; u = Y; X = u; Y = t;`) and
    /// when the scheduler has mixed the lines with others that do not touch the places</summary>
    // rcalt.py:1004
    public static Lst<(Lst<long> L, string t, string T, string X, string Y)> exchanges(Src s) {
        var B = s.body; var @out = new Lst<(Lst<long> L, string t, string T, string X, string Y)>(); var used = new Set<long>();
        rcmem.Ctx? ctx = null;
        bool one(string v) { var rx = word(v); return count(B, x => rx.Has(x) && !KEEP.Is(x)) == 2; }
        foreach (var (i, ln) in enumerate(B)) {
            if (used.Has(i)) continue;
            var a = DEF.match(ln);
            if (a is null || a.g(1)[0] != 'v' || CALL.Has(ln) || !WHERE.Is(a.g(2))) continue;
            string t = a.g(1), X = a.g(2);
            var (T, arr) = s.type(t);
            if (!on(T) || arr) continue;
            long E = i;
            while (E < B.Count && E < i + 30 && ASSIGN.Is(B[E]) && !B[E].StartsWith("if ", "for ", "while ", "do ", "}", "{")) E++;
            var R = range(i + 1, E).Where(n => !used.Has(n)).ToLst();
            Lst<long> keeps(string v) => new(R.Where(n => KEEP.match(B[n]) is M m && m[1] == v));
            var M = R.ToDict(n => n, n => ASSIGN.match(B[n])!);
            long k = next(R.Where(n => norm(M[n].g(2)) == t && !CALL.Has(B[n])), -1);        // Y = t
            if (k < 0) continue;
            var kt = keeps(t); var rt = word(t);
            if (any(R, n => n < k && !kt.Contains(n) && rt.Has(B[n]))) continue;
            string Y = M[k].g(1);
            if (norm(X) == norm(Y) || !WHERE.Is(Y)) continue;
            Lst<long>? L = null;
            foreach (long n in R) {                           // X = Y  or  X = u
                if (n == k || norm(M[n].g(1)) != norm(X) || CALL.Has(B[n])) continue;
                string v = norm(M[n].g(2));
                if (v == norm(Y) && n < k) L = [i, n, k, .. kt];
                else if (ISV.Is(v) && v != t && one(v)) {
                    long h = next(R.Where(q => DEF.match(B[q]) is M d && d[1] == v && norm(d.g(2)) == norm(Y)), -1);
                    if (h >= 0 && h < n && h < k) L = [i, h, n, k, .. kt, .. keeps(v)];
                }
                break;
            }
            if (L is null) continue;
            ctx ??= new rcmem.Ctx(s.head, B, s.decl);
            if (any(range(i, max(L)), m => !L.Contains(m) && any(L, n => m < n && rcmem.clash(B[m], B[n], ctx)))) continue;
            used.Update(L);
            @out.Add((L, t, T!, X, Y));
        }
        var G = new Dict<string, Set<long>>();
        foreach (var p in @out) G.SetDefault(p.t, new Set<long>()).Update(p.L);
        return new(@out.Where(p => { var rx = word(p.t); return all(range(B.Count), n => !rx.Has(B[n]) || G[p.t].Has(n)); }));
    }

    /// <summary>t = X; X = Y; Y = t;  against  t = Y; Y = X; X = t;  for the exchanges in turn; one: the same temporary for all</summary>
    // rcalt.py:1055
    public static Alt exchange(Lst<long> turn, bool one = false) => s => {
        var P = exchanges(s);
        if (P.Count == 0 || maxOr(turn, 0) >= P.Count || one && new Set<string>(P.Select(p => p.T)).Count > 1) return null;
        var @new = new Dict<long, Lst<string>>(); var drop = new Set<long>();
        foreach (var (n, (L, t, T, X0, Y0)) in enumerate(P)) {
            string u = one ? P[0].t : t;
            var (X, Y) = turn.Contains(n) ? (Y0, X0) : (X0, Y0);
            @new[L[0]] = [$"{u} = ({T}){X};", $"{X} = {fits(s, X)}{Y};", $"{Y} = {fits(s, Y)}{u};"];
            drop.Update(L.Cut(1));
        }
        var o = s.copy();
        o.body = [];
        foreach (var (n, ln) in enumerate(s.body)) {
            if (drop.Has(n)) continue;
            if (@new.TryGet(n, out var q)) o.body.Extend(q);
            else o.body.Add(ln);
        }
        if (o.body == s.body) return null;
        o.decl = used(o.decl, o.body);
        return o;
    };

    /// <summary>[(name, turned exchanges, one temporary)]</summary>
    // rcalt.py:1078
    public static Lst<(string, Lst<long>, bool)> swaps(Src s) {
        long n = exchanges(s).Count;
        if (n == 0) return [];
        Lst<Lst<long>> S = n <= 3 ? new(range(1L << (int)n).Select(m => range(n).Where(k => (m >> (int)k & 1) != 0).ToLst())) :
            [[], .. range(n).Select(k => new Lst<long>([k])), range(n).ToLst()];
        var @out = new Lst<(string, Lst<long>, bool)>();
        foreach (bool one in n > 1 ? new[] { false, true } : [false])
            foreach (var t in S) @out.Add(("swap " + (t.Count > 0 ? ",".Join(t.Select(x => str(x))) : "none") + (one ? " one" : ""), t, one));
        return @out;
    }
    // rcalt.py:1087
    public static bool canhead(Lst<Nd> L, long i, Nd? up) {
        var p = i != 0 ? L[i - 1] : null;
        return isif(L[i]) && p is { line: true } && p.h.EndsWith(';') && !JUMP.Is(p.h) && !p.h.EndsWith(": ;") && p.h.Contains(" = ");
    }

    /// <summary>`S; if (C) { A } else { B }` came from S in both arms (FgTryHeadMerge)</summary>
    // rcalt.py:1093
    public static Alt head((string, long) k) => placed(k, canhead, (s, w) => {
        var (t, L, i, _) = w;
        Nd S = L[i - 1], n = L[i];
        M? d = DEF.match(S.h), st = STORE.match(S.h);
        string c = n.h;
        if (d is null && st is null || d is not null && word(d.g(1)).Has(c) ||
            st is not null && (CALL.Has(c) || rcmem.kills(S.h, c, rcmem.refs(c, rcmem.of(s)), rcmem.of(s))) ||
            CALL.Has(S.h) && PLACE.Has(c) || c.Contains(" = ")) return null;
        if (n.e is null) {
            if (jumps(n.b!) && i + 1 < L.Count) {
                n.b = [S, .. n.b!];
                L.SetCut(i - 1, i + 1, [n, S]);
                return made(s, t);
            }
            return null;
        }
        (n.b, n.e) = ([S, .. n.b!], [S, .. n.e]);
        L.Del(i - 1);
        return made(s, t);
    });

    /// <summary>does the way through the statements A leave them at the end</summary>
    // rcalt.py:1121
    public static bool falls(Lst<Nd> A) {
        if (A.Count == 0) return true;
        var x = A[-1L];
        if (x.line) return !JUMP.Is(x.h);
        if (isif(x) && x.e is not null) return falls(x.b!) || falls(x.e);
        return !x.h.StartsWith("for (;;");
    }
    static readonly Rx ISLABEL = re.compile(@"^L\d+:");
    // rcalt.py:1133
    public static bool cantail(Lst<Nd> L, long i, Nd? up) => isif(L[i]) && i + 1 < L.Count && L[i + 1].line && !JUMP.Is(L[i + 1].h) && !ISLABEL.Is(L[i + 1].h) &&
        (falls(L[i].b!) || L[i].e is not null && falls(L[i].e!));

    /// <summary>`if (C) { A } else { B } S;` came from S at the end of both arms (FgTryTailMerge, FgTryCommonTailMerge).  put: a
    /// variable that only hands a value to S is written into it</summary>
    // rcalt.py:1138
    public static Alt tail((string, long) k, bool put = false) => placed(k, cantail, (s, w) => {
        var (t, L, i, _) = w;
        Nd n = L[i], S = L[i + 1];
        var fl = new Flow(t);
        long q = next(range(fl.@ref.Count).Where(j => fl.@ref[j] is var (l, at, _) && ReferenceEquals(l, L) && at == i + 1), -1);
        var @new = new Lst<Lst<Nd>>(); long hit = 0;
        foreach (var A in new[] { n.b!, n.e ?? [] }) {
            var B = A.Copy(); string x = S.h;
            if (falls(B)) {
                while (put && B.Count > 0 && isset(B[-1L])) {
                    var m = DEF.match(B[-1L].h)!;
                    string v = m.g(1);
                    var (T, arr) = s.type(v);
                    var rx = word(v);
                    if (v[0] != 'v' || T is null || arr || q < 0 || live(fl, v)[q] || !rx.Has(x) || defines(x, v)) break;
                    x = rx.sub(_ => $"(({T})({m[2]}))", x);
                    B.Pop();
                    hit++;
                }
                B.Add(new Nd(x));
            }
            @new.Add(B);
        }
        if (put && hit == 0) return null;
        L.SetCut(i, i + 2, [new Nd(n.h, @new[0], @new[1].Count > 0 ? @new[1] : null, "}")]);
        return made(s, t);
    });
    /// <summary>the n statements behind the if</summary>
    // rcalt.py:1174
    public static Alt tails((string, long) k, long n) => s => {
        Src? o = s;
        foreach (long _ in range(n)) o = o is null ? null : tail(k)(o);
        return o;
    };

    // ---- a loop left through a flag in its condition
    public static readonly Rx CONST = re.compile(@"^(?:\((?:[su]\d|P)\))*(-?\d+)(?:ui64|i64|u)?$");
    // rcalt.py:1187
    public static bool isloop(Nd n) => !n.line && n.h.StartsWith("do {", "while (", "for (");
    /// <summary>value of an assignment `v = K;`, None = not a constant</summary>
    // rcalt.py:1191
    public static Int? constant(string t) => DEF.match(t) is M d && CONST.match(d.g(2)) is M m ? int128(m.g(1)) : null;

    /// <summary>(node of the loop's condition, texts of the statements that lead to the place behind the loop L[i], that place)</summary>
    // rcalt.py:1198
    public static (long, Set<string>, long)? exits(Flow fl, Lst<Nd> L, long i) {
        var n = L[i];
        long c = next(range(fl.@ref.Count).Where(k => fl.@ref[k] is var (l, at, part) && ReferenceEquals(l, L) && at == i && part is not null), -1);
        if (c < 0) return null;
        long e;
        if (n.h.StartsWith("for (;;")) {
            long b = next(range(fl.@ref.Count).Where(k => fl.@ref[k] is var (l, _, _) && fl.text[k] == "break;" && fl.succ[k].Count > 0 && within(n.b!, l)), -1);
            if (b < 0) return null;
            e = fl.succ[b][0];
        }
        else e = fl.succ[c][1];
        Set<string> W = new(["break;"]); long at_ = e; var seen = new Set<long>();
        while (!seen.Has(at_)) {
            seen.Add(at_);
            string x = fl.text[at_];
            var m = ENDLABEL.match(x);
            if (m is not null) W.Add($"goto {m[1]};");
            else if (JUMP.Is(x)) W.Add(x);
            if (m is null && !x.StartsWith("goto") || fl.succ[at_].Count == 0) break;
            at_ = fl.succ[at_][0];
        }
        foreach (var (lab, k0) in fl.lab.Items) {             // a label in front of the same return
            long k = k0;
            while (ENDLABEL.Is(fl.text[k]) && fl.succ[k].Count > 0) k = fl.succ[k][0];
            if (W.Has(fl.text[k]) && LEAVE.Is(fl.text[k])) W.Add($"goto {lab};");
        }
        return (c, W, e);
    }
    static readonly Rx ENDLABEL = re.compile(@"^(L\d+): ;$");
    /// <summary>is the list Q part of the list P, outside of loops and switches inside P</summary>
    // rcalt.py:1231
    public static bool within(Lst<Nd> P, Lst<Nd> Q) => ReferenceEquals(P, Q) || any(P, x => isif(x) && (within(x.b!, Q) || x.e is not null && within(x.e, Q)));

    /// <summary>[(variable or None, its value while the loop runs, value on the way out, nodes of the ways out)] of the loop L[i]</summary>
    // rcalt.py:1238
    public static Lst<(string? v, Int k0, Int k1, Lst<long> ways)> flagged(Flow fl, Lst<Nd> L, long i) {
        if (exits(fl, L, i) is not var (c, W, _)) return [];
        var ways = range(fl.@ref.Count).Where(k => fl.@ref[k] is var (l, _, _) && W.Has(fl.text[k]) && within(L[i].b!, l)).ToLst();
        if (ways.Count == 0) return [];
        var @out = new Lst<(string? v, Int k0, Int k1, Lst<long> ways)>();
        foreach (string v in once(fl.text.Where(t => constant(t) is not null).Select(t => DEF.match(t)!.g(1)))) {
            var (inn, _) = reaching(fl, v);
            // the one constant all definitions that reach a node give, None = not a constant or several
            Int? only(long k) {
                Int? r = null;
                foreach (long d in inn[k]) {
                    Int? x = d >= 0 ? constant(fl.text[d]) : null;
                    if (x is null || r is not null && r != x) return null;
                    r = x;
                }
                return r;
            }
            if (only(c) is not Int k0) continue;
            var by = new Dict<Int, Lst<long>>();
            foreach (long w in ways) if (only(w) is Int q && q != k0) by.SetDefault(q, []).Add(w);
            foreach (var (k1, w) in by.Items) @out.Add((v, k0, k1, w));
        }
        @out.Add((null, 0, 1, ways));
        return @out;
    }

    /// <summary>the statements P with the ways out (positions in out) led to the end of P: 0 no way out, 1 some, 2 every way</summary>
    // rcalt.py:1263
    public static long guard(Lst<Nd> P, Dict<(Id, long), string> @out, string test) {
        for (int j = 0; j < P.Count; j++) {
            var n = P[j];
            if (n.line) {
                if (@out.TryGet((new Id(P), j), out string? x)) {
                    P.SetCut(j, null, x != "" ? [new Nd(x)] : []);
                    return 2;
                }
                continue;
            }
            if (!isif(n)) continue;
            long a = guard(n.b!, @out, test);
            long b = n.e is not null ? guard(n.e, @out, test) : 0;
            if (a == 0 && b == 0) continue;
            var rest = P.Cut(j + 1);
            if (rest.Count == 0) return a == 2 && b == 2 ? 2 : 1;
            P.DelCut(j + 1);
            if (a == 2 && b == 2) return 2;
            if (a == 2 && b == 0) {
                if (n.e is null || falls(n.e)) n.e = [.. (n.e ?? []), .. rest];
            }
            else if (b == 2 && a == 0) {
                if (falls(n.b!)) n.b!.Extend(rest);
            }
            else P.Add(new Nd(iff(test), rest, null, "}"));
            return 1;
        }
        return 0;
    }

    static readonly Rx DOEND = re.compile(@"^\} while \((.*)\);$"), WHILE = re.compile(@"^while \((.*)\) \{$");
    /// <summary>a way that leaves the loop k with v = k1 set came from a test of v in the loop's condition: the way was led past the
    /// test because its outcome was known (GoptConstantFoldCompareBlk).  v None = a flag that is gone in the bytes</summary>
    // rcalt.py:1295
    public static Alt flag((string, long) k, string? v, Int k1) => placed(k, (L, i, up) => isloop(L[i]), (s, w) => {
        var (t, L, i, _) = w;
        var fl = new Flow(t);
        var F = flagged(fl, L, i).Where(x => x.v == v && x.k1 == k1).ToLst();
        if (F.Count == 0) return null;
        var (_, k0, _, ways) = F[0];
        Lst<string> extra = [];
        string name = v ?? s.@new();
        if (v is null) extra = [$"s1 {name};"];
        var @out = new Dict<(Id, long), string>();
        foreach (long x in ways) @out[(new Id(fl.@ref[x]!.Value.L), fl.@ref[x]!.Value.i)] = v is null ? $"{name} = 1;" : "";
        string test = $"{name} == {k0}";
        string joined(string c) => c is "1" or "true" ? test : $"{test} && ({c})";
        var n = L[i];
        guard(n.b!, @out, test);
        if (n.h.StartsWith("do {")) {
            var m = DOEND.match(n.z!);
            if (m is null) return null;
            n.z = $"}} while ({joined(m.g(1))});";
        }
        else if (n.h.StartsWith("while (")) n.h = $"while ({joined(WHILE.match(n.h)!.g(1))}) {{";
        else if (n.h.StartsWith("for (;;")) n.h = $"while ({test}) {{";
        else return null;
        if (v is null) L.Insert(i, new Nd($"{name} = 0;"));
        return made(s, t, extra);
    });

    /// <summary>[(name, place of the loop, variable, value on the way out)]</summary>
    // rcalt.py:1336
    public static Lst<(string, (string, long), string?, Int)> flags(Src s) {
        var t = tree(s);
        Flow? fl = null; var M = new Lst<(string, (string, long), string?, Int)>();
        foreach (var (k, (L, i, _)) in places_of(t).ToLst()) {
            if (!isloop(L[i])) continue;
            fl ??= new Flow(t);
            foreach (var (v, _, k1, _) in flagged(fl, L, i)) M.Add(($"flag {v ?? "new"} {k.Item1.Cut(null, 30)}{(k.Item2 != 0 ? $" #{k.Item2}" : "")}", k, v, k1));
        }
        return M;
    }

    // ---- one variable or two
    /// <summary>nodes at whose end v is still needed</summary>
    // rcalt.py:1350
    public static Lst<bool> live(Flow fl, string v) {
        Rx rx = word(v), st = sets(v);
        int N = fl.text.Count;
        var use = fl.text.Select(t => rx.Has(st.sub("", t))).ToArray();
        var de = fl.text.Select(t => defines(t, v)).ToArray();
        var inn = new bool[N]; bool ch = true;
        var @out = new bool[N];
        while (ch) {
            ch = false;
            for (int k = 0; k < N; k++) {
                bool o = any(fl.succ[k], q => inn[q]);
                bool i = use[k] || o && !de[k];
                if (o != @out[k] || i != inn[k]) (@out[k], inn[k], ch) = (o, i, true);
            }
        }
        return new(@out);
    }
    /// <summary>do x and y hold different values at the same time? Where one of them is set the other one must not be read any more; the statement `copy` (x = y) may do it, both are the same behind it. RC_OFF=lives: never asked</summary>
    public static bool lives(Src s, string x, string y, string? copy = null) {
        if (LIVES) return false; var fl = new Flow(tree(s)); Lst<bool> lx = live(fl, x), ly = live(fl, y); Rx sx = sets(x), sy = sets(y);
        foreach (var (k, t) in enumerate(fl.text)) if (lx[k] && sy.Has(t) && !same(k, x) || ly[k] && sx.Has(t) && t != copy && !same(k, y)) return true; return false;
        // `x = 0; .. y = 0;` in one straight stretch: both hold the same number
        bool same(long k, string other) {
            if (NUMBER.match(fl.text[k]) is not { } m) return false; var so = sets(other);
            for (long i = k - 1; i >= 0 && NUMBER.match(fl.text[i]) is { } q; i--) if (so.Has(fl.text[i])) return q.g(1) == m.g(1); return false;
        }
    }
    static readonly Rx NUMBER = re.compile(@"^\s*v\d+ = ((?:\(\w+\))*-?[\d.]+\w*);$");
    static readonly bool LIVES = (Environment.GetEnvironmentVariable("RC_OFF") ?? "").Split(',').Contains("lives");
    /// <summary>definitions of v that reach the entry of every node (-1 = the value at the entry)</summary>
    // rcalt.py:1368
    public static (Lst<Set<long>> inn, Lst<bool> de) reaching(Flow fl, string v) {
        var de = fl.text.Select(t => defines(t, v)).ToLst();
        var inn = fl.text.Select(_ => new Set<long>()).ToLst(); Lst<long> todo = [fl.first];
        inn[fl.first].Add(-1);
        while (todo.Count > 0) {
            long k = todo.Pop();
            var o = de[k] ? new Set<long>([k]) : inn[k];
            foreach (long q in fl.succ[k])
                if (!(o <= inn[q])) {
                    inn[q].Update(o);
                    todo.Add(q);
                }
        }
        return (inn, de);
    }
    /// <summary>is the set {d}</summary>
    static bool only(Set<long> S, long d) => S.Count == 1 && S.Has(d);

    /// <summary>(variable, number of the assignment) whose value is used on its own before it meets another one</summary>
    // rcalt.py:1383
    public static Lst<(string, long)> splits(Src s) {
        var fl = new Flow(tree(s)); string B = "\n".Join(s.body); var @out = new Lst<(string, long)>();
        foreach (string v in once(s.body.Select(x => DEF.match(x)).Where(m => m is not null && m.g(1)[0] == 'v').Select(m => m!.g(1)))) {
            if (B.Takes(v) || s.type(v) is (null, _) or (_, true)) continue;
            var rx = word(v);
            if (sets(v).findall(B).Count != count(s.body, x => defines(x, v))) continue;                 // assigned inside a condition
            var (inn, de) = reaching(fl, v);
            var D = range(de.Count).Where(k => de[k]).ToLst();
            if (D.Count < 2) continue;
            var use = range(fl.text.Count).Select(k => rx.Has(de[k] ? DEF.match(fl.text[k])!.g(2) : fl.text[k])).ToLst();
            D = sorted(D, reverse: true);                     // the nodes are numbered from the end of the text
            foreach (var (n, d) in enumerate(D))
                if (any(range(use.Count), k => use[k] && only(inn[k], d)) && any(range(use.Count), k => use[k] && inn[k].Has(d) && inn[k].Count > 1)) @out.Add((v, n));
        }
        return @out;
    }

    /// <summary>the copy that PpEliminateMoves / the allocator merged at a join: a variable of its own for the n-th assignment of
    /// v, copied to v where the ways meet</summary>
    // rcalt.py:1405
    public static Alt apart(string v, long n) => s => {
        if (!splits(s).Contains((v, n))) return null;
        var t = tree(s);
        var fl = new Flow(t);
        var (inn, de) = reaching(fl, v);
        long d = sorted(range(de.Count).Where(k => de[k]), reverse: true)[n];
        var lv = live(fl, v);
        var rx = word(v); string u = s.@new();
        var ends = new Lst<(long, long, long)>();
        foreach (long k in range(de.Count)) {
            if (!(k == d || only(inn[k], d) && !de[k])) continue;
            foreach (var (j, q) in enumerate(fl.succ[k]))
                if (!only(inn[q], d) && lv[k] && (rx.Has(de[q] ? DEF.match(fl.text[q])!.g(2) : fl.text[q]) || lv[q] && !de[q])) ends.Add((k, j, q));
        }
        var ins = new Dict<(Id, long), (Lst<Nd>, bool)>(); var arms = new Lst<Nd>();
        foreach (var (k, j, _) in ends) {
            var (L, i, part) = fl.@ref[k]!.Value;
            var x = L[i];
            if (x.line) ins[(new Id(L), i)] = (L, JUMP.Is(x.h) || x.h.StartsWith("goto"));
            else if (isif(x) && part == 0 && x.e is null && j == 1) arms.Add(x);
            else return null;
        }
        foreach (long k in range(de.Count)) {                 // the uses that see only this value
            if (fl.@ref[k] is not var (L, i, part) || !(k == d || only(inn[k], d))) continue;
            if (L[i].line) {
                if (de[k]) {
                    string e = DEF.match(L[i].h)!.g(2);
                    L[i] = new Nd($"{(k == d ? u : v)} = {(k == d ? e : rx.sub(u, e))};");
                }
                else L[i] = new Nd(rx.sub(u, L[i].h));
            }
            else if (part == 0) L[i].h = rx.sub(u, L[i].h);
            else L[i].z = rx.sub(u, L[i].z!);
        }
        foreach (var x in arms) x.e = [new Nd($"{v} = {u};")];
        foreach (var ((_, i), (L, before)) in sorted(ins.Items, q => -q.k.Item2)) L.Insert(before ? i : i + 1, new Nd($"{v} = {u};"));
        return made(s, t, [$"    {s.type(v).Item1} {u};"]);
    };

    /// <summary>w = f(v) where v is not needed any more: the same variable assigned again.  v is a parameter as well: its new value is written into
    /// it.  The two registers have the same width, the class (pointer, signed, unsigned) is a guess of the lifter: it follows the one variable</summary>
    // rcalt.py:1455
    public static Alt own(string w, string v) => s => {
        (string?, bool) kind(string x) => x[0] == 'v' ? s.type(x) : (s.formals().Get(x), false);
        var T = s.type(w); var U = kind(v);
        if (T != U && !T.Item2 && !U.Item2 && T.Item1 is string T0 && U.Item1 is string U0 && rctype.SIZE.Has(T0) && rctype.SIZE.Has(U0) && rctype.SIZE[T0] == rctype.SIZE[U0]) {
            var (x, X) = T0 == "P" || U0 != "P" && w[0] == 'v' && v[0] == 'a' ? (w, U0) : (v, T0);
            if (rctype.retype(x, X)(s) is not Src r) return null;
            s = r;
            (T, U) = (s.type(w), kind(v));
        }
        string B = "\n".Join(s.body);
        if (T.Item1 is null || T != U || B.Takes(w) || B.Takes(v)) return null;
        var fl = new Flow(tree(s));
        Lst<bool> lw = live(fl, w), lv = live(fl, v);
        Rx sw = sets(w), sv = sets(v);
        foreach (var (k, t) in enumerate(fl.text)) if (lv[k] && sw.Has(t) || lw[k] && sv.Has(t)) return null;
        if (v[0] == 'a' && lw[fl.first] && !DEF.Is(fl.text[fl.first])) return null;
        var o = s.copy();
        Rx rx = word(w), dx = re.compile($@"^.*\b{w};$");
        o.body = new(s.body.Select(x => rx.sub(v, x)));
        o.decl = new(o.decl.Where(d => !dx.Is(d)));
        o.body = new(o.body.Where(x => !(DEF.match(x) is M m && m[1] == v && bare2(m.g(2)) == v)));
        return o;
    };

    static readonly Rx MOVED = re.compile(@"^(v\d+) = (?:\((?:s8|u8|s4|u4|P)\))?(v\d+);$");
    /// <summary>`w = v;` where v is not needed any more: one variable.  A helper with several returns writes its result into the variable the caller assigns it to (InlineInlinee, UseCallDst), so the caller
    /// has no copy of its own.  The copy is no matter of taste: a comparison behind it is then one of w, and the ways that set v to a constant are not led past it</summary>
    public static Src? once_copied(Src s) {
        var o = s; bool any = false;
        for (int round = 0; round < 60; round++) {
            Src? n = null; foreach (string ln in o.body) if (MOVED.match(ln) is M m && m.g(1) != m.g(2) && own(m.g(1), m.g(2))(o) is { } q) { n = q; break; }
            if (n is null) break; o = n; any = true;
        }
        return any ? o : null;
    }

    public static readonly Rx SIMPLE = re.compile(@"^(?!return\b|goto\b|break;|continue;|L\d+:|switch\b).*;$");

    /// <summary>the arm A as one expression with the value it leaves in v; None = it does more than an expression can</summary>
    // rcalt.py:1488
    public static string? value_of(Lst<Nd> A, string v, string T) {
        if (A.Count == 0) return null;
        var x = A[-1L]; string e;
        if (x.line) {
            var m = DEF.match(x.h);
            if (m is null || m[1] != v || x.h.StartsWith("auto ")) return null;
            e = m.g(2);
        }
        else {
            if (!isif(x) || x.e is null) return null;
            string? a = value_of(x.b!, v, T), b = value_of(x.e, v, T);
            if (a is null || b is null) return null;
            e = $"{cond(x)} ? ({T})({a}) : ({T})({b})";
        }
        var rx = word(v);
        var F = A.Cut(null, -1);
        foreach (var y in F) if (!y.line || !SIMPLE.Is(y.h) || y.h.StartsWith("auto ") || rx.Has(y.h)) return null;
        return A.Count > 1 ? ", ".Join(F.Select(y => y.h.Cut(null, -1)).Append($"({T})({e})")) : e;
    }

    static readonly Lst<string> SIZES = ["s1", "u1", "s2", "u2", "s4", "u4", "s8", "u8", "f4", "f8", "P"];
    /// <summary>(v, first index, expression, reads behind it) when the test L[i] only chooses the value of one variable</summary>
    // rcalt.py:1511
    public static (string v, long k, string e, long n)? chosen(Src s, Lst<Nd> t, Lst<Nd> L, long i, Tup? sizes = null) {
        var x = L[i];
        if (x.line) return null;
        Nd? last = x.b!.Count > 0 ? x.b[-1L] : null;
        while (last is { line: false }) last = last.b!.Count > 0 ? last.b[-1L] : null;
        var m = DEF.match(last?.h ?? "");
        if (m is null || m.g(1)[0] != 'v') return null;
        string v = m.g(1);
        var (T, arr) = s.type(v);
        var rx = word(v);
        if (T is null || !(sizes is null ? SIZES.Contains(T) : sizes.Any(z => z == T)) || arr || any(s.body, y => y.Takes(v)) || rx.Has(cond(x))) return null;
        string? a = value_of(x.b, v, T), b; long k = i;
        if (a is null) return null;
        if (x.e is not null) b = value_of(x.e, v, T);
        else {
            var q = i != 0 ? L[i - 1] : null;
            m = q is { line: true } ? DEF.match(q.h) : null;
            if (m is null || m[1] != v || q!.h.StartsWith("auto ") || CALL.Has(q.h) || rx.Has(a)) {
                var e = s.body.Where(y => defines(y, v)).Select(y => DEF.match(y)!.g(2)).Where(y => y != a).ToLst();     // a constant that stands in v from
                if (e.Count != 1 || rctype.number(e[0]) is null) return null;                                        // further up: `v = c ? a : 1`, the
                b = e[0];                                                                                            // register has the 1 already
            }
            else (b, k) = (m.g(2), i - 1);
        }
        if (b is null) return null;
        long n = sum(s.body, y => rx.findall(y).Count - (defines(y, v) ? 1 : 0));
        return (v, k, $"{cond(x)} ? ({T})({a}) : ({T})({b})", n);
    }

    /// <summary>the value two ways leave in one variable came from `c ? a : b`: a nameless temporary of the front end (symbol kind 3).
    /// Read inside an expression it stays nameless (GoptCanCopyValue, the allocator's order), assigned to a variable its
    /// definitions write that variable (GoptReverseCopyProp) unless something in between forbids it</summary>
    // rcalt.py:1546
    public static Alt choice((string, long) k, bool put) => placed(k, anyif, (s, w) => {
        var (t, L, i, _) = w;
        if (chosen(s, t, L, i) is not var (v, j, e, n)) return null;
        if (!put) {
            L.SetCut(j, i + 1, [new Nd($"{v} = {e};")]);
            return made(s, t);
        }
        if (n != 1 || i + 1 >= L.Count) return null;
        var rx = re.compile($@"(?<![\w.&]){v}\b");
        foreach (long q in range(i + 1, L.Count)) {
            var y = L[q];
            if (rx.Has(y.h)) {
                if (!y.line && !isif(y)) return null;         // a loop's condition is evaluated again
                string g = rx.sub(_ => "(" + e + ")", y.h);
                if (y.line) L[q] = new Nd(g);
                else y.h = g;
                L.DelCut(j, i + 1);
                return made(s, t);
            }
            if (!y.line || !SIMPLE.Is(y.h) || CALL.Has(y.h)) return null;
        }
        return null;
    });

    public static readonly Rx PUT = re.compile(@"^\*\((volatile )?([su][1248]|f[48])\*\)(.*?) = (.*);$");
    public static readonly Rx NIL = re.compile(@"^memset\(\(void\*\)(.*), \(int\)0, \(size_t\)([1248])i64\);$");

    static readonly Rx NUMCAST = re.compile(@"\([su][1248]\)(?=(?:\([su][1248]\))*-?\d+\b)");
    /// <summary>how many last statements are the same in both arms, casts of constants aside</summary>
    // rcalt.py:1589
    public static long common(Nd x) {
        long q = 0;
        while (q < min(x.b!.Count, x.e!.Count) && x.b[-1 - q].line && x.e[-1 - q].line && NUMCAST.sub("", x.b[-1 - q].h) == NUMCAST.sub("", x.e[-1 - q].h)) q++;
        return q;
    }

    /// <summary>an if whose two ways go on at the same place, as [head, arm, other arm]; `if (c) { A; return; } B; return;` counts as well.
    /// -> (node, how many statements behind the if belong to it, the jump that has to stand behind it or None)</summary>
    // rcalt.py:1598
    public static (Nd, long, Nd?) bothways(Lst<Nd> L, long i, Nd? up) {
        var x = L[i];
        if (!isif(x) || x.e is not null || !jumps(x.b!)) return (x, 0, null);
        var j = x.b![-1L]; var R = L.Cut(i + 1);
        if (R.Count > 0 && R[-1L] == j) return (new Nd(x.h, x.b.Cut(null, -1), R.Cut(null, -1), x.z!), R.Count, j);
        return R.Count > 0 && up == j ? (new Nd(x.h, x.b.Cut(null, -1), R, x.z!), R.Count, null) : (x, 0, null);
    }

    /// <summary>the matches of the two stores when both arms end with a store to the same place, or None.  `xor eax,eax; mov [m],al` alone is
    /// read as memset; beside `mov eax,1; mov [m],al` it is the other half of `*m = c ? 1 : 0`</summary>
    // rcalt.py:1610
    public static (M, M)? puts(Lst<Nd> L, long i, Nd? up = null) {
        var x = bothways(L, i, up).Item1;
        if (!isif(x) || x.b!.Count == 0 || !on(x.e)) return null;
        long q = common(x) + 1;                               // (statements equal in both arms may stand behind the stores)
        if (x.b.Count < q || x.e!.Count < q || !x.b[-q].line || !x.e[-q].line) return null;
        string[] Y = [x.b[-q].h, x.e[-q].h];
        var R = Y.Select(y => PUT.match(y)).ToArray();
        foreach (int j in new[] { 0, 1 }) {
            M? z = NIL.match(Y[j]), o = R[1 - j];
            if (R[j] is null && z is not null && o is not null && o.g(2)[1] == z.g(2)[0]) R[j] = PUT.match($"*({o[1]}{o[2]}*){z[1]} = ({o[2]})0;");
        }
        return R[0] is M a && R[1] is M b && a[2] == b[2] && a[3] == b[3] && a[4] != b[4] ? (a, b) : null;
    }
    // rcalt.py:1628
    public static bool canbehind(Lst<Nd> L, long i, Nd? up = null) => puts(L, i, up) is not null;

    static readonly Rx ISNUM = re.compile(@"^(?:\([su]\d\))*(-?\d+)$");
    /// <summary>`if (c) { A *p = x; } else { B *p = y; }` came from ONE store behind the ways: the value was chosen first.  The block with the store
    /// is short, so it is copied to both ways when a jump leaves it (rc_passes: tail duplication), and each copy gets its own value.
    /// temp: the value is nameless, `*p = c ? (A, x) : (B, y)` (operator new with its test: `*p = q ? (construct, q) : 0`)</summary>
    // rcalt.py:1632
    public static Alt behind((string, long) k, bool temp) => placed(k, canbehind, (s, w) => {
        var (t, L, i, up) = w;
        var (a, b) = puts(L, i, up)!.Value;
        var (n, took, jump) = bothways(L, i, up);
        L[i] = n;
        if (took != 0) L.SetCut(i + 1, null, jump is not null ? [jump] : []);
        long q = common(n);
        if (q != 0) {
            L.SetCut(i + 1, i + 1, n.b!.Cut(-q));
            (n.b, n.e) = (n.b.Cut(null, -q), n.e!.Cut(null, -q));
        }
        string T = a.g(2), D = $"*({a[1]}{a[2]}*){a[3]}";
        M? K0 = ISNUM.match(a.g(4)), K1 = ISNUM.match(b.g(4));
        if (temp && K0 is not null && K1 is not null && T[0] != 'f' && n.b!.Count == 1 && n.e!.Count == 1) {     // two constants: an int, whatever the size of the place
            L[i] = new Nd($"{D} = {cond(n)} ? {K0[1]} : {K1[1]};");
            return made(s, t);
        }
        if (temp) {
            string v = s.@new();
            string? x = value_of([.. n.b!.Cut(null, -1), new Nd($"{v} = {a[4]};")], v, T), y = value_of([.. n.e!.Cut(null, -1), new Nd($"{v} = {b[4]};")], v, T);
            if (x is null || y is null) return null;
            L[i] = new Nd($"{D} = {cond(n)} ? ({T})({x}) : ({T})({y});");
            return made(s, t);
        }
        string u = s.@new();
        n.b![-1L] = new Nd($"{u} = {a[4]};");
        n.e![-1L] = new Nd($"{u} = {b[4]};");
        L.Insert(i + 1, new Nd($"{D} = {u};"));
        return made(s, t, [$"    {T} {u};"]);
    });

    static readonly Rx CALLEE = re.compile(@"(FUN_[0-9a-f]+|\(\((VC\d+)\*\).*\)->v)$");
    /// <summary>(callee's text, number of the argument) when the variable v stands alone as an argument in the statement x</summary>
    // rcalt.py:1670
    public static (string name, long n, M m)? argument(string x, string v) {
        var m = re.search($@"(?<=[(,])( ?)(?:\([su][1248]\))*{v}(?=[,)])", x);
        if (m is null || word(v).findall(x).Count != 1) return null;
        long d = 0, n = 0, i = m.start() - 1;
        while (i >= 0) {
            char c = x.At(i);
            d += c == ')' ? 1 : c == '(' ? -1 : 0;
            if (d < 0) break;
            n += d == 0 && c == ',' ? 1 : 0;
            i--;
        }
        var k = CALLEE.search(x.Cut(null, max(i, 0)));
        return k is not null ? (on(k[2]) ? k.g(2) : k.g(1), n, m) : null;
    }

    static readonly Rx TRUTH = re.compile(@"^(?:\([su]\d\))*([01])$");
    /// <summary>`if (c) v = 1; else v = 0;` in front of the call that takes v and is its only reader</summary>
    // rcalt.py:1687
    public static ((string name, long n, M m) g, bool yes)? canlogic(Src s, Lst<Nd> L, long i) {
        var x = L[i];
        if (!isif(x) || i + 1 >= L.Count || !L[i + 1].line || x.e is null || x.b!.Count != 1 || x.e.Count != 1 || !isset(x.b[0]) || !isset(x.e[0])) return null;
        M a = DEF.match(x.b[0].h)!, b = DEF.match(x.e[0].h)!;
        M? K0 = TRUTH.match(a.g(2)), K1 = TRUTH.match(b.g(2));
        string v = a.g(1);
        var rx = word(v);
        if (v != b[1] || K0 is null || K1 is null || K0[1] == K1[1] || sum(s.body, y => rx.findall(y).Count) != 3) return null;
        return argument(L[i + 1].h, v) is { } g ? (g, K0[1] == "1") : null;
    }

    /// <summary>`f(a &amp;&amp; b)`: a truth value given to a parameter of 1 byte.  The front end writes 1 with 1 byte and 0 with 4 (`mov dl, 1` / `xor edx,
    /// edx`); a variable of 1 byte clears its own byte, an int one is set with `mov edx, 1` (probes p3, p4)</summary>
    // rcalt.py:1702
    public static Alt logic((string, long) k) => s => {
        var t = tree(s);
        if (at(t, k, (l, j, _) => canlogic(s, l, j) is not null) is not var (L, i, _)) return null;
        var ((name, n, m), yes) = canlogic(s, L, i)!.Value;
        string c = yes ? cond(L[i]) : deny(cond(L[i])), y = L[i + 1].h;
        L[i + 1] = new Nd(y.Cut(null, m.start()) + m[1] + $"(u1)({c})" + y.Cut(m.end()));
        L.Del(i);
        var o = made(s, t);
        var rx = re.compile(name[0] == 'V' ? $@"^(struct {name} : .*\bv\()([^()]*)(\);.*)$" : $@"^(extern .*\b{name}\()([^()]*)(\);.*)$");
        foreach (var (j, h) in enumerate(o.head)) {
            var z = rx.match(h);
            var A = z is not null ? z.g(2).SplitBy(", ") : [];
            if (n < A.Count) {
                A[n] = "u1";
                o.head = [.. o.head.Cut(null, j), z!.g(1) + ", ".Join(A) + z[3], .. o.head.Cut(j + 1)];
                return o;
            }
        }
        return null;
    };

    public static readonly Rx ONES = re.compile(@"\((s2|s4)\)-1\b|(?<![\w.)])-1\b(?!\.)");

    /// <summary>pointer v as one through which nothing else is reached (`PR`: __restrict), or an ordinary one again.  The compiler takes three kinds
    /// of pointers that way (WpaBottomUpLocalProcessFunc 1010daf0, WpaBUProcessDefinitions 1010df20, WpaTupIsRestrictCall 10103640):
    /// the place for an object returned by value, `__restrict` ones, and a variable that only ever holds 0 or the result of a
    /// `__declspec(restrict)` function (malloc; not operator new).  ComputeSymPointsAtSets 100708f0 gives each an object of its own, so
    /// accesses through it may pass others</summary>
    // rcalt.py:1732
    public static Alt unaliased(string v) => own => {
        var o = own.copy();
        (string a, string b)[] P = [($@"\bPR {v}\b", "P " + v), ($@"\bP {v}\b", "PR " + v)];
        if (!any(o.head, x => x.Contains("__restrict PR;")))                // a text stored before the name existed
            o.head = new(o.head.Select(x => x.Replace("typedef P_* P;", "typedef P_* P; typedef P_* __restrict PR;")));
        if (v[0] == 'a') {
            string h = o.head[-1L], x = h;
            foreach (var (a, b) in P)
                if (re.search(a, h) is not null) {
                    x = re.sub(a, b, h);
                    break;
                }
            o.head = [.. o.head.Cut(null, -1), x];
            return x != h ? o : null;
        }
        foreach (var (i, d) in enumerate(own.decl))
            foreach (var (a, b) in P)
                if (re.match(a + ";$", d) is not null) {
                    o.decl[i] = b + ";";
                    return o;
                }
        return null;
    };

    static readonly Rx PDECL = re.compile(@"^PR? (v\d+);$"), ACCESS = re.compile(@"\*\((?:volatile )?\w+\*\)"), STARTS = re.compile(@"^\*\(");
    /// <summary>pointers with an access behind which another place is read or written</summary>
    // rcalt.py:1757
    public static Lst<string> frees(Src s) {
        string B = " ; ".Join(s.body);
        var P = s.formals().Items.Where(p => p.v is "P" or "PR").Select(p => p.k).ToLst();
        P.Extend(s.decl.Select(d => PDECL.match(d)).Where(m => m is not null).Select(m => m!.g(1)));
        if (ACCESS.findall(B).Count < 2 || !any(s.body, x => STARTS.Is(x))) return [];
        return new(P.Where(v => re.search($@"\*\((?:volatile )?\w+\*\)\(?\(s8\){v}\b", B) is not null));
    }
    /// <summary>the statements in which the constant of 2 or 4 bytes with all bits set stands</summary>
    // rcalt.py:1766
    public static Lst<long> ones(Src s) => range(s.body.Count).Where(i => ONES.Has(s.body[i])).ToLst();

    static readonly Rx MINUS = re.compile(@"^\*\((volatile )?s([24])\*\)(.*) = (?:\(s2\))?-1;$");
    /// <summary>-1 as int and 0xffffffff as unsigned are two constants for the compiler: `GrgRewriteImmedAsReg` 10188c00 (which register holds a
    /// constant) and `Tuple::CmpLeafs` (known values) compare both 4-byte halves, and only the signed one has its upper half set.  So a
    /// store that keeps the constant although a register holds it (`or r,-1` in front of `lock xadd`), or two registers with it, show that
    /// the source mixes both.  k: the k-th statement with the constant, None = all</summary>
    // rcalt.py:1771
    public static Alt unsigned(long? k = null) => own => {
        var B = own.body.Copy(); var L = ones(own);
        foreach (long i in k is null ? L : L.Cut(k, k + 1)) {
            var m = MINUS.match(B[i]);
            B[i] = m is not null ? $"*({m[1]}u{m[2]}*){m[3]} = {(m[2] == "2" ? "(u2)65535" : "4294967295u")};" : ONES.sub(q => q[1] == "s2" ? "(u2)65535" : "4294967295u", B[i]);
        }
        if (B == own.body) return null;
        var o = made(own, nodes(B));
        var V = zip(own.body, B).Where(p => p.a != p.b).Select(p => DEF.match(p.b)).Where(m => m is not null && rctype.number(m.g(2)) is not null).Select(m => m!.g(1));
        foreach (string v in sorted(once(V)))
            if (rctype.of(o, v) is "s2" or "s4") o = rctype.retype(v, "u" + rctype.of(o, v)![1])(o) ?? o;       // a variable of the signed type would turn it into -1 again
        return o;
    };

    const string PLAIN = "extern \"C\" ", QUIET = "extern \"C\" __declspec(noalias) ";
    static readonly Rx PROTO = re.compile(@"^extern ""C"" (?:__declspec\(noalias\) )?[^=;]*?\b(\w+)\(.*\);$");
    /// <summary>functions of the text that are called by name and could be declared `__declspec(noalias)`</summary>
    public static Lst<string> callees(Src s) {
        string B = " ; ".Join(s.body);
        return new(s.head.SelectMany(h => h.Split('\n')).Select(h => PROTO.match(h)).Where(m => m is not null && !m[0]!.Contains("noreturn")).Select(m => m!.g(1)).Where(f => B.Contains(f + "(")).Distinct());
    }
    /// <summary>callee f as one that touches only what its arguments point at, or an ordinary one again (null: all of them).  ItfBuildCallInterf 100d0d40
    /// asks the callee's summary when its body stood in front in the same file, and `__declspec(noalias)` (FE+0x20 bit 0x8000000) for every other one:
    /// then the address of a local handed over does not escape, and globals and other memory keep their values over the call</summary>
    public static Alt vowed(string? f) => own => {
        var F = f is null ? callees(own) : [f]; bool turned = false;
        string one(string h) {
            var m = PROTO.match(h); if (m is null || !F.Contains(m.g(1))) return h; bool had = h.StartsWith(QUIET, StringComparison.Ordinal);
            if (f is null && had) return h; turned = true;
            return had ? PLAIN + h[QUIET.Length..] : QUIET + h[PLAIN.Length..];
        }
        var o = own.copy(); o.head = new(o.head.Select(x => string.Join("\n", x.Split('\n').Select(one))));
        return turned ? o : null;
    };

    /// <summary>[(kind, name, function)]</summary>
    // rcalt.py:1792
    public static Lst<(string, string, Alt)> alternatives(Src s) {
        var M = new Lst<(string, string, Alt)>(frees(s).Select(v => ("free", "free " + v, unaliased(v))));
        if (Environment.GetEnvironmentVariable("RCALT_vow") != "0" && callees(s) is { Count: > 0 } Q) {
            M.Extend(Q.Select(f => ("free", "quiet " + f, vowed(f))));
            if (Q.Count > 1) M.Add(("free", "quiet callees", vowed(null)));
        }
        var t = tree(s);
        long n = 0, g = 0;
        foreach (var (k, (L, i, up)) in places_of(t).ToLst()) {
            var x = L[i];
            string nm = k.Item1.Cut(null, 44) + (k.Item2 != 0 ? $" #{k.Item2}" : "");
            if (canshare(L, i, up)) {
                n++;
                M.Add(("exit", "share return " + nm, share(k)));
            }
            if (canpart(L, i, up)) M.Add(("exit", "part return " + nm, part(k)));
            if (!isif(x)) continue;
            if (canguard(L, i, up)) {
                g++;
                M.Add(("guard", "guard " + nm, guard(k, false)));
                if (tops(cond(x), "&&").Count > 1) M.Add(("guard", "guards " + nm, guard(k, true)));
            }
            if (cantwice(L, i, up)) M.Add(("twice", "an arm for each test " + nm, twice(k)));
            if (cantail(L, i, up)) {
                M.Add(("tail", "tail " + nm, tail(k)));
                M.Add(("tail", $"tail {nm}, put", tail(k, true)));
                long m = next(range(i + 1, L.Count).Where(q => !L[q].line || JUMP.Is(L[q].h) || ISLABEL.Is(L[q].h)), L.Count);
                if (m - i > 2) M.Add(("tail", $"tails {min(m - i - 1, 6)} {nm}", tails(k, min(m - i - 1, 6))));
            }
            if (cansplit(L, i))
                foreach (bool inv in new[] { true, false })
                    foreach (bool free in new[] { true, false }) M.Add(("split", $"split{(inv ? " turned" : "")}{(free ? " free" : "")} {nm}", split(k, inv, free)));
            if (x.e is null && i != 0 && isset(L[i - 1])) {
                string v = DEF.match(L[i - 1].h)!.g(1) + " = ";
                if (any(x.b!, y => y.line && y.h.StartsWith(v))) {
                    M.Add(("else", "else " + nm, orelse(k, "in")));
                    M.Add(("else", "else first " + nm, orelse(k, "first")));
                }
            }
            if (on(x.e)) {
                if (all(x.e!, isset)) M.Add(("else", "default " + nm, orelse(k, "out")));
                if (all(x.b!, isset)) M.Add(("else", "default other " + nm, orelse(k, "over")));
                M.Add(("else", "arms " + nm, orelse(k, "turn")));
            }
            if (EQ.Is(cond(x))) M.Add(("known", "known " + nm, known(k)));
            if (chosen(s, t, L, i) is var (_, _, _, reads)) {
                M.Add(("choice", "choice " + nm, choice(k, false)));
                if (reads == 1) M.Add(("choice", "choice at the use " + nm, choice(k, true)));
            }
            if (canlogic(s, L, i) is not null) M.Add(("choice", "truth value given " + nm, logic(k)));
            if (canbehind(L, i, up)) {
                M.Add(("behind", "store behind " + nm, behind(k, false)));
                M.Add(("behind", "store of the choice " + nm, behind(k, true)));
            }
            if (canhead(L, i, up)) M.Add(("head", "head " + nm, head(k)));
        }
        if (n > 1) M.Add(("exit", "share returns", shares));
        if (g > 1) M.Add(("guard", "guards everywhere", guards));
        M.Extend(rcways.alternatives(s, t));
        if (Environment.GetEnvironmentVariable("RCALT_loopgoto") != "0") M.Extend(rcloopgoto.alternatives(s));        // a loop entered twice (LgFindLoops 06.8)
        M.Extend(armobjects(s));
        M.Extend(indexes(s));
        M.Extend(objectsteps(s));
        if (Environment.GetEnvironmentVariable("RCALT_later") != "0") foreach (var (n1, f1) in sinks(s)) M.Add(("later", n1, f1));
        if (Environment.GetEnvironmentVariable("RCALT_home") != "0") foreach (var (n1, f1) in homes(s)) M.Add(("home", n1, f1)); if (Environment.GetEnvironmentVariable("RCALT_home") != "0") foreach (var (n1, f1) in sameplaces(s)) M.Add(("same", n1, f1)); foreach (var (n1, f1) in closings(s)) M.Add(("close", n1, f1));
        M.Extend(rcvec.alternatives(s)); M.Extend(rcflt.alternatives(s)); M.Extend(rcint.alternatives(s)); M.Extend(rcmemo.alternatives(s));                                                                  // packed vectors (RC_VECFORMS=0 off)
        foreach (var (n1, f1) in rcuninl.steps(s)) M.Add(("body", n1, f1));                               // the inliner undone from the program's own functions
        foreach (string x in rcloop.places(s)) {
            M.Add(("count", "count " + x.Cut(null, 50), rcloop.counted(x)));
            M.Add(("count", $"count {x.Cut(null, 50)}, address first", rcloop.counted(x, true)));
        }
        (var V, n) = values(s);
        if (n > 1) {
            M.Add(("result", "result", result()));
            if (on(lastvar(s))) M.Add(("result", "result in " + lastvar(s), result(own: true)));
            else if (s.body.Count > 0 && RETN.match(s.body[-1L]) is { } rn && rcread.narrower(s, rn.g(2)) == rn.g(1))         // `return (s4)v1;`, v1 loaded with movsxd for its wide readers: the variable of the text is the small one
                M.Add(("result", $"result in {rn.g(1)} {rn.g(2)}", s => rcread.narrow(rn.g(2))(s) is { } n ? result(own: true)(n) : null));
            foreach (string d in V.Cut(null, 3)) {
                M.Add(("result", "result = " + d, result(d)));
                M.Add(("result", $"result = {d} late", result(d, true)));
            }
        }
        foreach (var (nm, k, v, k1) in flags(s)) {
            M.Add(("flag", nm, flag(k, v, k1)));
            if (n > 1 || any(s.body, x => x.StartsWith("return"))) M.Add(("flag", nm + ", share", both(flag(k, v, k1), shares)));
        }
        foreach (string x in unshared(s)) M.Add(("volatile", "volatile " + x.Cut(null, 50), @volatile(x)));
        foreach (var (nm, k, one) in swaps(s)) M.Add(("swap", nm, exchange(k, one)));
        foreach (string ln in s.body) {
            var m = DEF.match(ln);
            if (m is not null && m.g(1)[0] == 'v')
                foreach (string v in once(NAMES.findall(m.g(2)))) if (v != m[1]) M.Add(("own", $"own {m[1]} {v}", own(m.g(1), v)));
        }
        M.Add(("known", "known all", o => knowns(o) is var r && !ReferenceEquals(r, o) ? r : null));
        M.Extend(testedsteps(s));
        foreach (var (v, k) in splits(s)) M.Add(("apart", $"apart {v} #{k}", apart(v, k)));
        n = ones(s).Count;
        if (n > 1 || n != 0 && any(s.body, x => x.Contains("_Interlocked"))) {
            M.Add(("sign", "sign", unsigned()));
            foreach (long k in range(1 < n && n < 7 ? n : 0)) M.Add(("sign", $"sign {k}", unsigned(k)));
        }
        M.Add(("unshare", "unshare loads", unshare("load")));
        M.Add(("unshare", "unshare all", unshare("all")));
        var seen = new Set<(string, string)>();
        foreach (string ln in s.body)
            if (STORE.match(ln) is M m && TCAST.sub("", m.g(2)) is var v && ISV.Is(v) && !seen.Has((v, m.g(1)))) {
                seen.Add((v, m.g(1)));
                M.Add(("home", $"home {v} {m.g(1).Cut(null, 40)}", home(v, m.g(1))));
                M.Add(("home", $"home {v} {m.g(1).Cut(null, 40)}, unshare", both(home(v, m.g(1)), unshare("load"))));
            }
        return M;
    }
}
