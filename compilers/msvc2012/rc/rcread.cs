using Cost = (long rows, long shape, long skel);
using Low = (long r, Dict<string, string> q, Lst<string>? f, string t);

/// <summary>rcread: the reader built from the stages: bytes -> lifted list (rclow) -> optimizer undone (rcun) -> C++ (rcil2c), then
/// the choices the bytes leave open, each tried on the real compiler, many at a time (rcbatch).
///
/// Every kind of alternative stands for one compiler routine that throws the information away:
///   inline   a value with a name of its own, or the expression written again      GoptOptimizeBlock (value sharing)
///   formal   a parameter that is assigned, or a local that starts with it          BuildArgMap, copy merging in Peeps
///   order    the order of independent statements                                   Schedule (ready list, priorities)
///   scope    the block a frame object is declared in                               ItfRemoveScopes, StackPack
///   decl     the order of frame objects                                            StackPack (element list)
///   float    a 4-byte constant stored as an integer or as a float                  LoFinalLower (both are mov [m], imm)
///   base     an address kept in a variable of its own                              address folding in Lower
/// The lifter's own open points (rclow.axes: exits, return kind, tail calls, arguments of unknown calls, ...) come first.
///
///     rc rcread show ADDR            best text and rows
///     rc rcread rt SAMPLE.. tag=x    -> runs/low/&lt;tag>.jsonl and a summary</summary>
public static partial class rcread {
    public static readonly Rx VAR = re.compile(@"\b[av]\d+\b");
    public static readonly Rx DEF = re.compile(@"^(?:auto )?(v\d+|a\d+) = (.*);$");
    public static readonly Rx MEM = re.compile(@"\*\((?:volatile )?([suf]\d)\*\)(?:\(\(s8\)([av]\d+) \+ (-?\d+)i64\)|\(s8\)([av]\d+))");
    public static readonly Rx CALL = rcmem.CALLS;
    static readonly System.Text.RegularExpressions.Regex ADDRCELL = new(@"\(s8\)&(v\d+)(?=[,)])");
    public static readonly Dict<string, long> SIZE = new([("s1", 1), ("u1", 1), ("s2", 2), ("u2", 2), ("s4", 4), ("u4", 4), ("f4", 4), ("s8", 8), ("u8", 8), ("f8", 8), ("P", 8), ("PR", 8), ("PC", 8), ("long", 4), ("int", 4)]);

    public static readonly Rx TOK = re.compile(@"\s*(->|<<|>>|<=|>=|==|!=|&&|\|\||[-+*/%&|^~!<>?:=.,()\[\]]|[A-Za-z_]\w*(?:<\w+>(?=\())?|\d+\.?\d*(?:[eE][-+]?\d+)?\w*)");
    public static readonly Rx TYPE = re.compile(@"^(?:[suf]\d|P|PC|void|char|short|int|long|unsigned|signed|float|double|const|volatile|struct|__int64|__m128\w?|" +
        @"VC\d+|[UBS]_?\w*\d+\w*)$");
    public static readonly Dict<string, long> PREC = new([("*", 10), ("/", 10), ("%", 10), ("+", 9), ("-", 9), ("<<", 8), (">>", 8), ("<", 7), (">", 7), ("<=", 7), (">=", 7), ("==", 6), ("!=", 6),
        ("&", 5), ("^", 4), ("|", 3), ("&&", 2), ("||", 1)]);

    /// <summary>parts of an expression: [(kind, start, end, parent kind)], kind: bin, cmp, load, call, cast, var, num, addr, un, sel</summary>
    // rcread.py:54
    public static Lst<(string kind, long a, long b, string? up)> nodes(string e) {
        var T = new Lst<(string t, long a, long b)>(); long i = 0;
        while (i < e.Length) {
            var m = TOK.match(e, i);
            if (m is null) {
                if (on(e.Cut(i).Strip())) throw new ValueError(e.Cut(i, i + 20));
                break;
            }
            T.Add((m.g(1), m.start(1), m.end(1)));
            i = m.end();
        }
        var @out = new Lst<(string kind, long a, long b, string? up)>(); long k = 0;

        string peek(long n = 0) => k + n < T.Count ? T[k + n].t : "";

        long add(string kind, long a, long b, params ReadOnlySpan<long> ch) {
            @out.Add((kind, a, b, null));
            foreach (long c in ch) if (@out[c].up is null) @out[c] = (@out[c].kind, @out[c].a, @out[c].b, kind);
            return @out.Count - 1;
        }

        long unary() {
            var (t, a, b) = T[k]; long c;
            if (t is "*" or "&" or "-" or "~" or "!") {
                k++;
                c = unary();
                return add(t == "*" ? "load" : t == "&" ? "addr" : "un", a, @out[c].b, c);
            }
            if (t == "(" && TYPE.Is(peek(1))) {
                long j = k + 1;
                while (j < T.Count && (TYPE.Is(T[j].t) || T[j].t == "*")) j++;
                if (j < T.Count && T[j].t == ")") {
                    k = j + 1;
                    c = unary();
                    return add("cast", a, @out[c].b, c);
                }
            }
            long z;
            if (t == "(") {
                k++;
                c = expr(0);
                assert(peek() == ")", e);
                z = T[k].b;
                k++;
                c = add("par", a, z, c);
            }
            else {
                k++;
                c = add(char.IsDigit(t[0]) ? "num" : "var", a, b);
            }
            while (peek() is "(" or "->" or "." or "[") {
                string q = peek();
                if (q == "(") {
                    k++;
                    Lst<long> ch = [c];
                    while (peek() != ")") {
                        ch.Add(expr(0));
                        if (peek() == ",") k++;
                    }
                    z = T[k].b;
                    k++;
                    c = add("call", a, z, ch.ToArray());
                }
                else if (q == "[") {
                    k++;
                    long d = expr(0);
                    z = T[k].b;
                    k++;
                    c = add("load", a, z, c, d);
                }
                else {
                    z = T[k + 1].b;
                    k += 2;
                    c = add("member", a, z, c);
                }
            }
            return c;
        }

        long expr(long lo) {
            long c = unary();
            while (k < T.Count) {
                string t = T[k].t;
                if (t == "?" && lo <= 0) {
                    k++;
                    long x = expr(0);
                    assert(peek() == ":", e);
                    k++;
                    long y = expr(0);
                    c = add("sel", @out[c].a, @out[y].b, c, x, y);
                    continue;
                }
                if (!PREC.TryGet(t, out long q) || q < lo) break;
                k++;
                long d = expr(q + 1);
                c = add(t is "&&" or "||" ? "logic" : 6 <= q && q <= 7 ? "cmp" : "bin", @out[c].a, @out[d].b, c, d);
            }
            return c;
        }
        expr(0);
        if (k != T.Count) throw new ValueError("rest " + e.Cut(T[k].a).Cut(0, 30));
        return @out;
    }
    /// <summary>`except (ValueError, AssertionError, IndexError)` around nodes()</summary>
    static bool unread(Exception x) => isValue(x) || x is AssertionError || isIndex(x);

    static readonly Rx SPDEF = re.compile(@"^((?:auto )?[av]\d+ = )(.*);$"), SPIF = re.compile(@"^(\} else )?(if \()(.*)(\) \{|\) goto \w+;|\) \{\} else goto \w+;)$"), SPDO = re.compile(@"^(\} while \()(.*)\);$"),
        SPRET = re.compile(@"^(return )(.*);$");
    /// <summary>(first column, expressions of a statement line that are computed before its effect)</summary>
    // rcread.py:152
    public static Lst<(long, string, string)> spans(string ln) {
        var m = SPDEF.match(ln);
        if (m is not null) return [(m.start(2), m.g(2), "def")];
        m = SPIF.match(ln);
        if (m is not null && !on(m[1])) return [(m.start(3), m.g(3), "if")];
        m = SPDO.match(ln);
        if (m is not null) return [(m.start(2), m.g(2), "if")];
        m = SPRET.match(ln);
        if (m is not null) return [(m.start(2), m.g(2), "use")];
        if (!simple(ln)) return [];
        long d = 0;
        for (int i = 0; i < ln.Length; i++) {                 // a store: destination = value
            char c = ln[i];
            d += c is '(' or '[' ? 1 : c is ')' or ']' ? -1 : 0;
            if (c == '=' && d == 0 && ln.At(i - 1) == ' ' && ln.At(i + 1) == ' ') return [(0, ln.Cut(null, i - 1), "dst"), (i + 2, ln.Cut(i + 2, -1), "use")];
        }
        return [(0, ln.Cut(null, -1), "eff")];
    }

    static readonly Rx WCAST = re.compile(@"\((\w+)( \*|\*)?\)"), WLOAD = re.compile(@"\*\((?:volatile )?(\w+)\*\)"), WVAR = re.compile(@"[av]\d+\b");
    /// <summary>size of the value of an expression as far as its first token tells; 0 = not known</summary>
    // rcread.py:179
    public static long width(Src s, string e) {
        e = e.Strip();
        M? m;
        while (e.StartsWith('(')) {
            m = WCAST.match(e);
            if (m is not null && SIZE.Has(m.g(1))) return on(m[2]) ? 8 : SIZE[m.g(1)];
            e = e.Cut(1).Strip();
        }
        m = WLOAD.match(e);
        if (m is not null) return SIZE.Get(m.g(1), 0);
        m = WVAR.match(e);
        if (m is null) return 0;
        string? T = s.type(m.g()).Item1;
        if (!on(T)) T = s.formals().Get(m.g());
        return T is null ? 0 : SIZE.Get(T, 0);
    }

    static readonly Rx PCAST = re.compile(@"\((\w+)\)"), PSMALL = re.compile(@" (?:[-+*&|^]|<<|>>) "), PADDR = re.compile(@"\*\)$");
    /// <summary>places where a value inside a statement could have had a variable of its own: [(line, start, end, kind)];
    /// conv: also conversions that change the size (`cast`) and compares used as values (`cmp`)</summary>
    // rcread.py:194
    public static Lst<(long, long, long, string)> parts_of(Src s, bool conv = false) {
        var @out = new Lst<(long, long, long, string)>();
        foreach (var (i, ln) in enumerate(s.body))
            foreach (var (col, e, how) in spans(ln)) {
                Lst<(string kind, long a, long b, string? up)> L;
                try { L = nodes(e); } catch (Exception x) when (unread(x)) { continue; }
                long top = L.Count - 1;
                foreach (var (n, (kind, a, b, up)) in enumerate(L)) {
                    string k = kind;
                    if (conv && k == "cast") {
                        var m = PCAST.match(e.Cut(a, b));
                        long z = m is null ? 0 : SIZE.Get(m.g(1), 0);
                        if (z == 0 || n == top || up == "cast") continue;
                        string rest = e.Cut(a + m!.end(), b);
                        bool small = z is 1 or 2 && PSMALL.Has(rest);
                        long w = width(s, rest);
                        if ((w == 0 || w == z) && !small) continue;                 // an operation on 1 or 2 bytes is an int in C++: its cast is the value
                    }
                    else if (conv && k == "cmp") {
                        if (how == "if" && up is null or "par" or "un" && (n == top || e.Contains("&&") || e.Contains("||") || up == "un") || n == top) continue;
                    }
                    else if (k is not ("bin" or "load" or "call") || n == top && how is "def" or "dst" or "eff") continue;
                    if (k == "bin" && up == "par" && PADDR.Has(e.Cut(null, a - 1))) {
                        if (!conv) continue;                                        // the address of an access: `base`
                        k = "at";
                    }
                    string t = e.Cut(a, b);
                    if (t.CountOf("(") != t.CountOf(")")) continue;
                    @out.Add((i, col + a, col + b, k));
                }
            }
        return @out;
    }

    /// <summary>a printed function: lines in front of the body, declarations {name: line}, body lines</summary>
    // rcread.py:227
    public partial class Src {
        public Lst<string> head = [], decl = [], body = [], log = [];
        static readonly Rx LOCAL = re.compile(@"^    (?:__declspec\(align\(\d+\)\) )*[^=(]*\b[av]\d+(\[[^\]]*\])?;$"), PARAM = re.compile(@"\s*(.*?)\s*\b(a\d+)$"), NUMBER = re.compile(@"\bv(\d+)\b");

        // rcread.py:229
        public Src(string? text = null) {
            if (text is null) return;
            var L = text.SplitBy("\n");
            long i = next(range(L.Count).Where(k => (L[k].Contains(" rt_fn(") || L[k].Contains("::rt_fn(") || L[k].Contains("::~rt_fn(")) && !L[k].EndsWith(';')));
            head = L.Cut(null, i + 1);
            long j = i + 2;
            while (j < L.Count && LOCAL.Is(L[j]) && !L[j].Strip().StartsWith("return") && L[j].Strip()[0] != '{') {      // (`{ P v18;` opens a block, it is no declaration)
                decl.Add(L[j].Strip());
                j++;
            }
            long e = max(range(L.Count).Where(n => L[n] == "}"));
            body = new(L.Cut(j, e).Select(ln => ln.Strip()).Where(ln => ln != ""));
        }
        // rcread.py:243
        public Src copy() => new() { head = head, decl = decl.Copy(), body = body.Copy(), log = log.Copy() };
        // rcread.py:248
        public string text() {
            var b = new System.Text.StringBuilder();
            foreach (string x in head) b.Append(x).Append('\n');
            b.Append("{\n");
            foreach (string x in decl) b.Append("    ").Append(x).Append('\n');
            foreach (string x in body) b.Append("    ").Append(x).Append('\n');
            return b.Append("}\n").ToString();
        }
        // rcread.py:251
        public (string?, bool) type(string v) {
            var rx = re.compile($@"^(.*?)\s*\b({v})(\[[^\]]*\])?;$");
            foreach (string d in decl) {
                var m = rx.match(d);
                if (m is not null) return (m.g(1).Strip().Replace("register ", "") is var t && t is "PR" or "PCR" ? "P" : t, on(m[3]));     // (`register`: rcname)
            }
            return (null, false);
        }
        // rcread.py:258
        public Dict<string, string> formals() {
            string s = head[-1L];
            var r = new Dict<string, string>();
            foreach (string p in s.Cut(s.Index("rt_fn(") + 6, s.RIndex(")")).SplitBy(",")) {
                var m = PARAM.match(p);
                if (m is not null) r[m.g(2)] = m.g(1) is "PR" or "PCR" ? "P" : m.g(1);
            }
            return r;
        }
        // rcread.py:267
        public string @new() => "v" + str(maxOr((decl + body).SelectMany(x => NUMBER.finditer(x)).Select(m => int64(m.g(1))), 0) + 1);
    }

    static readonly Rx FLOWS = re.compile(@"^(return|goto|break|continue|L\d+:|\}|\{|do\b|for\b|while\b|if\b|switch|case|default)");
    /// <summary>a statement that stays inside its block</summary>
    // rcread.py:272
    public static bool simple(string ln) => ln.EndsWith(';') && !FLOWS.Is(ln);
    // rcread.py:277
    public static bool pure(string e) => !CALL.Has(e) && !e.Contains("volatile");

    static readonly Rx ACCANY = re.compile(@"\*\((?:volatile )?\w+\*\)|\bDAT_"), ACCDST = re.compile(@"^\*\(");
    /// <summary>memory places a statement touches: [(write, base, offset, size)], None in it = unknown place</summary>
    // rcread.py:281
    public static Lst<(bool w, string? v, long o, long n)> access(string ln) {
        var @out = new Lst<(bool, string?, long, long)>();
        var m0 = MEM.match(ln);
        foreach (var m in MEM.finditer(ln))
            @out.Add((m0 is not null && m.start() == 0 && ln.Contains(" = "), on(m[2]) ? m[2] : m[4], on(m[3]) ? int64(m.g(3)) : 0, SIZE.Get(m.g(1), 8)));
        string rest = MEM.sub("", ln);
        string lhs = rest.Contains(" = ") ? rest.SplitBy(" = ")[0] : "";
        bool dst = ACCDST.Is(ln) && m0 is null;
        if (ACCANY.Has(rest) || dst) @out.Add((dst || lhs.Contains("DAT_"), null, 0, 0));
        return @out;
    }
    /// <summary>does a statement write to memory</summary>
    static bool writes(string ln) => any(access(ln), a => a.w);

    /// <summary>would every use of v get the same value if its expression stood there (the compiler's own kill rules)</summary>
    // rcread.py:295
    public static bool steady(Src s, string ln, string v, string e) {
        var fl = new rcalt.Flow(rcalt.parse(s.body));
        var d = range(fl.text.Count).Where(k => fl.text[k] == ln).ToLst();
        return d.Count == 1 && rcalt.lasting(fl, d[0], v, e, rcmem.of(s));
    }

    /// <summary>lines that assign v as a whole</summary>
    static Lst<long> defs(Lst<string> B, string v) => new(range(B.Count).Where(i => DEF.match(B[i]) is M m && m[1] == v));
    static Rx word(string v) => re.compile($@"\b{v}\b");
    /// <summary>`v\b` that is no member of something else</summary>
    static Rx free(string v) => re.compile($@"(?<![\w.&]){v}\b");
    /// <summary>the end of the declaration of v (also of an array)</summary>
    static Rx declared(string v) => re.compile($@"\b{v}(\[[^\]]*\])?;$");

    // ---- alternatives: name -> function(Src) -> Src or None
    // rcread.py:303
    public static Alt inline(string v, bool near = false) => s => {
        var D = defs(s.body, v);
        var (T, arr) = s.type(v);
        if (D.Count != 1 || T is null || arr || !SIZE.Has(T)) return null;
        long i = D[0];
        string e = DEF.match(s.body[i])!.g(2);
        var rx = word(v);
        var U = range(s.body.Count).Where(j => j != i && rx.Has(s.body[j])).ToLst();
        if (!pure(e) || U.Count == 0 || any(U, j => s.body[j].Takes(v)) || min(U) < i) return null;
        if (!near && !steady(s, s.body[i], v, e)) return null;
        var o = s.copy();
        string rep = $"(({T})({e}))";
        long lim = s.body.Count;
        if (near) {
            lim = next(range(i + 1, s.body.Count).Where(j => CALL.Has(s.body[j]) || writes(s.body[j])), s.body.Count);
            if (!any(U, j => j <= lim) || all(U, j => j <= lim)) return null;
        }
        foreach (long j in U) if (j <= lim) o.body[j] = rx.sub(_ => rep, o.body[j]);
        if (!near) {
            o.body.Del(i);
            o.decl = new(o.decl.Where(d => !rx.Has(d)));
        }
        return o;
    };

    static readonly Rx LOADED = re.compile(@"\*\(|\.\w");
    /// <summary>v is filled from the same place again behind every store that may change it: the source read the place itself each
    /// time, GoptOptimizeBlock shared the readings in between</summary>
    // rcread.py:335
    public static Alt inlinesame(string v) => s => {
        var D = defs(s.body, v);
        var (T, arr) = s.type(v);
        var E = new Set<string>(D.Select(i => DEF.match(s.body[i])!.g(2)));
        if (D.Count < 2 || E.Count != 1 || T is null || arr || !SIZE.Has(T)) return null;
        string e = E.Pop();
        var rx = word(v);
        var U = range(s.body.Count).Where(j => !D.Contains(j) && rx.Has(s.body[j])).ToLst();
        if (!pure(e) || rx.Has(e) || !LOADED.Has(e) || U.Count == 0 || any(U, j => s.body[j].Takes(v))) return null;
        var o = s.copy();
        string rep = $"(({T})({e}))";
        foreach (long j in U) o.body[j] = rx.sub(_ => rep, o.body[j]);
        o.body = new(o.body.Where((_, i) => !D.Contains(i)));
        o.decl = new(o.decl.Where(d => !rx.Has(d)));
        return o;
    };

    /// <summary>every value that is only a repeated expression written out (as far as each one allows it)</summary>
    // rcread.py:359
    public static Src? inlined(Src s) {
        var (o, n) = (s, 0L);
        foreach (long _ in range(4)) {
            long k = n;
            foreach (string v in once(o.body.Select(ln => DEF.match(ln)).Where(m => m is not null && m.g(1)[0] == 'v').Select(m => m!.g(1)))) {
                var q = inline(v)(o) ?? inlinesame(v)(o);
                if (q is not null) (o, n) = (q, n + 1);
            }
            if (n == k) break;
        }
        return n != 0 ? o : null;
    }

    static readonly Rx FRONT = re.compile(@"^(\} else|\}|while|L\d+)");
    /// <summary>the expression x, written several times, gets a variable at its first place, up to the next change of it</summary>
    // rcread.py:373
    public static Alt shared(string x) => s => {
        var at = range(s.body.Count).Where(k => s.body[k].Contains(x)).ToLst();
        if (at.Count < 2) return null;
        long i = at[0];
        var (o, v) = (s.copy(), s.@new());
        long n = 0;
        foreach (long j in range(i, s.body.Count)) {
            string ln = s.body[j];
            if (ln.Contains(x)) {
                bool w = ln.StartsWith(x + " = ");
                o.body[j] = w ? x + ln.Cut(x.Length).Replace(x, v) : ln.Replace(x, v);
                n += ln.CountOf(x) - (w ? 1 : 0);
                if (w) break;
            }
            if (j > i && (CALL.Has(ln) || simple(ln) && writes(ln))) break;
        }
        while (i > 0 && FRONT.Is(s.body[i])) i--;
        if (n < 2) return null;
        o.body.Insert(i, $"auto {v} = {x};");
        return o;
    };

    // rcread.py:401
    public static Alt formal(string a) => s => {
        string? T = s.formals().Get(a);
        if (T is null || !any(s.body, ln => ln.StartsWith(a + " = "))) return null;
        var o = s.copy();
        string v = o.@new();
        var rx = word(a);
        o.body = new(o.body.Select(ln => rx.sub(v, ln)));
        o.body.Insert(0L, $"{v} = {a};");
        o.decl.Add($"{T} {v};");
        return o;
    };

    /// <summary>straight stretches of simple statements: [(first, end)]</summary>
    // rcread.py:416
    public static Lst<(long a, long b)> runs(Src s) {
        var @out = new Lst<(long, long)>(); long i = 0;
        while (i < s.body.Count) {
            if (!simple(s.body[i])) { i++; continue; }
            long j = i;
            while (j < s.body.Count && simple(s.body[j])) j++;
            if (j - i > 1) @out.Add((i, j));
            i = j;
        }
        return @out;
    }

    /// <summary>positions of the lines with this text</summary>
    static Lst<long> places(Lst<string> B, string ln) => new(range(B.Count).Where(i => B[i] == ln));

    /// <summary>the n-th line with this text moves by d lines inside its stretch</summary>
    // rcread.py:432
    public static Alt order(string ln, long d, long n) => s => {
        var at = places(s.body, ln);
        if (at.Count <= n) return null;
        long i = at[n];
        var r = next(runs(s).Where(q => q.a <= i && i < q.b).Select(q => ((long a, long b)?)q), null);
        if (r is not { } R || !(R.a <= i + d && i + d < R.b)) return null;
        var o = s.copy();
        long step = d > 0 ? 1 : -1;
        var ctx = rcmem.of(s);
        foreach (long _ in range(abs(d))) {
            if (rcmem.clash(o.body[i], o.body[i + step], ctx)) return null;
            (o.body[i], o.body[i + step]) = (o.body[i + step], o.body[i]);
            i += step;
        }
        return o;
    };

    // rcread.py:454
    /// <summary>a line that opens a block; `{ B16 v15;` (rcil2c.scoped) does too</summary>
    public static bool opens(string ln) => ln.EndsWith('{') || ln.StartsWith("{ ");

    /// <summary>(index of the line that opens the innermost block holding all lines of use) or -1</summary>
    // rcread.py:458
    public static long block(Src s, Set<long> use) {
        var st = new Lst<long>(); Lst<long>? best = null;
        foreach (var (i, ln) in enumerate(s.body)) {
            if (ln.StartsWith('}') && st.Count > 0) st.Pop();
            bool bare = ln.StartsWith('{') && opens(ln); if (bare) st.Add(i);                 // `{ use(v); ..`: inside
            if (use.Has(i)) best = best is null ? st.Copy() : new(zip(best, st).Where(q => q.a == q.b).Select(q => q.a));
            if (opens(ln) && !bare) st.Add(i);
        }
        return on(best) ? best![-1L] : -1;
    }

    /// <summary>(first, last line) of the block line k opens; -1: the whole body</summary>
    // rcread.py:472
    public static (long a, long b) span(Src s, long k) {
        if (k < 0) return (-1, s.body.Count);
        long n = 0;
        foreach (long i in range(k, s.body.Count)) {
            bool q = opens(s.body[i]);
            n += q ? 1 : 0;
            if (i > k && s.body[i].StartsWith('}')) {
                n--;
                if (n == (q ? 1 : 0)) return (k, i);
            }
        }
        return (k, s.body.Count);
    }

    static readonly Rx SETS = re.compile("[=(]");
    /// <summary>declarations of V go into the innermost block that holds their uses. Objects of similar size whose scopes do not
    /// meet share one place in the frame (ColorStackElements): two that have places of their own live side by side</summary>
    // rcread.py:486
    // own: every object in the block that holds its uses, also where two that could share a place have two (the optimizer moves a read behind the end of the block, then both live: probes pq1, pq2); else such two go to a common block
    public static Alt scope(Lst<string> V, bool own = false) => s => {
        var o = s.copy();
        var ins = new Lst<(long k, string d)>();
        var F = frame(s); var use = new Dict<string, Set<long>>(); var at = new Dict<string, long>();
        Set<long> uses(string v) { var rx = word(v); return new(range(s.body.Count).Where(i => rx.Has(s.body[i]))); }
        foreach (string v in F) {
            use[v] = uses(v);
            var dx = declared(v);
            long? j = next(sorted(use[v]).Where(i => dx.Has(s.body[i]) && !SETS.Has(s.body[i])).Select(i => (long?)i), null);
            at[v] = j is long k ? block(s, [k]) : -1;
        }
        foreach (string v in V) {
            if (!use.Has(v)) use[v] = uses(v);
            at[v] = block(s, use[v]);
        }
        if (!own) foreach (long _ in range(8)) {
            bool hit = false;
            foreach (string v in V)
                foreach (string w in F) {
                    if (w == v || !F.Has(v) || F[w].o == F[v].o || use[w].Count == 0 || use[v].Count == 0) continue;
                    var (a, b) = (span(s, at[v]), span(s, at[w]));
                    var (lo, hi) = (min(F[v].n, F[w].n), max(F[v].n, F[w].n));
                    if ((a.b <= b.a || b.b <= a.a) && hi <= 2 * lo) {
                        at[v] = block(s, use[v] | use[w] | new Set<long> { max(a.a, 0), max(b.a, 0) });
                        if (V.Contains(w)) at[w] = at[v];
                        hit = true;
                    }
                }
            if (!hit) break;
        }
        foreach (string v in V) {
            var dx = declared(v);
            string? d = next(o.decl.Where(x => dx.Has(x)).Select(x => (string?)x), null);
            long k = on(d) ? at[v] : -1;
            if (k < 0) continue;
            ins.Add((k, d!));
            o.decl.Remove(d!);
        }
        if (ins.Count == 0) return null;
        foreach (var (k, d) in sorted(ins, x => -x.k)) if (o.body[k].StartsWith("{ ") && re.search(@"(\bv\d+)(\[[^\]]*\])?;$", d) is M w && word(w.g(1)).Has(o.body[k])) o.body[k] = "{ " + d.Strip() + o.body[k].Cut(1, null); else o.body.Insert(k + 1, d);
        return o;
    };

    /// <summary>text of the float with these bits when it looks like a number somebody wrote</summary>
    // rcread.py:530
    public static string? nice(long c) {
        double f = I32(c).F32(0);
        if (double.IsNaN(f) || !(1e-6 < Math.Abs(f) && Math.Abs(f) < 1e8)) return null;
        string t = F("%.6g", f);
        if (bitsF(float64(t)) != (c & 0xffffffff) || t.LStrip("-").Replace(".", "").Strip("0").Length > 6) return null;
        return (t.Contains('.') || t.Contains('e') ? t : t + ".0") + "f";
    }

    public static readonly Rx CST = re.compile(@"^\*\(s4\*\)(.*) = (?:\(s4\))?(-?\d+);$");

    static readonly Rx MEMBER4 = re.compile(@"^(v\d+)((?:\.o)?)\.m(\d+)_[12]_4\.f = (?:\([su]4\))?(-?\d+)u?;$"), FAR = re.compile(@" \+ \d+i64\)?$");
    /// <summary>the object a store of a 4-byte constant goes to, null: no such store</summary>
    static string? stored(string ln) => CST.match(ln) is M m ? FAR.sub("", m.g(1).Strip()) : MEMBER4.match(ln) is M q ? q.g(1) : null;

    /// <summary>a stored constant is a float: LoTurnFloatIntoInt 1014dfb0 stores a float constant through a pointer as a whole number, GrgAvoidFpConstantLoads 1016ad10 does it for an object of the frame.
    /// The bytes are the same, but up to there the optimizer has one value for this 0.0f and every other one of the function.  only: the lines meant</summary>
    // rcread.py:544
    public static Alt floats(bool zero, Set<string>? only = null) => s => {
        var (o, n) = (s.copy(), 0L); o.head = list(s.head);
        foreach (long i in range(o.body.Count)) {
            string ln = o.body[i];
            var m = CST.match(ln);
            if (only is not null && !only.Has(ln)) continue;
            if (m is null) {                                                            // a member of an object: the union has a float at that place as well
                if (MEMBER4.match(ln) is not M q) continue; long c4 = int64(q.g(4)), at = int64(q.g(3)); string? t4 = c4 == 0 && zero ? "0.0f" : c4 != 0 ? nice(c4) : null; if (!on(t4)) continue;
                long u = range(o.head.Count).Where(k => o.head[k].StartsWith($"union U_{q.g(1)} {{")).FirstOrDefault(-1); if (u < 0) continue;
                if (!o.head[u].Contains($" m{at}_5_4;")) { string h = o.head[u]; long e = h.LastIndexOf("};"); if (e < 0) continue; o.head[u] = h.Cut(0, e) + $"struct {{ {(at != 0 ? $"char p[{at}]; " : "")}f4 f; }} m{at}_5_4; " + h.Cut(e); }
                o.body[i] = $"{q.g(1)}{q.g(2)}.m{at}_5_4.f = {t4};"; n++; continue;
            }
            long c = int64(m.g(2));
            string? t = c == 0 && zero ? "0.0f" : c != 0 ? nice(c) : null;
            if (on(t)) {
                o.body[i] = $"*(f4*){m.g(1)} = {t};";
                n++;
            }
        }
        return n != 0 ? o : null;
    };

    static readonly Rx FZERO = re.compile(@"^\*\(f4\*\)(.+) = 0\.0f;$"), FZEROM = re.compile(@"^(v\d+)\.o(\d+) = 0\.0f;$");
    /// <summary>the other way round: a stored 0.0f is a whole number.  Where the function has another 0.0f in a register GrgAvoidFpConstantLoads 1016ad10 leaves the store with it, a whole 0 is stored from an integer register or as a number;
    /// a member that is read as a float is a union then.  only: the lines meant</summary>
    public static Alt wholes(Set<string>? only = null) => s => {
        var (o, n) = (s.copy(), 0L); o.head = list(s.head);
        foreach (long i in range(o.body.Count)) {
            string ln = o.body[i]; if (only is not null && !only.Has(ln)) continue;
            if (FZERO.match(ln) is M m) { o.body[i] = $"*(s4*){m.g(1)} = 0;"; n++; continue; }
            if (FZEROM.match(ln) is not M q) continue; string v = q.g(1), c = q.g(2); long u = range(o.head.Count).Where(k => o.head[k].StartsWith($"struct U_{v} {{")).FirstOrDefault(-1); if (u < 0) continue;
            if (!o.head[u].Contains($" s4 w{c};")) { string h = o.head[u], f = $" f4 o{c};"; if (!h.Contains(f)) continue; o.head[u] = h.Replace(f, $" union {{ f4 o{c}; s4 w{c}; }};"); }
            o.body[i] = $"{v}.w{c} = 0;"; n++;
        }
        return n != 0 ? o : null;
    };

    /// <summary>accesses of v at offsets c &lt;= x &lt; c + n go through a variable that holds v + c, made before the first of them</summary>
    // rcread.py:560
    public static Alt based(string v, long c, long n) => s => {
        var rx = re.compile($@"\(\(s8\){v} \+ (\d+)i64\)");
        bool inside(long x) => c <= x && x < c + n;
        var hit = range(s.body.Count).Where(k => rx.finditer(s.body[k]).Any(m => inside(int64(m.g(1))))).ToLst();
        if (hit.Count < 2) return null;
        var at = range(s.body.Count).Where(k => s.body[k].StartsWith(v + " = ")).ToLst(); bool more = at.Count > (v[0] == 'v' ? 1 : 0);
        long i = hit[0];
        long b = block(s, new(hit));
        if (b >= 0 && b > i) return null;
        long st = 0;
        for (long j = i - 1; j > b; j--) {                    // the definition must reach every use: same block or outside
            if (s.body[j].StartsWith('}')) st++;
            if (opens(s.body[j])) st--;
            if (st < 0) (i, st) = (j, 0);
        }
        while (i > 0 && !(simple(s.body[i - 1]) || opens(s.body[i - 1]))) i--;
        // v is set more than once: not between the new variable and its last reader, and no loop leads from there back to a reader
        if (more && (at.Any(k => i <= k && k <= hit[-1L]) || range(0, i).Any(k => (s.body[k].StartsWith("do ") || s.body[k].StartsWith("while ") || s.body[k].StartsWith("for ")) && opens(s.body[k])))) return null;
        var o = s.copy();
        string w = o.@new();
        string rep(M m) {
            long x = int64(m.g(1));
            return !inside(x) ? m.g() : x > c ? $"((s8){w} + {x - c}i64)" : $"((s8){w})";
        }
        o.body = new(o.body.Select(ln => rx.sub(rep, ln)));
        o.body.Insert(i, $"{w} = (P)((s8){v} + {c}i64);");
        o.decl.Add($"P {w};");
        return o;
    };

    public static readonly Rx STORE = re.compile(@"^(\*?\(.*|DAT_\w+|v\d+\..*) = (?:\([sufP]\w?\))*(v\d+);$");

    /// <summary>behind `M = v` the variable v is read from M again (load reuse of GoptOptimizeBlock the other way round)</summary>
    // rcread.py:600
    public static Alt reload(string ln, long n) {
        var q = STORE.match(ln)!;
        var (M, v) = (q.g(1), q.g(2));
        return s => {
            var at = places(s.body, ln);
            var (T, arr) = s.type(v);
            if (at.Count <= n || T is null || arr) return null;
            var (i, o, rx, hit) = (at[n], s.copy(), word(v), 0L);
            var ctx = rcmem.of(s);
            foreach (long j in range(i + 1, s.body.Count)) {
                string x = s.body[j];
                var d = DEF.match(x);
                if (d is not null && d.g(1) == v) {
                    if (rx.Has(d.g(2))) return null;
                    break;
                }
                if (rx.Has(x)) {
                    o.body[j] = rx.sub(_ => $"(({T}){M})", x);
                    hit++;
                }
                if (CALL.Has(x) && !x.StartsWith('}') || simple(x) && rcmem.clash(x, ln, ctx) && d is null) break;
            }
            if (hit == 0) return null;
            if (i != 0 && DEF.match(o.body[i - 1]) is M p && p.g(1) == v && count(o.body, x => rx.Has(x)) == 2) {
                o.body[i] = $"{M} = {p.g(2)};";
                o.body.Del(i - 1);
                o.decl = new(o.decl.Where(x => !rx.Has(x)));
            }
            return o;
        };
    }

    /// <summary>line that closes the block opened in line i</summary>
    // rcread.py:635
    public static long? closing(Lst<string> B, long i) {
        long d = 0;
        foreach (long j in range(i, B.Count)) {
            if (j > i && B[j].StartsWith('}')) {
                d--;
                if (d == 0) return j;
            }
            if (opens(B[j])) d++;
        }
        return null;
    }

    static readonly Rx WHILE = re.compile(@"^\} while \((.*)\);$"), IFOPEN = re.compile(@"^if \((.*)\) \{$");
    /// <summary>if (C) { .. do { B } while (D); } is a loop whose test LgZtripTest1 copied in front of it</summary>
    // rcread.py:648
    public static Alt pretest(string ln, long n, string how) => s => {
        var at = places(s.body, ln);
        if (at.Count <= n) return null;
        var (B, i) = (s.body, at[n]);
        long? e0 = closing(B, i);
        long? d0 = next(range(i + 1, e0 ?? 0).Where(j => !simple(B[j])).Select(j => (long?)j), null);
        if (e0 is not long e || d0 is not long d || B[d] != "do {" || B[e] != "}") return null;
        long w = closing(B, d) ?? throw new TypeError("list indices must be integers or slices, not NoneType");
        var m = WHILE.match(B[w]);
        if (w != e - 1 || m is null) return null;
        var (pre, loop, o) = (B.Cut(i + 1, d), B.Cut(d + 1, w), s.copy());
        string cond = how == "own" ? m.g(1) : IFOPEN.match(ln)!.g(1);
        Lst<string> head = [$"while ({cond}) {{"], end = ["}"];
        o.body.SetCut(i, e + 1, how == "in" ? head + pre + loop + end : pre + head + loop + end);
        return o;
    };

    /// <summary>{variable: (frame offset, size)} of the objects that live in the frame</summary>
    // rcread.py:673
    public static Dict<string, (long o, long n)> frame(Src s) {
        foreach (string x in s.head)
            if (x.StartsWith("// frame ")) return dict(x.Cut(9).Words().Select(y => y.SplitBy(":")).Select(y => (y[0], (int64(y[1]), int64(y[2])))));
        return new();
    }

    /// <summary>the declaration line that ends with `v;`</summary>
    static string? declaration(Src s, string v) { var rx = re.compile($@"\b{v};$"); return next(s.decl.Where(d => rx.Has(d)).Select(d => (string?)d), null); }

    /// <summary>v is a larger object than its uses show (StackPack sorts by size)</summary>
    // rcread.py:681
    public static Alt grown(string v, long n) => s => {
        string? d = declaration(s, v);
        var fr = frame(s);
        if (d is null || !fr.Has(v) || n <= fr[v].n) return null;
        var o = s.copy();
        o.decl[o.decl.Index(d)] = $"struct {{ {d.Cut(null, -v.Length - 1).Strip()} o; char x[{n - fr[v].n}]; }} {v};";
        var rx = word(v);
        o.body = new(o.body.Select(x => rx.sub(v + ".o", x)));
        return o;
    };

    /// <summary>v is only passed by address: its size is open</summary>
    // rcread.py:695
    public static Alt sized(string v, long n) => s => {
        string? d = declaration(s, v);
        var rx = re.compile($@"(?<!&)\b{v}\b");
        if (d is null || any(s.body, x => rx.Has(x))) return null;
        var o = s.copy();
        long z = mod(n, 8) == 0 ? 8 : mod(n, 4) == 0 ? 4 : 1;
        o.decl[o.decl.Index(d)] = $"struct {{ s{z} q[{fdiv(n, z)}]; }} {v};";
        return o;
    };

    /// <summary>neighbours in the frame are members of one object</summary>
    // rcread.py:708
    public static Alt joined(Lst<string> V) => s => {
        var fr = frame(s);
        var D = V.ToDict(v => v, v => declaration(s, v));
        if (any(D.Values, d => d is null)) return null;
        var L = sorted(V, v => fr[v].o);
        var (o, t, at) = (s.copy(), new Lst<string>(), fr[L[0]].o);
        foreach (var (k, v) in enumerate(L)) {
            if (fr[v].o > at) t.Add($"char x{k}[{fr[v].o - at}];");
            t.Add($"{D[v]!.Cut(null, -v.Length - 1).Strip()} m{v};");
            at = fr[v].o + fr[v].n;
            o.decl.Remove(D[v]!);
        }
        string w = o.@new();
        o.decl.Add($"struct {{ {" ".Join(t)} }} {w};");
        var rx = re.compile($@"\b({"|".Join(L)})\b");
        o.body = new(o.body.Select(x => rx.sub(m => $"{w}.m{m.g(1)}", x)));
        if (at - fr[L[0]].o >= 64) apart(o, w, L.Where(v => fr[v].n < 64 && !D[v]!.Contains("align(")).ToDict(v => v, v => fr[v].o - fr[L[0]].o));
        return o;
    };
    static readonly Rx CONSTMEMBER = re.compile(@"^(v\d+)\.m(v\d+)\.(?:o(\d+)|m(\d+)_\d+_\d+\.f) = (?:\((s1|s2)\))?(-?\d+)(i64)?;$");
    /// <summary>an object of 64 bytes and more is aligned to 16, and there RdrConstantVectorInitToIntrin 1004f200 joins neighbouring constants of one signed type to 16 bytes (rc_passes 68.5).  Members that were objects of their own of less than
    /// 64 bytes (small: name -> place in the new object) had no such alignment and kept their constants apart: here they are written as unsigned ones, which are not joined</summary>
    static void apart(Src o, string w, Dict<string, long> small) {
        for (int i = 0; i < o.body.Count; i++) {
            long z = -1, first = 0; int j = i; string of = "", type = "";
            for (; j < o.body.Count && CONSTMEMBER.match(o.body[j]) is { } m && m.g(1) == w && small.TryGet(m.g(2), out long b); j++) {
                string t = m[7] is not null ? "8" : m[5] is { } c ? c[1..] : "4"; long p = b + long.Parse(m[3] ?? m.g(4));
                if (j == i) { if (p % 16 != 0) break; (z, first, of, type) = (p, p, m.g(2), t); } else if (m.g(2) != of || t != type || p != z) break;
                z += long.Parse(t); if (z == first + 16) { j++; break; }
            }
            if (z < 0 || z != first + 16) continue;
            for (int k = i; k < j; k++) { var q = o.body[k].IndexOf(" = "); string v = CONSTMEMBER.match(o.body[k])!.g(6); o.body[k] = $"*(u{type}*)&{o.body[k][..q]} = {(type == "8" ? $"(u8){v}i64" : $"(u{type}){v}")};"; }
            i = j - 1;
        }
    }

    /// <summary>v is the only member of a class object (a guard, a handle, an iterator): the allocator takes aggregates like floats
    /// before every integer (NColPrioritizeCandidates 10184d70: type class outside 1..4 comes first)</summary>
    // rcread.py:730
    public static Alt wrapped(string v) => s => {
        var dx = re.compile($@"^\w+ {v};$"); var rx = word(v);
        string? d = next(s.decl.Where(x => dx.Is(x.Strip())).Select(x => (string?)x), null);
        var o = s.copy();
        if (d is not null) {
            o.decl[o.decl.Index(d)] = $"struct {{ {d.Words()[0]} o; }} {v};";
            o.body = new(o.body.Select(x => rx.sub(v + ".o", x)));
            return o;
        }
        string front = $"auto {v} = ";
        var at = range(s.body.Count).Where(i => s.body[i].StartsWith(front)).ToLst();
        if (at.Count != 1) return null;
        string e = s.body[at[0]].Cut(front.Length, -1);
        o.body = new(o.body.Select(x => rx.sub(v + ".o", x)));
        o.body[at[0]] = $"struct {{ decltype({e}) o; }} {v}; {v}.o = {e};";
        return o;
    };

    /// <summary>parameter v is a class object with one member (an iterator, a handle): its value is a part of an aggregate, no scalar of its own (NColPrioritizeCandidates 10184d70), and a store through
    /// a pointer that was loaded itself may reach it</summary>
    public static Alt wrappedarg(string v) => s => {
        if (!s.formals().TryGet(v, out var T) || !(SCALAR.Contains(T) || T == "P")) return null;          // its address may be taken: &a.o is the same place
        string h = s.head[-1L]; var px = re.compile($@"\b(\w+) {v}\b"); if (px.search(h) is not { } m) return null;
        var o = s.copy(); var rx = word(v);
        o.head = s.head.Cut(0, -1) + [$"struct W_{v} {{ {m.g(1)} o; }};", px.sub($"W_{v} {v}", h)];
        o.body = new(o.body.Select(x => rx.sub(v + ".o", x)));
        return o;
    };
    /// <summary>a parameter of a class type, handed on by value to an expanded function: worked with through a copy.  The copy takes the parameter's place (MdmPackLocals), the parameter itself is not read any more</summary>
    public static Alt copiedarg(string v) => s => {
        if (!s.formals().TryGet(v, out var T) || !(T.StartsWith("U_") || T.StartsWith("W_")) || any(s.body, x => x.EndsWith($" = {v};"))) return null;
        var o = s.copy(); var rx = word(v); string w = s.@new();
        // a type with a constructor of its own (`U_a1();`, declared only) is copied where it is declared: a plain declaration would call it
        if (any(s.head, x => x.Contains($" {T}(); }}"))) { o.decl.Add($"{T} {w} = {v};"); o.body = new(o.body.Select(x => rx.sub(w, x))); }
        else { o.decl.Add($"{T} {w};"); o.body = [$"{w} = {v};", .. o.body.Select(x => rx.sub(w, x))]; }
        return o;
    };
    /// <summary>two iterators of a class type handed on to an expanded function: the first one's address is taken there (`_Ptr_cat(_First, _Dest)` of the library, a function of references), so it lies in memory in the home place of its
    /// parameter, which has to be read plainly for that (MdmFlagUnsafeForStackPackParams 10072750: an argument of a call does not count); the other one is an aggregate of one member, which the allocator serves
    /// before the integers (NColPrioritizeCandidates 10184d70, class 0 and 1)</summary>
    public static Alt iterators(string v, string w) => s => wrappedarg(w)(s) is { } o ? copiedarg(v)(wrappedarg(v)(o) ?? o) : null;

    static readonly Rx FIELD = re.compile(@"^m(\d+)_(\d+)_(\d+)\.f$"), PLAIN = re.compile(@"^o\d+$");
    /// <summary>(offset, type) of the member f of the own object v</summary>
    // rcread.py:750
    public static (long o, string t)? fieldtype(Src s, string v, string f) {
        var m = FIELD.match(f);
        string? t;
        if (m is not null) {
            var (k, n) = (int64(m.g(2)), int64(m.g(3)));
            t = k == 5 ? $"f{n}" : (k == 2 ? "u" : "s") + n;
            return SIZE.Has(t) ? (int64(m.g(1)), t) : null;
        }
        if (v.Contains('.')) {
            var p = v.SplitBy(".");
            if (p.Count != 2) throw new ValueError("too many values to unpack (expected 2)");
            string d = next(s.decl.Where(x => x.EndsWith($"}} {p[0]};")), "");
            t = re.search($@"\b(\w+) {p[1]};", d)?.g(1);
        }
        else t = s.type(v).Item1;
        string h = "";
        if (on(t)) { var hx = re.compile($@"^(?:struct|union) {re.escape(t!)} \{{"); h = next(s.head.Where(x => hx.Is(x)), ""); }
        var q = re.search($@"\b(\w+) {f};", h);
        return q is not null && SIZE.Has(q.g(1)) && PLAIN.Is(f) ? (int64(f.Cut(1)), q.g(1)) : null;
    }

    /// <summary>the own object v is reached through a pointer: the `this` of its inlined member functions.  The address takes the
    /// pointer's place in GlobalOptimize behind the first round of single-use values, so what was stored through it and read
    /// again is not folded together with the reading statement (rc_passes 32.5)</summary>
    // rcread.py:769
    public static Alt via(string v) {
        var rx = re.compile($@"(?<![\w.&]){re.escape(v)}\.(m\d+_\d+_\d+\.f|o\d+)\b");
        return s => {
            var (o, w) = (s.copy(), s.@new());
            bool ok = true;
            string g(M m) {
                if (fieldtype(s, v, m.g(1)) is not { } t) { ok = false; return m.g(); }
                return $"*({t.t}*)" + (t.o != 0 ? $"((s8){w} + {t.o}i64)" : "(s8)" + w);
            }
            o.body = new(s.body.Select(x => rx.sub(g, x)));
            if (!ok || o.body == s.body) return null;
            var dx = re.compile($@"\b{v.SplitBy(".")[0]};$");
            long k = next(range(s.body.Count).Where(i => dx.Has(s.body[i]) && !s.body[i].Contains(" = ") && !s.body[i].StartsWith("return")), -1);
            o.decl.Add($"P {w};");
            o.body.Insert(k + 1, $"{w} = (P)(s8)&{v};");
            return o;
        };
    }

    /// <summary>the value with text x (n-th place in a line with text ln) gets a variable made in front of the statement</summary>
    // rcread.py:796
    public static Alt name(string ln, long n, string x) => s => {
        var at = places(s.body, ln);
        if (at.Count <= n) return null;
        long i = at[n];
        var o = s.copy();
        string v = o.@new();
        long c = ln.StartsWith(x + " = ") ? x.Length + 3 : 0;          // (the place stored to stays)
        if (!ln.Cut(c).Contains(x)) return null;
        o.body[i] = ln.Cut(null, c) + ln.Cut(c).Replace(x, v);
        o.body.Insert(i, $"auto {v} = {x};");
        return o;
    };

    static readonly Rx CALLSOF = re.compile(@"\b(FUN_\w+)\(");
    /// <summary>the same at every one of these lines: a helper that is expanded at each of them (`f(get(p), ..)` time and again) makes a variable of its own each time (ActualsToFormals 10060930), and the source has written all of them alike</summary>
    public static Alt nameall(Set<string> lines, string x) => s => {
        var o = s.copy(); long n = 0;
        for (long i = o.body.Count - 1; i >= 0; i--) {
            string ln = o.body[i]; if (!lines.Has(ln)) continue; long c = ln.StartsWith(x + " = ") ? x.Length + 3 : 0; if (!ln.Cut(c).Contains(x)) continue;
            string v = o.@new(); o.body[i] = ln.Cut(null, c) + ln.Cut(c).Replace(x, v); o.body.Insert(i, $"auto {v} = {x};"); n++;
        }
        return n > 1 ? o : null;
    };

    public static readonly Lst<string> SCALAR = ["s1", "u1", "s2", "u2", "s4", "u4", "s8", "u8", "f4", "f8", "P"];

    static readonly Rx PLACE = re.compile(@"\*\(|\.\w|DAT_");
    /// <summary>[(v, line of its definition, line of the store, line of the later use, start, end)]: v = [m]; [m] = f(v); .. X(v) ..:
    /// the source made X in front of the change of [m] (`p = &amp;a[n]; ++n; return p`), each reading written out.  The readings
    /// are shared in GoptOptimizeBlock and the only use of X takes its place behind the store, which leaves v in a variable</summary>
    // rcread.py:817
    public static Lst<(string, long, long, long, long, long)> oldvalues(Src s) {
        var @out = new Lst<(string, long, long, long, long, long)>(); var B = s.body; rcmem.Ctx? ctx = null;
        foreach (var (i, ln) in enumerate(B)) {
            var m = DEF.match(ln);
            if (m is null || m.g(1)[0] != 'v' || !pure(m.g(2)) || !PLACE.Has(m.g(2))) continue;
            var (v, e) = (m.g(1), m.g(2));
            var rx = free(v);
            if (defs(B, v).Count != 1 || any(B, x => x.Takes(v))) continue;
            ctx ??= rcmem.of(s);
            var P = rcmem.refs(e, ctx);
            long j = i + 1;
            while (j < B.Count && simple(B[j]) && !CALL.Has(B[j]) && !(rcmem.kills(B[j], e, P, ctx) && rx.Has(B[j]))) j++;
            if (j >= B.Count || !simple(B[j]) || CALL.Has(B[j])) continue;
            long k = j + 1;
            while (k < B.Count && simple(B[k]) && !rx.Has(B[k])) k++;
            if (k >= B.Count || !rx.Has(B[k]) || !(simple(B[k]) || B[k].StartsWith("return ") || B[k].StartsWith("if ("))) continue;
            foreach (var (q, a, b, kind) in parts_of(s)) {
                if (q != k || kind == "call" || !rx.Has(B[k].Cut(a, b)) || !pure(B[k].Cut(a, b))) continue;
                string x = B[k].Cut(a, b);
                var Q = rcmem.refs(x, ctx);
                if (!any(range(j, k), n => rcmem.kills(B[n], x, Q, ctx))) @out.Add((v, i, j, k, a, b));
            }
        }
        return @out;
    }

    // rcread.py:852
    public static Alt ahead((string, long, long, long, long, long) t, bool @out = true) => s => {
        if (!oldvalues(s).Contains(t)) return null;
        var (v, i, j, k, a, b) = t;
        var (o, w) = (s.copy(), s.@new());
        var (e, T) = (DEF.match(s.body[i])!.g(2), s.type(v).Item1);
        var rx = free(v);
        string rep = $"(({T ?? "None"})({e}))";
        string x = s.body[k].Cut(a, b);
        o.body[k] = s.body[k].Cut(null, a) + w + s.body[k].Cut(b);
        if (@out) {
            if (any(range(o.body.Count), n => !(i <= n && n <= j) && rx.Has(o.body[n]))) return null;
            x = rx.sub(_ => rep, x);
            foreach (long n in range(i + 1, j + 1)) o.body[n] = rx.sub(_ => rep, o.body[n]);
            o.decl = new(o.decl.Where(d => !rx.Has(d)));
        }
        o.body.Insert(j, $"auto {w} = {x};");
        if (@out) o.body.Del(i);
        return o;
    };

    public static readonly Rx EXT = re.compile(@"^\((s8|u8|s4|u4)\)(.*)$");
    static readonly Rx SMALLER = re.compile(@"\*\((?:volatile )?([su][124])\*\)|\(([su][124])\)");

    /// <summary>type of the values that all definitions of v extend; None = there is no single one</summary>
    // rcread.py:879
    public static string? narrower(Src s, string v) {
        var (T, arr) = s.type(v);
        if (T is null || !SIZE.Has(T) || arr || any(s.body, x => x.Takes(v))) return null;
        var t = new Set<string>();
        foreach (string ln in s.body) {
            var m = DEF.match(ln);
            if (m is null || m.g(1) != v) continue;
            if (ln.StartsWith("auto ")) return null;
            string e = ln.Cut(ln.Index(" = ") + 3, -1);
            var k = EXT.match(e) is M c ? SMALLER.match(c.g(2)) : null;
            try { if (k is null || nodes(e)[-1L].kind != "cast") return null; } catch (Exception x) when (unread(x)) { return null; }
            t.Add(on(k[1]) ? k.g(1) : k.g(2));
        }
        string? r = t.Count == 1 ? t.First() : null;
        return on(r) && SIZE[r!] < SIZE[T] ? r : null;
    }

    /// <summary>the variable has the type its value had in memory, the extension belongs to its wide readers.  One instruction loads
    /// and extends (Lower: 0x514 of a load), so the bytes do not show which of the two the source had; the readers that take
    /// the narrow value and the copies made for the wide ones differ (GoptSingleUseCopyProp, the hash of the converted value)</summary>
    // rcread.py:904
    public static Alt narrow(string v) => s => {
        string? t = narrower(s, v);
        if (t is null) return null;
        var (o, T) = (s.copy(), s.type(v).Item1);
        var rx = re.compile($@"(\((s1|u1|s2|u2|s4|u4)\))?(?<![\w.&]){v}\b(?![\w.])");
        string g(M m) {
            string? c = m[1];
            if (on(c) && SIZE[m.g(2)] <= SIZE[t]) return SIZE[m.g(2)] == SIZE[t] && m[2] == t ? v : c + v;
            return (c ?? "") + $"(({T}){v})";
        }
        foreach (long i in range(o.body.Count)) {
            string ln = o.body[i];
            var m = DEF.match(ln);
            if (m is not null && m.g(1) == v) {
                string e = EXT.match(ln.Cut(ln.Index(" = ") + 3, -1))!.g(2);
                o.body[i] = $"{v} = {rx.sub(g, e)};";
            }
            else o.body[i] = rx.sub(g, ln);
        }
        var (dx, fx) = (re.compile($@"\b{v};$"), re.compile($@"^.*?(?=\b{v};$)"));
        o.decl = new(o.decl.Select(d => dx.Has(d) ? fx.sub(t + " ", d) : d));
        return o;
    };

    /// <summary>a statement that leaves no code, but every value assigned in front of it in the same block stays in its variable, also when it is read once: what an assertion of the source is in the game's build, `__assume(condition)`.
    /// GoptSingleUseCopyProp 1010c770 refuses all pending definitions of a block at a tuple of kind 0x14 (here 0x58d; 1010caf9, 1010d0a1: let through are only 0x58f and 0x577 with bit 0 of +0x3c).
    /// GoptRemoveAssumes 10155fc0 takes the tuple away at the end of GlobalOptimize 1009c270 (rc_passes 67)</summary>
    /// <summary>head mark for rcobj: a callee-saved register the prologue saves and no instruction uses (rckeep.empty).  The frame and its saves are fixed by dop2_CodegenUpdate 10092120
    /// (MdmCalculateFrameInfo 1006c4c0, MdmInsertEntryExit 100922a0) in front of LateGlobalOptimize 1007bac0 (dop2_CodegenFinish 10091c90), so a value the late pass took out leaves its save behind</summary>
    public const string EMPTYSAVE = "// empty save";
    /// <summary>t with the line mark in front of the function's own signature (once)</summary>
    public static string headmark(string t, string mark) {
        if (t.Contains("\n" + mark + "\n")) return t;
        var m = re.search(@"(?m)^extern ""C"" [^\n]*\brt_fn\([^\n]*\)\n\{", t);
        return m is null ? t : t.Insert((int)m.start(), mark + "\n");
    }
    public const string WALL = "__assume(1);";
    public static readonly bool WALLS = env("RC_WALL", "1") != "0";

    /// <summary>an assertion behind the n-th line with this text</summary>
    public static Alt wall(string ln, long n) => s => {
        var at = places(s.body, ln);
        if (at.Count <= n || at[n] + 1 < s.body.Count && s.body[at[n] + 1] == WALL) return null;
        var o = s.copy();
        o.body.Insert(at[n] + 1, WALL);
        return o;
    };

    /// <summary>straight stretches that assign a variable which is assigned once: their last lines</summary>
    static Lst<long> stretches(Src s) {
        var @out = new Lst<long>(); bool set = false;
        foreach (var (i, ln) in enumerate(s.body)) {
            if (simple(ln)) { set = ln != WALL && (set || DEF.match(ln) is M m && m.g(1)[0] == 'v' && defs(s.body, m.g(1)).Count == 1); if (ln == WALL) set = false; }
            if (set && (i + 1 == s.body.Count || !simple(s.body[i + 1]))) { @out.Add(i); set = false; }
            if (!simple(ln)) set = false;
        }
        return @out;
    }

    /// <summary>an assertion at the end of every straight stretch that assigns a variable</summary>
    public static Alt walls() => s => {
        var E = stretches(s);
        if (E.Count == 0) return null;
        var o = s.copy();
        foreach (long i in E.AsEnumerable().Reverse()) o.body.Insert(i + 1, WALL);
        return o;
    };

    /// <summary>the variable v stays although its value is read once. GoptSingleUseCopyProp moves such a value to its use, but it
    /// collects its candidates once, in front of its first run: a variable with a second reading at that time keeps its place
    /// also when that reading is folded away later. `v = v ? v : v` is such a reading that leaves nothing behind</summary>
    // rcread.py:932
    public static Alt keep(string v) => s => {
        var at = defs(s.body, v);
        if (at.Count != 1) return null;
        var o = s.copy();
        if (WALLS && at[0] + 1 < o.body.Count && o.body[at[0] + 1] == WALL) return null;
        o.body.Insert(at[0] + 1, WALLS ? WALL : $"{v} = {v} ? {v} : {v};");
        return o;
    };

    /// <summary>`name`, and the variable stays</summary>
    // rcread.py:946
    public static Alt keepart(string ln, long n, string x) => s => {
        var o = name(ln, n, x)(s);
        if (o is not null) {
            long i = next(range(o.body.Count).Where(k => o.body[k].StartsWith("auto ") && !s.body.Contains(o.body[k])));
            string v = DEF.match(o.body[i])!.g(1);
            o.body.Insert(i + 1, WALLS ? WALL : $"{v} = {v} ? {v} : {v};");
        }
        return o;
    };

    static readonly Rx MASKED = re.compile(@" & (-\d+(?:i64)?|\d+u(?:i64)?)$"), ORED = re.compile(@"^\)? \| \(?(\d+)(?:u|i64|ui64)?\b");
    /// <summary>`x &amp; K | C` with a negative K that lacks a bit of C: OptPushCstMask 1016fa40 hands the inverse of C down to the constant under the `&amp;` and, when that is a negative number,
    /// sets the bits C covers.  In the bytes K has them not, so the `&amp;` was no operand of the `|` when it ran: its value stood in a variable of its own.  (A positive K would lose the bits of C: not
    /// used, no probe.)  Option pmask: "0" off</summary>
    // hand texts: runs/low/claude/fCh/m1.cpp to m3.cpp (two statements and a bit field are joined as well)
    static string masked(string t) {
        for (int round = 0; round < 8; round++) {
            var s = new Src(t); string? w = null;
            foreach (var (i, a, b, k) in parts_of(s, true)) {
                string ln = s.body[i], x = ln.Cut(a, b);
                if (k != "bin" || MASKED.search(x) is not M m || ORED.search(ln.Cut(b)) is not M o) continue;
                string g = m.g(1); bool wide = g.EndsWith("i64"); var K = System.Numerics.BigInteger.Parse(g.Replace("ui64", "").Replace("i64", "").Replace("u", "")); var C = System.Numerics.BigInteger.Parse(o.g(1));
                if (K.Sign > 0) K -= System.Numerics.BigInteger.One << (wide ? 64 : 32); if (K.Sign >= 0 || K < -(System.Numerics.BigInteger.One << (wide ? 63 : 31)) || (K & C) == C) continue;
                if (keepart(ln, places(s.body, ln).Index(i), x)(s) is { } r) { w = r.text(); break; }
            }
            if (w is null) break; t = w;
        }
        return t;
    }

    static readonly Rx OBJECT = re.compile(@"\b([av]\d+)(\[[^\]]*\])?;$"), OWNED = re.compile(@"(?<![\w.&])(v\d+(?:\.mv\d+)?)\.(?:m\d+_\d+_\d+\.f|o\d+)\b"), OFFSET = re.compile(@"\(\(s8\)([av]\d+) \+ (\d+)i64\)");
    static readonly Rx FLOATVAR = re.compile(@"^    f4 (v\d+);$", re.M), LANE = re.compile(@"^(\s*(?:v\d+(?:\.\w+)*|\*\(f4\*\).+?) = )(_mm_(?!cvtss_f32|cvtsd_f64)\w+)(\(.*\));$", re.M);
    /// <summary>what C++ asks for and the bytes do not show: the first lane of a vector as a float by name; there is no assignment to a volatile vector</summary>
    static string lanes(string t) {
        var F = FLOATVAR.finditer(t).Select(m => m.g(1)).ToHashSet();
        return LANE.sub(m => { string to = m.g(1).Strip(), v = to.Cut(0, -2); return (F.Contains(v) || v.StartsWith("*(f4*)")) && rcmem.close(m.g(3), 0) == m.g(3).Length - 1 ? $"{m.g(1)}_mm_cvtss_f32({m.g(2)}{m.g(3)});" : m.g(); }, t).Replace("volatile __m128", "__m128");
    }
    static readonly Rx SELF = re.compile(@"\(P\)(DAT_[0-9a-f]+) = \(P\)\1, ");
    /// <summary>a place set to itself in a condition: the variable it was loaded into has become the place</summary>
    static string selfset(string t) => SELF.sub("", t);

    /// <summary>[(kind, name, function)]</summary>
    // rcread.py:958
    public static Lst<(string, string, Alt)> alternatives(Src s, long far = 3) {
        var M = rcalt.alternatives(s);
        if (env("RC_rolls") != "0") M += rcroll.alternatives(s);
        if (env("RC_vec") != "0") M += rctriple.alternatives(s);
        var B = s.body;
        var defs = new Dict<string, long>();
        foreach (string ln in B) if (DEF.match(ln) is M m) defs[m.g(1)] = defs.Get(m.g(1), 0) + 1;
        foreach (var (v, n) in defs.Items) {
            if (v.StartsWith('v') && n == 1) {
                M.Add(("inline", "inline " + v, inline(v)));
                M.Add(("inline", "inline near " + v, inline(v, true)));
                if (s.type(v) is ({ } T, false) && SCALAR.Contains(T)) M.Add(("keep", "keep " + v, keep(v)));
            }
            if (v.StartsWith('v') && n > 1) M.Add(("inline", "inline same " + v, inlinesame(v)));
            if (v.StartsWith('v') && n > 1) foreach (var (nam, f) in rcalt.handed(s, v)) M.Add(("own", nam, f));      // the value of an expanded function, copied into v
            if (v.StartsWith('a')) M.Add(("formal", "local for " + v, formal(v)));
            else if (on(narrower(s, v))) M.Add(("width", "narrow " + v, narrow(v)));
        }
        M.Add(("inline", "inline all", inlined));
        if (WALLS) {
            var E = stretches(s);
            if (E.Count > 1) M.Add(("keep", "wall behind every stretch", walls()));
            foreach (long i in E) M.Add(("keep", $"wall behind {B[i].Cut(0, 40)}", wall(B[i], B.Cut(0, i).Count(x => x == B[i]))));
        }
        M.Extend(rctype.alternatives(s));
        foreach (var t in oldvalues(s)) {
            string x = B[t.Item4].Cut(t.Item5, t.Item6).Cut(0, 60);
            M.Add(("ahead", $"ahead {t.Item1} in {x}", ahead(t)));
            M.Add(("ahead", $"ahead of the change of {t.Item1}, {x}", ahead(t, false)));
        }
        foreach (string how in new[] { "m", "f" }) M.Add(("order", "arguments of an expanded function, " + (how == "m" ? "members" : "members and objects"), x => rcargs.values(x, how)));
        M.Extend(rcwhole.alternatives(s));
        M.Extend(rcalt.small(s));
        M.Extend(rcalt.grouped(s));
        M.Extend(rcalt.vectors(s));
        M.Extend(rcalt.globsteps(s));
        M.Extend(rcalt.rowsteps(s)); M.Extend(rcalt.againsteps(s));
        foreach (var (k, n, f) in rcalt.forms(s)) M.Add((k, n, f));      // forms that no step wrote before (rcalt.forms.cs)
        if (CALLS != "0") M.Extend(rccall.alternatives(s));
        M.Extend(rcagg.alternatives(s));
        foreach (string v in defs)
            if (v[0] == 'v' && s.type(v) is var (T, arr) && (T is null || SCALAR.Contains(T) && !arr) && T is not null | !any(B, ln => ln.Takes(v))) M.Add(("object", "object " + v, any(B, ln => ln.Takes(v)) ? rcalt.celled(v) : wrapped(v)));
        if (any(B, ln => ln.Contains("tgu()")) || s.formals().Values.Any(t => t.StartsWith("U_") || t.StartsWith("W_")))
            foreach (var (v, _) in s.formals().Items) {
                M.Add(("object", "class parameter " + v, wrappedarg(v)));
                M.Add(("object", "copy of parameter " + v, copiedarg(v)));
                foreach (var (w, _) in s.formals().Items) if (w != v) M.Add(("object", $"copy of parameter {v}, class parameter {w}", iterators(v, w)));
            }
        var many = new Dict<string, Set<long>>();
        foreach (var (i, a, b, k) in parts_of(s)) if (k != "call") many.SetDefault(B[i].Cut(a, b), () => []).Add(i);
        foreach (var (x, at) in many.Items) if (at.Count > 1) M.Add(("share", "share " + x.Cut(0, 60), shared(x)));
        var obj = s.decl.Select(d => OBJECT.search(d)).Where(m => m is not null).Select(m => m!.g(1)).ToLst();
        var fr = obj.Where(v => any(B, ln => ln.Takes(v))).ToLst();
        if (fr.Count > 0) {
            M.Add(("scope", "scopes " + " ".Join(fr), scope(fr))); M.Add(("scope", "own scopes " + " ".Join(fr), scope(fr, true)));
            var held = objects(s); if (held.Any(v => !fr.Contains(v))) M.Add(("scope", "own scopes of all objects", x => scope(held, true)(x)));
            if (fr.Count > 1) foreach (string v in fr) { M.Add(("scope", "scope " + v, scope([v]))); M.Add(("scope", "own scope " + v, scope([v], true))); }
        }
        foreach (var (name, g) in rcalt.stretches(s)) M.Add(("parts", name, g));
        foreach (var (n, f) in rcalt.valuesteps(s)) M.Add(("value", n, f)); try { foreach (var (n, f) in rcloop.forced(s)) M.Add(("count", n, q => f(q))); } catch (Exception e) when (isValue(e) || e is KeyError or IndexError) { }
        foreach (string v in sorted(new Set<string>(B.SelectMany(ln => OWNED.finditer(ln)).Select(m => m.g(1))))) M.Add(("via", "via " + v, via(v)));
        var F = dict(frame(s).Items.Where(q => fr.Contains(q.k)));
        foreach (var (v, (o0, z)) in F.Items) {
            long up = minOr(F.Values.Select(q => q.o).Where(o => o > o0), 1L << 30) - o0;
            var rx = re.compile($@"(?<!&)\b{v}\b");
            bool plain = !any(B, x => rx.Has(x));
            var N = new Set<long> { fdiv(z + 7, 8) * 8, fdiv(z, 8) * 8 + 8, fdiv(z, 8) * 8 + 16 };
            if (plain) N.Update([1, 4, 12, fdiv(fdiv(z, 2), 8) * 8]);
            foreach (long n in sorted(N))
                if (n != z && 0 < n && n <= up && plain) M.Add(("frame", $"size {v} {n}", sized(v, n)));
                else if (z < n && n <= up) M.Add(("frame", $"grow {v} {n}", grown(v, n)));
        }
        var O = sorted(F, v => F[v].o);
        foreach (var (a, b) in zip(O, O.Cut(1))) M.Add(("frame", $"join {a} {b}", joined([a, b])));
        if (O.Count > 2) M.Add(("frame", "join all", joined(O)));
        var had = new Dict<string, long>();
        foreach (string ln in B) {
            long n = had[ln] = had.Get(ln, -1) + 1;
            if (STORE.Is(ln)) M.Add(("reload", "reload " + ln.Cut(0, 50), reload(ln, n)));
            if (ln.StartsWith("if (") && ln.EndsWith(") {")) foreach (string how in new[] { "in", "out", "own" }) M.Add(("loop", $"loop {how} {ln.Cut(0, 40)}", pretest(ln, n, how)));
        }
        if (B.Where(ln => FZERO.Is(ln) || FZEROM.Is(ln)).Distinct().ToList() is { Count: > 0 } Z) {
            M.Add(("float", "zeros whole", wholes()));
            if (Z.Count > 1) foreach (string ln in Z.Take(40)) M.Add(("float", $"whole {ln.Cut(0, 60)}", wholes(new([ln]))));
        }
        if (any(B, ln => CST.Is(ln) || MEMBER4.Is(ln))) {
            M.Add(("float", "floats", floats(false)));
            M.Add(("float", "floats and zeros", floats(true)));
            var K = B.Where(ln => stored(ln) is not null).Distinct().ToList();                                  // one object after the other, one store after the other
            foreach (var g in K.GroupBy(ln => stored(ln)!)) if (g.Count() > 1 && g.Count() < K.Count) M.Add(("float", $"floats in {g.Key.Cut(0, 50)}", floats(true, new(g))));
            if (K.Count > 1) foreach (string ln in K.Take(40)) M.Add(("float", $"float {ln.Cut(0, 60)}", floats(true, new([ln]))));
        }
        var off = new Dict<string, Dict<long, long>>();
        foreach (string ln in B) foreach (var m in OFFSET.finditer(ln)) { var q = off.SetDefault(m.g(1), () => new()); long x = int64(m.g(2)); q[x] = q.Get(x, 0) + 1; }
        foreach (var (v, U) in off.Items) {
            var K = sorted(U);
            foreach (var (i, c) in enumerate(K))
                foreach (long n in new long[] { 8 * 2, 1 << 20, 64, 24, 32 })
                    if (K.Cut(i).Where(k => k < c + n).Sum(k => U[k]) > 1 && c >= 8) M.Add(("base", $"address {v}+{c} {n}", based(v, c, n)));
        }
        var seen2 = new Set<(long, string)>(); var often = new Dict<string, Lst<long>>();
        foreach (var (i, a, b, k) in parts_of(s, true)) {
            string ln = s.body[i];
            long n = places(s.body, ln).Index(i);
            string x = ln.Cut(a, b);
            if (seen2.Add((i, x))) {
                if (k != "at") { M.Add(("name", $"name {x.Cut(0, 40)} in {ln.Cut(0, 30)}", name(ln, n, x))); often.SetDefault(x, () => []).Add(i); }
                if (k is "bin" or "cast" or "cmp" or "at") M.Add(("keep", $"keep {x.Cut(0, 40)} in {ln.Cut(0, 30)}", keepart(ln, n, x)));
            }
        }
        foreach (var (x, L) in often.Items) {                                          // the same value in several lines: all of them, and those that hand it to the same function
            if (L.Count < 2) continue; M.Add(("name", $"name {x.Cut(0, 60)} everywhere", nameall(new(L.Select(i => s.body[i])), x)));
            foreach (var g in L.GroupBy(i => CALLSOF.search(s.body[i])?.g(1) ?? "")) if (g.Key != "" && g.Count() > 1 && g.Count() < L.Count) M.Add(("name", $"name {x.Cut(0, 60)} at every {g.Key}", nameall(new(g.Select(i => s.body[i])), x)));
        }
        var seen = new Dict<string, long>();
        foreach (var (a, b) in runs(s))
            foreach (long i in range(a, b)) {
                long n = seen.Get(B[i], 0);
                seen[B[i]] = n + 1;
                foreach (long d in range(-far, far + 1))
                    if (d != 0 && a <= i + d && i + d < b && d != -1) M.Add(("order", $"move {d} {B[i].Cut(0, 40)}", order(B[i], d, n)));    // one up = the neighbour one down
            }
        return M;
    }

    // rcread.py:1065
    public static long dist(rccmp.Res r) => r.ok == true && r.rows is long n ? n : 1 << 20;

    public static readonly Rx REG = re.compile(@"\b(r[a-ds]?[a-z0-9]{1,3}|e[a-ds][a-z]|[a-ds][ihxlp]l?|xmm\d+)\b");

    /// <summary>how many elements of b are found in a, each of a once</summary>
    static long common(IEnumerable<string> a, IEnumerable<string> b) {
        var c = new Dict<string, long>(); long hit = 0;
        foreach (string x in a) c[x] = c.Get(x, 0) + 1;
        foreach (string y in b) if (c.Get(y, 0) != 0) { c[y]--; hit++; }
        return hit;
    }

    /// <summary>the width of an operation comes from the types of the source (CgiConvert and the lowering of the operation, chapter 13), not from the register allocator: a register keeps its width when its name is left out (RC_WIDTH=0: it does not)</summary>
    public static readonly bool WIDTH = env("RC_WIDTH", "0") != "0";
    static string wide(string r) => r[0] == 'x' ? "X" : r[0] == 'r' ? r.Length > 2 && char.IsDigit(r[1]) || r.Length == 3 && char.IsDigit(r[1]) ? r[^1] switch { 'd' => "R4", 'w' => "R2", 'b' => "R1", _ => "R8" } : "R8" : r[0] == 'e' ? "R4" : r[^1] is 'l' or 'h' ? "R1" : "R2";
    static string nameless(string ops) => WIDTH ? REG.sub(m => wide(m.g()), ops) : REG.sub("R", ops);

    /// <summary>rows that differ when the names of the registers are left out</summary>
    // rcread.py:1072
    public static long shape(rccmp.Res r) {
        long n = 0;
        foreach (var (tag, g, o) in r.diff) {
            if (tag == "target") { n++; continue; }
            var (a, b) = (g.Select(x => x.mn + " " + nameless(x.ops)).ToLst(), o.Select(x => x.mn + " " + nameless(x.ops)).ToLst());
            n += a.Count == b.Count ? zip(a, b).Count(q => q.a != q.b) : max(a.Count, b.Count) - common(a, b);
        }
        return n;
    }

    public static readonly Rx FRAME = re.compile(@"\[rsp(?: \+ (?:0x[0-9a-f]+|\d+))?\]|\[rbp - (?:0x[0-9a-f]+|\d+)\]");

    /// <summary>an instruction without the names of its registers and its places in the frame</summary>
    public static string shape(rccmp.GI x) => x.mn + " " + nameless(FRAME.sub("[F]", x.ops));

    /// <summary>rows that differ when registers, places in the frame and the order inside a differing run are left out: what the
    /// passes before the register allocator decided</summary>
    // rcread.py:1099
    public static long skeleton(rccmp.Res r) {
        long n = 0;
        string norm(rccmp.GI x) => x.mn + " " + nameless(FRAME.sub("[F]", x.ops));
        foreach (var (tag, g, o) in r.diff) n += tag == "target" ? 1 : max(g.Count, o.Count) - common(g.Select(norm), o.Select(norm));
        return n;
    }

    /// <summary>decisions that differ, not rows: a value that got another register (NColor 10066390 gives it once, every reader shows it again), a run in another order (Schedule 100bf7e0), a place in the frame (dop2_CodegenUpdate 10092120). Other operations are what skeleton
    /// counts. One wrong decision can change forty rows and another one a single row, so the rows say little about how many decisions are left</summary>
    public static long decisions(rccmp.Res r) {
        long n = 0; var cells = new HashSet<(string, string)>(); static string norm(rccmp.GI x) => x.mn + " " + nameless(FRAME.sub("[F]", x.ops));
        foreach (var (tag, g, o) in r.diff) {
            if (tag == "target") continue; var (a, b) = (g.Select(norm).ToList(), o.Select(norm).ToList());
            if (a.Count == b.Count && !a.SequenceEqual(b) && a.Order(StringComparer.Ordinal).SequenceEqual(b.Order(StringComparer.Ordinal))) { n++; continue; }
            if (a.Count != b.Count) continue;
            for (int i = 0; i < a.Count; i++) if (a[i] == b[i]) {
                string x = g[i].ops, y = o[i].ops; var (fx, fy) = (System.Text.RegularExpressions.Regex.Match(x, FRAMED).Value, System.Text.RegularExpressions.Regex.Match(y, FRAMED).Value); if (fx != fy) cells.Add((fx, fy));
                if (g[i].mn is "cmp" or "test" or "push" or "call" or "comiss" or "ucomiss" or "comisd" or "ucomisd" || x.StartsWith("[") || x.Contains("ptr") && x.IndexOf("ptr") < (x.IndexOf(',') is var c && c >= 0 ? c : x.Length)) continue;
                if (x.Split(',')[0] != y.Split(',')[0]) n++;
            }
        }
        return n + cells.Count;
    }
    const string FRAMED = @"\[rsp(?: \+ (?:0x[0-9a-f]+|\d+))?\]|\[rbp - (?:0x[0-9a-f]+|\d+)\]";
    /// <summary>RC_DECIDE=1: the second phase of the search counts decisions, the rows break a tie</summary>
    public static readonly bool DECIDE = env("RC_DECIDE", "0") != "0";
    static long middle(rccmp.Res r) => DECIDE ? decisions(r) : shape(r);

    public static readonly Cost FAIL = (1 << 20, 1 << 20, 1 << 20);
    /// <summary>kinds whose effect may show only together with another one</summary>
    public static readonly Set<string> LATENT = ["inline", "reload", "loop", "scope", "exit", "split", "else", "known", "home", "unshare", "result", "volatile", "swap",
        "head", "own", "count", "keep", "tail", "object", "whole", "apart", "flag", "via", "type", "behind", "dup", "fork", "hole", "built", "thru", "guard", "twice"];

    /// <summary>exchanges called for by the scheduler's order</summary>
    public static bool SCHED = env("RC_SCHED", "0") != "0";
    /// <summary>text -> its comparison with source lines (hot)</summary>
    public static readonly Dict<string, rccmp.Res> LAST = new();

    /// <summary>number of the listing's line in front of the first line of the body</summary>
    static long front(Src s) => max(sum(s.head, x => x.CountOf("\n") + 1), 1) + 1 + s.decl.Count + 1;

    /// <summary>body lines of the statements behind the differing rows</summary>
    // rcread.py:1130
    public static Set<long>? hot(Src s, long va, long size, Lst<string> flags) {
        rccmp.Res r;
        try { r = rccmp.compile_and_compare(s.text(), new(flags), va, size, "rt_fn"); } catch (Exception) { return null; }
        if (r.ok != true) return null;
        long @base = front(s);
        Lst<rccmp.GI> O = r.O ?? [];
        var at = enumerate(O).ToDict(q => q.x.addr, q => q.i);
        LAST[s.text()] = r;
        var @out = new Set<long>();
        long prev = 0;
        foreach (var (_, _, o) in r.diff) {
            var L = o.Select(x => x.line).ToLst();
            if (o.Count > 0) prev = at.Get(o[-1L].addr, prev);
            else L = prev < O.Count ? [O[prev].line] : [];
            foreach (var x in L) if (on(x)) @out.Add(x!.Value - @base);
        }
        return new(@out.Where(x => 0 <= x && x < s.body.Count));
    }

    /// <summary>body lines behind the FIRST decision of NColor (10066390) that differs, when registers are all that differs; the other
    /// rows follow from it.  None: something else differs</summary>
    // rcread.py:1155
    public static (Set<long>, Set<long>)? focus(Src s, long va, long size, Lst<string> flags) {
        var R = rcreg.lines(s.text(), va, size, flags);
        if (R is null) return null;
        long @base = front(s);
        var (one, two) = (inside(R[0]), inside(R[1]));
        return one.Count > 0 ? (one, two) : two.Count > 0 ? (two, new()) : null;
        Set<long> inside(Set<long> r) => new(r.Select(x => x - @base).Where(x => 0 <= x && x < s.body.Count));
    }

    static readonly Rx VNAME = re.compile(@"v\d+$");
    /// <summary>[(name, text)]: the changes that the first differing decision of the register allocator calls for.  The lifetime y that has
    /// the root's register in the game was served first there, here later: as a one-member object (a smart pointer) its value appears
    /// more often in front of NColor and ranks higher</summary>
    // rcread.py:1167
    public static Lst<(string, string)> directed(string t, long va, long size, Lst<string> flags) {
        rcreg.Rep rep; string c;
        try {
            rep = rcreg.study([(0, t, va, size)], new(flags))[0];
            if (!rep.reg || rep.root is null) return [];
            c = rcreg.reason(rep).Item1;
        }
        catch (Exception) { return []; }
        var @out = new Lst<(string, string)>();
        var y = rep.y;
        if (y is not null && c.Contains("order")) {
            string v = (y.sym!.name ?? "").SplitBy("$")[0];
            if (VNAME.Is(v)) {
                Src? o;
                try { o = wrapped(v)(new Src(t)); } catch (Exception) { o = null; }
                if (o is not null) @out.Add(("object " + v, o.text()));
            }
        }
        return @out;
    }

    /// <summary>distance between the lines an alternative changes and the lines behind the differing rows</summary>
    // rcread.py:1193
    public static long reach(Src s, Src o, Set<long>? H) {
        if (!on(H)) return 0;
        var (A, B) = (s.body, o.body);
        Lst<long> T;
        if (A.Count == B.Count) T = new(range(A.Count).Where(i => A[i] != B[i]));
        else {
            long p = 0, q = 0, m = min(A.Count, B.Count);
            while (p < m && A[p] == B[p]) p++;
            while (q < m - p && A[-1 - q] == B[-1 - q]) q++;
            T = [p, max(p, A.Count - 1 - q)];
            if (any(H!, h => p <= h && h <= T[1])) return 0;
        }
        return T.Count == 0 ? 0 : min(H!.SelectMany(h => T.Select(t => abs(h - t))));
    }

    /// <summary>best source found by applying alternatives -> (rows, Src, texts tried)
    ///
    /// A compiler pass that works before the register allocator is judged by what it leaves behind, not by the registers:
    /// while more than `first` rows differ in structure, those are counted first, the rows as they are only afterwards.
    /// texts: end after this number of texts; the clock decides nothing then (runs that are compared with each other).</summary>
    // rcread.py:1215
    public static (long, Src, long) search(Src s, long va, long size, Lst<string> flags, long cap = 200, long rounds = 6, double secs = 12.0, Lst<(long, long, Lst<string>)>? log = null, long width = 3,
        long? first = 3, bool deep = false, long texts = 0, HashSet<string>? past = null) {
        cap *= WIDER; rounds *= WIDER; if (rcoracle.on) (cap, first) = (4000, null);
        double t0 = time(), begun = t0;                        // the clock starts again with every step that brought the text closer: a large function needs many of them one after the other
        var cost = new Dict<string, Cost?>(); var text = new Dict<string, Src>();
        long tried = 0;
        // what a text compiles to, said by its differing rows; the ones that were starting points already
        var sig = new Dictionary<string, string>(); var from = new HashSet<string>();
        static string code(rccmp.Res r) => string.Join("\n", r.diff.Select(d => d.tag + (d.G.Count > 0 ? d.G[0].addr : 0) + ":" + string.Join(";", d.O.Select(x => x.mn + " " + x.ops))));

        double asked = 0;                                      // the questions to the passes are not taken from the time for the texts, up to as much again
        bool over(double share = 1.0) => texts != 0 ? tried > texts * share : time() - t0 - Math.Min(asked, secs) > secs * share || time() - begun > secs * STRETCH;
        void again() { if (STRETCH > 1) (t0, asked) = (time(), 0); }

        // a text nearer than all before it counts only when it still does what the program does (rcrun; rc_passes.md 89.3)
        rcrun.Against? ask = null; long low = 1 << 20, few = 1 << 20;
        Cost kept(string t, rccmp.Res r, Cost c) {
            if (!KEEPS || rcoracle.on || r.obj is null || c.rows >= 1 << 20) return c; if (ask is null) { ask = new(va, size, t); ask.begin(r.obj, r.name!); (low, few) = (c.rows, c.skel); return c; }
            if (c.rows >= low && c.skel >= few) return c; if (c.rows != 0 && !rcbatch.timed("keeps", () => ask.keeps(r.obj, r.name!))) return FAIL; (low, few) = (Math.Min(low, c.rows), Math.Min(few, c.skel)); return c;
        }
        Lst<Cost> judge(IEnumerable<Src> L) {
            var T = new Lst<string>(); var todo = new Lst<(Val, string, long, long)>();
            foreach (var c in L) {
                string t = c.text(); T.Add(t);
                if (!cost.Has(t)) {
                    (cost[t], text[t]) = (null, c);
                    todo.Add((t, t, va, size));
                }
            }
            tried += todo.Count;
            foreach (var (t, r) in rcbatch.timed("run", () => rcbatch.run(todo, flags)).Items) {
                long d = dist(r);
                cost[(string)t] = d < 1 << 20 ? kept((string)t, r, rcbatch.timed("score", () => (Cost)(d, rcoracle.on ? rcoracle.dist((string)t) : middle(r), skeleton(r)))) : FAIL;
                if (NEAR > 0 && d < 1 << 20) sig[(string)t] = code(r);
            }
            return new(T.Select(t => cost[t] ?? FAIL));
        }
        List<rccmp.Res?> bunch(List<Src> L) {                     // texts that hold several changes at once
            var T = L.Select(c => c.text()).ToList(); var todo = new Lst<(Val, string, long, long)>(T.Distinct().Select(t => ((Val)t, t, va, size))); tried += todo.Count; var R = rcbatch.run(todo, flags);
            foreach (var (c, t) in L.Zip(T)) if (!cost.Has(t) && R.Get(t) is { } q) { long d = dist(q); cost[t] = d < 1 << 20 ? kept(t, q, (d, rcoracle.on ? rcoracle.dist(t) : middle(q), skeleton(q))) : FAIL; text[t] = c; }
            return T.Select(t => R.Get(t)).ToList();
        }
        if (GROUP && rounds == 6) rounds = 30;                    // the clock or two rounds without a gain end the search
        (Cost c, Src s) top = (FAIL, s);
        // the texts that were compiled, with their costs
        Lst<(Cost c, string t)> known() => new(cost.Items.Where(q => q.v is { } c && lt(c, FAIL)).Select(q => (q.v!.Value, q.k)));

        var sc0 = judge([s])[0];
        bool late = false;                                        // the usual rounds found nothing more: go on from texts with different machine code
        bool isnear() => late && NEAR > 0 && top.c.rows <= NEAR;
        var done = new Set<(bool, string)>();
        bool[] phases = first is long f0 && lt(sc0, FAIL) && sc0.skel > f0 ? [true, false] : [false];
        top = (sc0, s);
        foreach (bool early in phases) {
            double lim = early ? 0.6 : 1; if (!early && phases.Length > 1) again();
            Cost key(Cost c) => rcoracle.on ? (c.shape + (rcoracle.bridge && c.rows != 0 ? 1 << 15 : 0), c.rows, c.skel) : early ? (c.skel, c.rows, c.shape) : c.rows == 0 ? c : DECIDE ? (c.shape + max(SKELETON, 1) * c.skel, c.rows, c.skel) : SKELETON == 0 ? c : (c.rows + SKELETON * c.skel, c.shape, c.skel);
            Lst<(Cost c, Src s)> beam;
            if (!early && phases.Length > 1) {                // go on from the best of both orders
                var P = sorted(known().Select(q => (q.c, s: text[q.t])), x => (x.c, (long)x.s.log.Count));
                beam = P.Cut(0, 2);
                if (!any(beam, y => y.s.text() == top.s.text())) beam.Add(top);
                top = P[0];
            }
            else beam = [top];
            long stale = 0;
            foreach (long rd in range(rounds)) {
                if (top.c.rows == 0 && !rcoracle.bridge || rcoracle.on && top.c.shape == 0 || over(lim)) break; long G0 = 0;
                var @new = new Dict<string, (Cost r, Src o, Lst<string> nm)>();
                foreach (var (k, (sc, st)) in enumerate(beam)) {
                    string stt = st.text();
                    if (done.Has((early, stt)) || over(lim)) continue;
                    done.Add((early, stt)); if (sig.TryGetValue(stt, out var g0)) from.Add(g0);
                    var F = FOCUS != "0" && !early ? rcbatch.timed("focus", () => focus(st, va, size, flags)) : null;
                    var H = F is { } f1 ? f1.Item1 | f1.Item2 : rcbatch.timed("hot", () => hot(st, va, size, flags));
                    var C = new Lst<(long d, string kind, string name, Alt f, Src o)>();
                    var r9 = LAST.Pop(stt, null!);
                    Lst<(string, string, Alt)> X = [];
                    if (r9 is not null && SCHED && !early) X = rcsched.alternatives(st, r9);
                    double q0 = time(); if (r9 is not null && k == 0) foreach (var (nq, tq) in rcbatch.timed("objects", () => rcobjs.texts(stt, flags, r9))) X.Add(("object", "objects " + nq, _ => new Src(tq)));      // the allocator asked backwards
                    if (r9 is not null && k == 0 && !early) foreach (var (nq, tq) in rcbatch.timed("scheduler", () => rcback.steps(stt, flags, va, r9))) X.Add(("order", nq, _ => new Src(tq)));      // the scheduler asked backwards
                    if (r9 is not null && k == 0 && (rd == 0 || stale > 0)) X.AddRange(rcbatch.timed("inliner", () => rcinl2.steps(stt, flags, r9)));      // the inliner asked backwards
                    if (r9 is not null && k == 0) X.AddRange(rcbatch.timed("flow", () => rcflow2.steps(stt, flags, r9)));      // block order, shared ends and jump-free choices asked backwards
                    if (r9 is not null && k == 0) X.AddRange(rcbatch.timed("address", () => rcflow2.addresses(stt, flags, r9)));      // the address of a member kept in a variable or not, asked backwards
                    if (r9 is not null && k == 0) X.AddRange(rcbatch.timed("copies", () => rccopy2.steps(stt, flags, r9)));      // copies and repeated expressions asked backwards
                    asked += time() - q0;
                    foreach (var (kind, nam, f) in X + rcbatch.timed("alternatives", () => alternatives(st)) + (rcvars.ON ? rcvars.alternatives(st) : []) + (rcname.STEPS ? rcname.alternatives(st, alternatives(st) + rcvars.alternatives(st)) : []) + (!early && (top.c.rows <= MUT || rcoracle.on) ? rcmut.alternatives(st) : [])) {
                        if (early && kind == "order") continue;
                        var o = rcbatch.timed("apply", () => f(st));
                        if (o is not null && (!cost.Has(o.text()) || !early && phases.Length > 1))
                            C.Add((F is { } f2 ? min(reach(st, o, f2.Item1), 1 + reach(st, o, H)) : reach(st, o, H), kind, nam, f, o));
                    }
                    // another start with the same machine code and the same steps: its way is known already
                    if (past is not null && rd == 0 && k == 0 && early == phases[0] && !past.Add((r9 is null ? stt : code(r9)) + "|" + string.Join(";", C.Select(c => c.name).Order(StringComparer.Ordinal)))) return (top.c.rows, top.s, tried);
                    long m = k == 0 && !(rd > 0 && isnear()) ? cap : fdiv(cap, isnear() ? 4 : 3); var full = C; G0 = Math.Max(G0, C.Count);
                    Lst<(long d, string kind, string name, Alt f, Src o)>? first1 = null;
                    if (ALL && k == 0 && r9 is not null) {    // every change in a text with others, then those that helped, those without a stretch of their own, and half the usual number alone
                        var wide = new List<int>(); var S9 = suspects(st, r9, full.Select(c => (c.name, c.f, c.o)).ToList(), bunch, () => over(lim), wide);
                        first1 = S9.Concat(wide.Take((int)fdiv(cap, 3))).Select(i => full[i]).ToLst(); var had = first1.Select(c => c.o).ToHashSet();
                        C = full.Where(c => !had.Contains(c.o)).ToLst(); m = Math.Max(fdiv(cap, 2) - first1.Count, fdiv(cap, 6));
                    }
                    if (C.Count > m) {                        // near ones first, every kind keeps its share
                        var by = new Dict<string, Lst<(long d, string kind, string name, Alt f, Src o)>>();
                        foreach (var c in sorted(C, c => min(c.d, 9))) by.SetDefault(c.kind, () => []).Add(c);
                        C = [];
                        while (C.Count < m && any(by.Values, q => q.Count > 0)) foreach (var q in by.Values) if (q.Count > 0) C.Add(q.Pop(0));
                    }
                    if (first1 is not null) C = first1 + C;
                    else if (GROUP && k == 0 && r9 is not null && full.Count > C.Count) {      // the others, many in one text (rcread.group.cs)
                        var had = C.Select(c => c.o).ToHashSet(); var rest = full.Where(c => !had.Contains(c.o)).ToList();
                        foreach (int i in suspects(st, r9, rest.Select(c => (c.name, c.f, c.o)).ToList(), bunch, () => over(lim), [])) C.Add(rest[i]);
                    }
                    if (C.Count == 0) continue;
                    var sk = key(sc);
                    var near = F is not null ? C.Where(c => c.d <= 1).ToLst() : C;
                    var R = judge(near.Select(c => c.o)).Select(key).ToLst();
                    if (near.Count < C.Count) {               // what the root decision calls for comes first, on its own
                        if (any(R, r => r.rows == 0)) C = near;
                        else {
                            var far = C.Where(c => c.d > 1).ToLst();
                            (C, R) = (near + far, R + judge(far.Select(c => c.o)).Select(key).ToLst());
                        }
                    }
                    foreach (var (c, r) in zip(C, R)) if (r.rows < 1 << 20) @new[c.o.text()] = (r, c.o, st.log + [c.name]);
                    var G = sorted(range(C.Count).Where(i => le(R[i], sk)), i => R[i]);
                    var J = new Lst<(Src o, Lst<string> nm)>();

                    void chain(Lst<long> I) {
                        var (cur, nm, n) = (st, st.log.Copy(), 0L);
                        foreach (long i in I) {
                            var o = C[i].f(cur);
                            if (o is not null) {
                                (cur, nm, n) = (o, nm + [C[i].name], n + 1);
                                if (n > 1) J.Add((cur, nm.Copy()));
                            }
                        }
                    }
                    var up = G.Where(i => lt(R[i], sk)).ToLst().Cut(0, GROUP ? 30 : 14);
                    var flat = G.Where(i => R[i] == sk && LATENT.Has(C[i].kind)).ToLst().Cut(0, 14);
                    chain(up);
                    chain(flat);
                    if (up.Count > 0) chain(up.Cut(0, 4) + flat);
                    var E = sorted(range(C.Count).Where(i => R[i].rows <= sk.rows + 2 && (lt(R[i], sk) || C[i].kind != "order")), i => (R[i], C[i].d)).Cut(0, k == 0 ? 10 : 5);
                    foreach (long x in range(E.Count))
                        foreach (long y in range(x)) {
                            var (a, b) = (C[E[y]], C[E[x]]);
                            var o = a.f(st);
                            if (o is not null) o = b.f(o);
                            if (o is not null) J.Add((o, st.log + [a.name, b.name]));
                        }
                    if (J.Count > 0)
                        foreach (var ((o, nm), r) in zip(J, judge(J.Select(x => x.o))))
                            if (lt(r, FAIL) && !@new.Has(o.text())) @new[o.text()] = (key(r), o, nm);
                }
                var L = sorted(@new.Values, x => (x.r, (long)x.o.decl.Count, (long)x.nm.Count));
                foreach (var (_, o, nm) in NEAR > 0 ? L : L.Cut(0, 40)) {
                    o.log = nm;
                    text[o.text()] = o;
                }
                if (L.Count == 0) break;
                Cost was(Src o) => cost[o.text()]!.Value;
                var old = key(top.c);
                if (SAY) print($"round {rd} {(early ? "structure" : "rows")}: {tried} texts, {time() - t0:0.0} s, {rcbatch.runs} runs ({string.Join(", ", rcbatch.spent.Select(q => $"{q.Key} {q.Value:0.0}"))}), best {L[0].r} before {old}, {G0} changes known, {string.Join("; ", L[0].nm.Skip((int)top.s.log.Count).Take(12)).Cut(0, 300)}");
                if (lt(L[0].r, old)) {
                    top = (was(L[0].o), L[0].o);
                    log?.Add((rd, top.c.rows, top.s.log.Copy())); again();
                }
                stale = lt(key(top.c), old) ? 0 : stale + 1;
                var zero = L.Cut(0, 40).Where(q => was(q.o).rows == 0).Select(q => q.o).ToLst();
                if (zero.Count > 0) {
                    top = (was(zero[0]), zero[0]);
                    break;
                }
                beam = L.Where(q => q.r.rows <= key(top.c).rows + 2 && !done.Has((early, q.o.text()))).Select(q => (was(q.o), q.o)).ToLst().Cut(0, width);
                bool dry = stale > (isnear() ? 12 : 1) || beam.Count == 0;
                if (dry && !late && !early && NEAR > 0 && top.c.rows <= NEAR) { late = true; stale = 0; dry = false; }
                if (dry) break;
                if (isnear()) {                               // one text for every machine code that was no starting point yet, from all that were compiled
                    var got = new HashSet<string>(from); var N = new Lst<(Cost, Src)>();
                    foreach (var q in sorted(known().Where(q => q.c.rows <= key(top.c).rows + 2 && text[q.t].log is not null), q => (key(q.c), (long)text[q.t].decl.Count, (long)text[q.t].log.Count)))
                        if (N.Count < 6 && !done.Has((early, q.t)) && got.Add(sig.GetValueOrDefault(q.t, q.t))) N.Add((q.c, text[q.t]));
                    if (N.Count > 0) beam = N;
                }
                if (beam.Count == 0) break;
            }
            if (top.c.rows == 0 && !rcoracle.bridge) break;
        }
        var A = known().Select(q => (q.c, n: (long)text[q.t].log.Count, q.t)).ToLst();
        if (A.Count > 0) {
            var (c, _, t) = min(A);
            if (c.rows < top.c.rows && !rcoracle.on) top = (c, text[t]);
        }

        // time is left and no single step helps: steps that only exist behind another one, then pairs near the rows
        (Cost, Src)? second() {
            var (b0, st) = top;
            var H = hot(st, va, size, flags);
            var C = new Lst<(long d, long r, string kind, string name, Alt f, Src o)>();
            foreach (var (kind, nam, f) in alternatives(st)) {
                var o = f(st);
                if (o is not null) C.Add((min(reach(st, o, H), 9), (cost.Get(o.text(), null) ?? FAIL).rows, kind, nam, f, o));
            }
            C = sorted(C, c => (c.d, c.r));
            var names = new Set<(string, string)>(C.Select(c => (c.kind, c.name)));

            IEnumerable<Lst<(Src o, Lst<string> nm)>> batches() {
                Lst<(Src, Lst<string>)> J = [];
                foreach (var c in C) {
                    if (c.kind == "order" || over()) continue;
                    foreach (var (k2, n2, g) in alternatives(c.o))
                        if (!names.Has((k2, n2)) && k2 != "order") {
                            var q = g(c.o);
                            if (q is not null && !cost.Has(q.text())) J.Add((q, st.log + [c.name, n2]));
                        }
                    if (J.Count >= 90) {
                        yield return J;
                        J = [];
                    }
                }
                yield return J;
                J = [];
                var N = C.Where(c => c.d <= 1).ToLst().Cut(0, 60);
                foreach (long x in range(N.Count)) {
                    foreach (long y in range(x)) {
                        if (N[y].kind == "order" && N[x].kind == "order") continue;
                        var o = N[x].f(N[y].o);
                        if (o is not null && !cost.Has(o.text())) J.Add((o, st.log + [N[y].name, N[x].name]));
                        if (J.Count >= 90) {
                            yield return J;
                            J = [];
                        }
                    }
                }
                yield return J;
            }
            foreach (var J in batches()) {
                if (over()) break;
                var R = J.Count > 0 ? judge(J.Select(x => x.o)) : [];
                foreach (var (o, nm) in J) o.log = nm;
                var w = range(J.Count).Where(i => lt(R[i], b0)).ToLst();
                if (w.Count > 0) {
                    long i = min(w, q => R[q]);
                    return (R[i], J[i].o);
                }
            }
            return null;
        }
        while (deep && top.c.rows != 0 && !over(1 - 1 / secs)) {
            if (second() is not { } w) break;
            top = w;
            if (top.c.rows != 0 && !over(1 - 1 / secs)) {
                var (r, o, n) = search(top.s, va, size, flags, cap, rounds, secs - (time() - t0), null, width, null, false, texts != 0 ? max(texts - tried, 1) : 0);
                tried += n;
                if (r < top.c.rows) top = ((r, top.c.shape, top.c.skel), o);
            }
        }
        return (top.c.rows, top.s, tried);
    }

    /// <summary>[(first, last line)] of the statements that stand directly in the block line k opens (-1: the whole body)</summary>
    // rcread.py:1424
    public static Lst<(long a, long b)> statements(Src s, long k) {
        var (a, b) = span(s, k);
        var @out = new Lst<(long, long)>(); var (d, st) = (0L, a + 1);
        foreach (long i in range(a + 1, b)) {
            string ln = s.body[i];
            d += (opens(ln) ? 1 : 0) - (ln.StartsWith('}') ? 1 : 0);
            if (d == 0) {
                @out.Add((st, i));
                st = i + 1;
            }
        }
        return @out;
    }

    /// <summary>a call in front of a return becomes a jump only when no own object whose address went away is still in scope (the callee
    /// could use it).  The bytes hold such a jump: the scope of these objects was over, they get a block of their own</summary>
    // rcread.py:1437
    /// <param name="held">what is loaded from such an object as the last thing and then read behind a call or an interlocked operation out of its register: those statements lie in the scope as well, up to the return (a
    /// destructor at the end of it).  Behind the end of the scope no call and no `lock` writes the cell (ComputeReachesAndAliases 101ca080), and the compiler reads the value from the cell again.  Which routine puts the cell in
    /// the place of the register: not verified in the code.  Option ends1: "0" off</param>
    public static Src ended(Src s, bool inner = true, bool held = false) {
        var V = s.decl.Select(d => OBJECT.search(d)).Where(m => m is not null).Select(m => m!.g(1)).Where(v => { var rx = re.compile($@"&{v}\b"); return any(s.body, ln => rx.Has(ln)); }).ToLst();
        var W = V.Select(v => re.compile($@"(?<![\w.]){v}\b")).ToLst();
        var U = new Set<long>(range(s.body.Count).Where(i => any(W, rx => rx.Has(s.body[i]))));
        if (U.Count == 0) return s;
        long k = block(s, U);
        var S = statements(s, k);
        long? place(long u) => next(enumerate(S).Where(q => q.x.a <= u && u <= q.x.b).Select(q => (long?)q.i), null);
        if (held) for (long g = 0; g < 4 && place(max(U)) is long at; g++) {
            var m = PUTIN.match(s.body[S[at].a]); if (S[at].a != S[at].b || m is null || !V.Contains(m.g(2))) break;
            var rx = re.compile($@"(?<![\w.]){m.g(1)}\b"); var R = range(S.Count).Where(q => q > at && range(S[q].a, S[q].b + 1).Any(i => rx.Has(s.body[i]))).ToLst();
            if (R.Count == 0 || range(S[R[-1L]].a, S[R[-1L]].b + 1).Any(i => s.body[i].StartsWith("return ")) || !range(S[at].b, S[R[-1L]].b).Any(i => s.body[i].Contains("_Interlocked") || CALLED.Has(s.body[i]))) break;
            U.Add(S[R[-1L]].a);
        }
        if (place(min(U)) is not long lo || place(max(U)) is not long hi || lo == 0 && hi == S.Count - 1 && (k < 0 || !inner)) return s;
        var o = s.copy();
        var DX = V.Select(declared).ToLst();
        var D = s.decl.Where(d => any(DX, rx => rx.Has(d))).ToLst();
        o.decl = new(s.decl.Where(d => !D.Contains(d)));
        if (lo == 0 && hi == S.Count - 1) {                   // an inner block all of whose statements belong to them: they live in it
            o.body.SetCut(k + 1, k + 1, D);
            return o;
        }
        o.body.SetCut(S[lo].a, S[hi].b + 1, new Lst<string> { "{" } + D + s.body.Cut(S[lo].a, S[hi].b + 1) + ["}"]);
        return o;
    }

    static readonly Rx PUTIN = re.compile(@"^(v\d+) = (?:\(\w+\))*\(?(v\d+)\)?;$"), CALLED = re.compile(@"FUN_|->v\(|\)\(");
    public static string AXIS = "1";
    /// <summary>"0": without the forms of rccall</summary>
    public static string CALLS = env("RC_CALLS", "1");
    /// <summary>"1": neighbouring member copies are one struct copy (axis)</summary>
    public static string WHOLE = "0";
    /// <summary>"0": no change is taken from the allocator's first other decision</summary>
    public static string ROOTS = env("RC_REG", "1");
    /// <summary>named pointers for accesses that keep their place</summary>
    public static string LOCKS = env("RC_LOCK", "1");
    /// <summary>weight of a row that differs in more than registers, order and frame places, in the second phase of the search (RC_SKEL)</summary>
    public static readonly long SKELETON = int64(env("RC_SKEL", "0"));
    /// <summary>up to this many differing rows the search goes on, when its usual rounds find nothing more, from texts with different machine code (RC_NEAR, 0: off)</summary>
    public static readonly long NEAR = int64(env("RC_NEAR", "0"));
    /// <summary>up to this many differing rows every single type of a text is exchanged as well (rcmut.cs; RC_MUT=0: off)</summary>
    public static readonly long MUT = int64(env("RC_MUT", "8"));
    /// <summary>how many times the usual number of texts per round and of rounds</summary>
    public static readonly long WIDER = int64(env("RC_WIDER", "5"));
    /// <summary>a search may take so many times its seconds as long as it goes on finding closer texts (1: the seconds are the whole time)</summary>
    public static readonly double STRETCH = number(env("RC_STRETCH", "10"));
    /// <summary>"1": the search looks at the lines of that decision first (no gain measured)</summary>
    public static string FOCUS = env("RC_FOCUS", "0");

    static readonly Rx ARG = re.compile(@"a\d+$"), RESULT = re.compile(@"^(?:extern ""C"" )?([us]\d) rt_fn\("), TAKEN = re.compile(@"&v\d+\b");
    /// <summary>the text for the choices q (A: all axes, L0: the lifter's object without any), its struct copies put together</summary>
    // rcread.py:1469
    static readonly string WAITS = env("RC_WAITS") ?? "1";
    /// <summary>`if (x0_FUN_ed00() == 0) { body } else { handler }` -> `__try { body } __except (1) { handler }`: the way to the body behind `__except` that the lifter took on a marker (rcfn sehbr, the
    /// scope table of __C_specific_handler).  Only the constant filter 1 so far; a filter piece keeps the marker.  The locals written in the body get their address-taken mark from the compiler itself
    /// (ProcessEhAliasing 1018acd0, 05.4.6).  Probe runs/low/claude/leafold/sj.cpp sj1</summary>
    /// <summary>the filter of each `__except` of the scope table: 1, or the expression its filter piece returns.  The piece is read as a function of its own: its first
    /// argument is the EXCEPTION_POINTERS of the exception (_exception_info(), GetExceptionInformation), its second the frame of the function.  Only a piece whose text is one
    /// `return` of an expression over the first argument is written; another gets null (its handler is not written).  Probe runs/low/claude/leafold/sk.cpp sk1, sk2</summary>
    static (Dict<long, string?> F, Lst<string> decl) sehfilters(rcfn.Fn fn, Obj O) {
        var FL = new Dict<long, string?>(); var D = new Lst<string>();
        foreach (var (si, sc) in enumerate(fn.scopes)) {
            if (sc.target == 0) continue;
            if (sc.filter == 1) { FL[si] = "1"; continue; }
            FL[si] = null;
            string ft; var sv = rclow.VOLC.Value; var (m0, f0) = (SEHMADE, SEHFAIL);
            try { ft = start(F("0x%x", sc.filter), O); } catch (Exception) { continue; } finally { rclow.VOLC.Value = sv; (SEHMADE, SEHFAIL) = (m0, f0); }
            var lines = ft.Split('\n').Select(l => l.Trim()).ToList();
            int h = lines.FindIndex(l => re.match(@"^extern ""C"" \w+ rt_fn\(", l) is not null); if (h < 0) continue;
            var pm = re.match(@"^extern ""C"" \w+ rt_fn\(\w+ (a0)\b", lines[h]);
            var body = lines.Skip(h + 1).Where(l => l is not ("{" or "}" or "")).ToList();
            if (body.Count != 1 || re.match(@"^return (.+);$", body[0]) is not { } rm) continue;
            string e = rm.g(1);
            if (re.search(@"\b(a[1-9]|v\d+)\b", e) is not null) continue;
            if (pm is not null) e = re.compile(@"\ba0\b").sub("((P)_exception_info())", e);
            FL[si] = e;
            foreach (var l in lines.Take(h)) if (l.StartsWith("extern \"C\"") && !D.Contains(l)) D.Add(l);
        }
        return (FL, D);
    }
    /// <summary>`if (x0_FUN_ed1N() == 0) { body } else { handler }` -> `__try { body } __except (f) { handler }`, f the filter of scope N: the way to the body behind `__except` that
    /// the lifter took on a marker (rcfn sehbr, the scope table of __C_specific_handler).  A body or handler that leaves the function stands without else.  The locals written in
    /// the body get their address-taken mark from the compiler itself (ProcessEhAliasing 1018acd0, 05.4.6).  Probes runs/low/claude/leafold/sj.cpp, sk.cpp</summary>
    static string sehtry(string t, (Dict<long, string?> F, Lst<string> decl) fl) {
        var L = t.Split('\n').ToList(); bool info = false;
        // a callee of a filter piece the function declares otherwise: the filter calls it through a cast to the piece's own prototype (review 24, sz4)
        foreach (var dl in fl.decl.ToList())
            if (re.match(@"^extern ""C"" (.+?) (\w+)\((.*)\);$", dl) is { } dm && L.Any(l => l.StartsWith("extern") && l != dl && re.search($@"\b{dm.g(2)}\(", l) is not null)) {
                fl.decl.Remove(dl);
                foreach (var key in fl.F.Keys.ToList()) if (fl.F[key] is string fs) fl.F[key] = re.compile($@"\b{dm.g(2)}\(").sub($"(({dm.g(1)}(*)({dm.g(3)})){dm.g(2)})(", fs);
            }
        static int dd(string l) { string y = l.Trim(); return y.Count(c => c == '{') - y.Count(c => c == '}'); }
        static bool leaves(string l) { string y = l.Trim(); return y.StartsWith("return") || y.StartsWith("goto "); }
        for (int i = 0; i < L.Count; i++) {
            var hm = re.match(@"^if \(((?:x\d+_)?FUN_ed1([0-9a-f])\(\)) (==|!=) 0\) \{$", L[i].Trim());
            if (hm is null) continue;
            string marker = hm.g(1);
            bool eq = hm.g(3) == "==";
            if (!fl.F.TryGet(Convert.ToInt64(hm.g(2), 16), out string? f) || f is null) { L[i] = L[i].Replace(marker, "0"); SEHFAIL = true; continue; }
            int d = 1, mid = -1, end = -1;
            for (int q = i + 1; q < L.Count; q++) { string y = L[q].Trim(); if (y == "} else {" && d == 1) { mid = q; continue; } d += dd(L[q]); if (d == 0) { end = q; break; } }
            if (end < 0) { L[i] = L[i].Replace(marker, "0"); SEHFAIL = true; continue; }
            string ind = L[i][..(L[i].Length - L[i].TrimStart().Length)];
            List<string> body, hand; int stop;
            if (mid >= 0) {
                body = eq ? L.GetRange(i + 1, mid - i - 1) : L.GetRange(mid + 1, end - mid - 1);
                hand = eq ? L.GetRange(mid + 1, end - mid - 1) : L.GetRange(i + 1, mid - i - 1);
                stop = end;
            } else {
                // no else: one side leaves the function; the other is everything behind the `if` to the end of the block around it, when it leaves too and has no label
                var inner = L.GetRange(i + 1, end - i - 1); if (inner.Count == 0 || !leaves(inner[^1])) { L[i] = L[i].Replace(marker, "0"); SEHFAIL = true; continue; }
                int e2 = end + 1, d2 = 0;
                for (; e2 < L.Count; e2++) { d2 += dd(L[e2]); if (d2 < 0) break; }
                var rest = L.GetRange(end + 1, e2 - end - 1);
                if (rest.Count == 0 || !leaves(rest[^1]) || rest.Any(l => re.match(@"^L\d+: ;$", l.Trim()) is not null)) { L[i] = L[i].Replace(marker, "0"); SEHFAIL = true; continue; }
                (body, hand) = eq ? (inner, rest) : (rest, inner);
                stop = e2 - 1;
            }
            info |= f.Contains("_exception_info");
            // the mark FUN_ed04 stands where the body ends (the scope's end): what the printer put behind it inside the body runs behind the construct
            var tail = new List<string>();
            int em = -1; { int d3 = 0; for (int q = 0; q < body.Count && em < 0; q++) { if (d3 == 0 && re.match(@"^(?:x\d+_)?FUN_ed04\(\);$", body[q].Trim()) is not null) em = q; d3 += dd(body[q]); } }
            if (em >= 0) {
                var B2 = body.Skip(em + 1).ToList();
                // the handler ends with the same lines (the printer copied the join into both) or leaves the function (then the join is reached from the body only)
                bool same = hand.Count >= B2.Count && hand.Skip(hand.Count - B2.Count).Select(l => l.Trim()).SequenceEqual(B2.Select(l => l.Trim()));
                bool gone = hand.Count > 0 && leaves(hand[^1]);
                if (B2.Count > 0 && (same || gone)) {
                    if (same) hand = hand.Take(hand.Count - B2.Count).ToList();
                    (body, tail) = (body.Take(em).ToList(), B2);
                }
            }
            var R = new List<string> { ind + "__try {" }; R.AddRange(body); R.Add(ind + $"}} __except ({f}) {{"); R.AddRange(hand); R.Add(ind + "}"); R.AddRange(tail); SEHMADE++;
            L.RemoveRange(i, stop - i + 1); L.InsertRange(i, R);
        }
        // a mark that did not give the construct: the way to the handler is never taken; the function is read again without `__try` (rcread.start)
        if (L.Any(l => re.search(@"(?:x\d+_)?FUN_ed1[0-9a-f]\(\)", l) is not null && re.match(@"^extern ", l.Trim()) is null)) SEHFAIL = true;
        var O = L.Where(l => re.match(@"^extern ""C"" \w+ (?:x\d+_)?FUN_ed1[0-9a-f]\(\);$", l.Trim()) is null && re.match(@"^(?:extern ""C"" \w+ )?(?:x\d+_)?FUN_ed04\(\);$", l.Trim()) is null)
            .Select(l => re.compile(@"(?:x\d+_)?FUN_ed1[0-9a-f]\(\)").sub("0", l)).ToList();
        int at = O.FindIndex(l => re.match(@"^extern ""C"" \w+ rt_fn\(", l.Trim()) is not null);
        // a callee of a filter piece declared once: the parent's own declaration stays (review 24, sz4: two declarations of one callee)
        static string? fname(string d) => re.search(@"\b(\w+)\(", d.Replace("extern \"C\"", "")) is { } m ? m.g(1) : null;
        if (at >= 0) { foreach (var dl in fl.decl) if (!O.Any(l => l.StartsWith("extern") && fname(l) == fname(dl))) O.Insert(at++, dl); }
        if ((info || O.Any(l => l.Contains("_exception_code()"))) && !O.Contains("#include <excpt.h>")) O.Insert(0, "#include <excpt.h>");
        return string.Join("\n", O);
    }

    /// <summary>a local written in a `__try` body is treated as address-taken (ProcessEhAliasing 1018acd0, 05.4.6): the compiler stores each write of it and, where nothing
    /// can have changed it, goes on with the register it stored from.  The handler, the filter and the __finally piece read it from the frame.  So a register variable r whose
    /// every assignment is followed at once by `c = r;` into such a local c is c itself: r becomes c, when no other write of c (or of another r of c) stands between r's
    /// assignment and its last read.  Only texts without loops and labels (line order is the order of execution).  Probes runs/low/claude/leafold/sk.cpp sk4, sj.cpp sj2</summary>
    static string sehmerge(string t, Set<long> seh) {
        var L = t.Split('\n').ToList();
        if (L.Any(l => re.match(@"^\s*(L\d+: ;|goto )", l) is not null)) return t;
        int fl = L.FindIndex(l => l.StartsWith("// frame ")); if (fl < 0) return t;
        // the lines inside loops: a variable written there may come back round (review 24, sz1: a loop behind the construct kept the merge off, so the __finally read the register copy)
        var inloop = new HashSet<int>();
        for (int i = 0; i < L.Count; i++) {
            if (re.match(@"^\s*(while \(.*\) \{|for \(.*\) \{|do \{)$", L[i]) is null) continue;
            int d = 0; for (int q = i; q < L.Count; q++) { string y = L[q].Trim(); d += y.Count(c => c == '{') - y.Count(c => c == '}'); inloop.Add(q); if (d == 0) break; }
        }
        var C = L[fl].Cut(9).Words().Select(y => y.SplitBy(":")).Where(y => y.Count == 3 && seh.Contains(int64(y[1]))).Select(y => y[0]).ToList();
        int b0 = L.FindIndex(l => re.match(@"^extern ""C"" \w+ rt_fn\(", l) is not null); if (b0 < 0) return t;
        foreach (string c in C) {
            var copies = range(b0, L.Count).Where(i => re.match($@"^{c} = (v\d+);$", L[(int)i].Trim()) is not null).Select(i => (int)i).ToList();
            var R = copies.Select(i => re.match($@"^{c} = (v\d+);$", L[i].Trim())!.g(1)).Distinct().ToList();
            foreach (string r in R) {
                var wr = re.compile($@"^{r} = (.+);$");
                var defs = range(b0, L.Count).Where(i => re.match($@"^{r} (?:[-+*/%&|^]|<<|>>)?= ", L[(int)i].Trim()) is not null).Select(i => (int)i).ToList();
                // each assignment of r is followed at once by `c = r;` or by `c = ` the same value (a constant the lifter put in both)
                bool paired(int i) => i + 1 < L.Count && (L[i + 1].Trim() == $"{c} = {r};" || wr.match(L[i].Trim()) is { } m && L[i + 1].Trim() == $"{c} = {m.g(1)};" && re.search(@"\bv\d+\b|\(", m.g(1)) is null);
                if (defs.Count == 0 || !defs.All(paired)) continue;
                // written inside a loop, line order is not the order of execution: then c may have no write but the copies of r (so c equals r wherever r has a value; review 24, sl3)
                var wcl = re.compile($@"^(?:{c}|{r}) (?:[-+*/%&|^]|<<|>>)?= ");
                var wc0 = re.compile($@"^{c} (?:[-+*/%&|^]|<<|>>)?= ");
                if (inloop.Any(i => i < L.Count && wcl.match(L[i].Trim()) is not null) &&
                    range(b0, L.Count).Any(i => wc0.match(L[(int)i].Trim()) is not null && !defs.Contains((int)i - 1))) continue;
                var pair = defs.Select(i => i + 1).ToHashSet();
                var rd = re.compile($@"\b{r}\b");
                int last = range(b0, L.Count).Where(i => rd.search(L[(int)i]) is not null && !pair.Contains((int)i)).Select(i => (int)i).DefaultIfEmpty(-1).Max();
                // between each assignment of r and r's last read: no other write of c
                var wc = re.compile($@"^{c} (?:[-+*/%&|^]|<<|>>)?= ");
                bool ok = defs.All(d => range(d + 2, last + 1).All(i => wc.match(L[(int)i].Trim()) is null || pair.Contains((int)i)));
                if (!ok) continue;
                foreach (int i in pair.OrderByDescending(i => i)) L.RemoveAt(i);
                for (int i = b0 + 1; i < L.Count; i++) L[i] = rd.sub(c, L[i]);
                L = L.Where((l, i) => !(i > b0 && (l.Trim() == $"{c} = {c};" || re.match($@"^(?!return\b)\w+ {c};$", l.Trim()) is not null && L.FindIndex(b0, x => re.match($@"^(?!return\b)\w+ {c};$", x.Trim()) is not null) != i))).ToList();
            }
        }
        return string.Join("\n", L);
    }
    /// <summary>`FUN_ed01(); A FUN_ed2N(); B FUN_ed03();` at one depth -> `__try { A } __finally { B }`: B is the inline copy of scope N's __finally body (rcfn.fincopy), or, where
    /// the piece of scope N can be read in the function's terms, the piece's own body (the compiler leaves it whole there; the inline copy lost what it found dead in place).  A short
    /// copy (FUN_ed3N) needs the piece.  Marks that do not pair: the function is read again without the constructs.  Probes runs/low/claude/leafold/sj.cpp sj2, review24 sr4, sr5</summary>
    static string sehfin(string t, rcfn.Fn fn, Obj O) {
        var L = t.Split('\n').ToList();
        static (int kind, int si, bool whole) mk(string l) {
            string y = l.Trim();
            if (re.match(@"^(?:x\d+_)?FUN_ed0([13])\(\);$", y) is { } m) return (int.Parse(m.g(1)), -1, true);
            if (re.match(@"^(?:x\d+_)?FUN_ed([23])([0-9a-f])\(\);$", y) is { } m2) return (2, Convert.ToInt32(m2.g(2), 16), m2.g(1) == "2");
            if (re.match(@"^(?:x\d+_)?FUN_ed4([0-9a-f])\(\);$", y) is { } m4) return (5, Convert.ToInt32(m4.g(1), 16), false);          // an empty copy: start and end
            return (0, -1, true);
        }
        static int dd(string l) { string y = l.Trim(); int d = y.Count(c => c == '{') - y.Count(c => c == '}'); return d; }
        for (int i = 0; i < L.Count; i++) {
            if (mk(L[i]).kind != 1) continue;
            int j = -1, k = -1, d = 0; bool ok = true;
            for (int q = i + 1; q < L.Count && ok; q++) {
                var c = mk(L[q]);
                if (c.kind == 1) break;
                if (c.kind == 2 && j < 0) { if (d != 0) ok = false; j = q; continue; }
                if (c.kind == 5 && j < 0) { if (d != 0) ok = false; j = k = q; break; }
                if (c.kind == 3 && j >= 0) { if (d != 0) ok = false; k = q; break; }
                d += dd(L[q]); if (d < 0) ok = false;
            }
            if (!ok || j < 0 || k < 0) { SEHFAIL = true; continue; }
            var (_, si, whole) = mk(L[j]);
            // the inline copy when it is whole (it also carries what the function goes on with, e.g. the value a last call leaves in rax: review24 sf9), else the piece's own body
            var piece = !whole && si >= 0 && si < fn.scopes.Count ? finbody(fn, fn.scopes[si].filter, L, O) : null;
            if (piece is null && !whole) { SEHFAIL = true; continue; }
            string ind = L[i][..(L[i].Length - L[i].TrimStart().Length)];
            if (j == k) { L.Insert(k + 1, ind + "}"); k++; }
            (L[i], L[j], L[k]) = (ind + "__try {", ind + "} __finally {", ind + "}"); SEHMADE++;
            if (piece is not null) { L.RemoveRange(j + 1, k - j - 1); L.InsertRange(j + 1, piece.Value.body); foreach (var dl in piece.Value.decl) { int at = L.FindIndex(l => re.match(@"^extern ""C"" \w+ rt_fn\(", l.Trim()) is not null); if (at >= 0) L.Insert(at, dl); } }
        }
        return string.Join("\n", L.Where(l => mk(l).kind == 0 && re.match(@"^extern ""C"" \w+ (?:x\d+_)?FUN_ed(?:0[0-3]|[234][0-9a-f])\(\);$", l.Trim()) is null));
    }
    /// <summary>the body of a __finally piece in the terms of the function: the piece reads the function's locals through its second argument, the frame (rbp = rdx, the
    /// function's stack pointer behind its prologue): `*(T*)(a1 + D)` is the local at D - frame, named by the function's frame comment, or the home of a parameter.  Null when a
    /// read has no name, the piece has locals of its own, labels, or reads its first argument (whether the exit was abnormal)</summary>
    static (List<string> body, List<string> decl)? finbody(rcfn.Fn fn, long piece, List<string> P, Obj O) {
        string ft; var sv = rclow.VOLC.Value; var (m0, f0) = (SEHMADE, SEHFAIL);
        try { ft = start(F("0x%x", piece), O); } catch (Exception) { return null; } finally { rclow.VOLC.Value = sv; (SEHMADE, SEHFAIL) = (m0, f0); }
        var lines = ft.Split('\n').Select(l => l.Trim()).ToList();
        int h = lines.FindIndex(l => re.match(@"^extern ""C"" \w+ rt_fn\(", l) is not null); if (h < 0) return null;
        var body = lines.Skip(h + 1).Where(l => l is not ("{" or "}" or "")).ToList();
        if (body.Any(l => re.match(@"^\w[\w ]*\*? v\d+;$", l) is not null && !l.StartsWith("return") || re.match(@"^(L\d+: ;|goto )", l) is not null || re.search(@"\ba0\b", l) is not null)) return null;
        // the function's names for its frame
        int fl = P.FindIndex(l => l.StartsWith("// frame ")); var names = new Dictionary<long, (string n, long z)>();
        if (fl >= 0) foreach (var y in P[fl].Cut(9).Words().Select(y => y.SplitBy(":")).Where(y => y.Count == 3)) names[int64(y[1])] = (y[0], int64(y[2]));
        var decls = new Dictionary<string, string>(); foreach (var l in P) if (re.match(@"^\s*(\w+) (v\d+|a\d+);$", l) is { } dm) decls[dm.g(2)] = dm.g(1);
        var sig = P.FirstOrDefault(l => re.match(@"^extern ""C"" \w+ rt_fn\(", l.Trim()) is not null) ?? "";
        foreach (var pm in re.finditer(@"(\w+) (a\d+)\b", sig)) decls[pm.g(2)] = pm.g(1);
        var SZ = rcalt.SIZE; bool bad = false;
        string map(System.Text.RegularExpressions.Match m) {
            string T = m.Groups[1].Value; long D = m.Groups[3].Success ? (m.Groups[2].Value == "-" ? -1 : 1) * long.Parse(m.Groups[3].Value) : 0, so = D - fn.frame;
            if (!SZ.TryGet(T, out long z)) { bad = true; return m.Value; }
            if (names.TryGetValue(so, out var nm) && nm.z == z && decls.TryGetValue(nm.n, out var dt) && SZ.TryGet(dt, out long dz) && dz == z) return nm.n;
            if (so is 8 or 16 or 24 or 32 && decls.TryGetValue($"a{(so - 8) / 8}", out var at) && SZ.TryGet(at, out long az) && az == z) return $"a{(so - 8) / 8}";
            bad = true; return m.Value;
        }
        var rx = new System.Text.RegularExpressions.Regex(@"\*\((\w+)\*\)\(\(s8\)a1(?: ([+-]) (\d+)i64)?\)");
        var B = body.Select(l => rx.Replace(l, new System.Text.RegularExpressions.MatchEvaluator(map))).ToList();
        if (bad || B.Any(l => re.search(@"\ba1\b", l) is not null)) return null;
        // the piece returns what its last call gave back: that value is nobody's
        if (B.Count > 0 && re.match(@"^return (.+);$", B[^1]) is { } rm) B[^1] = re.search(@"^[\w(][^=]*\(.*\)$", rm.g(1)) is not null ? rm.g(1) + ";" : "";
        if (B.Any(l => l.StartsWith("return"))) return null;
        B = B.Where(l => l != "").ToList();
        var D2 = lines.Take(h).Where(l => l.StartsWith("extern \"C\"")).ToList();
        var decl = new List<string>();
        foreach (var dl in D2) {
            if (re.match(@"^extern ""C"" (.+?) (\w+)\((.*)\);$", dl) is not { } dm2) continue;
            var other = P.FirstOrDefault(l => l.StartsWith("extern") && re.search($@"\b{dm2.g(2)}\(", l) is not null);
            if (other is null) decl.Add(dl);
            else if (other.Trim() != dl) B = B.Select(l => re.compile($@"\b{dm2.g(2)}\(").sub($"(({dm2.g(1)}(*)({dm2.g(3)})){dm2.g(2)})(", l)).ToList();
        }
        return (B, decl);
    }

    public static string made(string addr, Dict<string, string> q, Dict<string, Lst<string>> A, rclow.Lift L0, Obj? opts = null) {
        Obj O = opts ?? new();
        var p = new Obj(q.Items.Where(x => x.v is not (null or "")).Select(x => (x.k, (Val)x.v)));
        string? take(string k) => p.Has(k) ? (string)p.Pop(k) : null;
        string? kn = take("known"), ix = take("idx"), lp = take("loopix");
        string wh = take("whole") ?? O.StrOr("whole", WHOLE)!;
        string mm = p.StrOr("mm", "")!;
        var up = new Obj(p.Items.Where(x => !rclow.PRINT.Contains(x.k) && !(ARG.Is(x.k) && (string)x.v == A[x.k][0])));
        Obj with(Obj more) { var r = new Obj(O.Items); r.Update(more); return r; }
        p = with(p);
        var L = up.Count > 0 ? new rclow.Lift(addr, with(up), dec: L0.dec) : L0;
        if (lp is null or "" && L.fn.unrolls != 0 && L.fn.stepped && L.opts.Get("unr") != "0") lp = "p";      // the pointer went on from the main loop into the rest loop: the source steps it
        string t = rclow.text(addr, p, L);
        Src s, c;
        if (L.rv is not null) {                               // an object returned by value
            var c1 = rcagg.returned()(new Src(t));
            if (c1 is null) {
                var (q1, A1) = (q.Copy(), A.Copy());
                q1["rv"] = "0"; A1["rv"] = ["0"];
                return made(addr, q1, A1, L0, opts);
            }
            t = rcagg.lined(c1).text();
        }
        if (t.Contains("U_v")) {
            s = new Src(t);
            c = rcwhole.certain(s);
            if (!ReferenceEquals(c, s)) t = c.text();
        }
        if (wh != "0") {
            s = new Src(t);
            c = rcwhole.every(s);
            if (!ReferenceEquals(c, s)) t = c.text();
        }
        long? early = p.Get("early") != "0" ? L.early() : null;
        if (early is not null) {                              // the returned variable had its constant long before the return
            s = new Src(t);
            var m = RESULT.match(s.head[-1L]);
            var o = m is not null ? rcalt.result($"({m.g(1)}){early}")(s) : null;
            if (o is not null) t = o.text();
        }
        if (L.waitnames.Count > 0 && WAITS != "0") { s = new Src(t); c = rcalt.sunk(s, L.waitnames, WAITS == "2"); if (!ReferenceEquals(c, s)) t = c.text(); }     // a constant that waited in a register for a later join
        if (O.Get("conv") != "0") t = rcalt.conversions(t);
        if (t.Contains("_mm_") || t.Contains("volatile __m128")) t = lanes(t);
        if (O.Get("tagi") != "0" && t.Contains("tgu()")) t = iterated(t, L);
        if (t.Contains("FUN_eb0")) t = celled(t);
        if (t.Contains("FUN_ec00")) t = deadloop(t);
        if (on(kn)) t = rcalt.knowns(new Src(t)).text();
        if ((O.StrOr("ends") is { Length: > 0 } en0 ? en0 : env("RC_ends") ?? "1") is var en && en != "0" && t.Contains("goto L")) t = rcalt.unmerged(new Src(t), en).text();
        if ((O.Get("rvm") == "1" || !L.speed && O.Get("rvm") != "0") && t.Contains("} else {")) { var s1 = new Src(t); var s2 = rcalt.returns2(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // returns shared when made for size (FgReturnValueMerge 1019d8f0), option rvm
        if (rcloop.WHY) rcloop.FOR.Value = L.addr;
        if (O.Get("block") != "0" && (t.Contains("__stos") || t.Contains("FUN_"))) { rcloop.EXTENDED.Value = L.fillsign; t = rcloop.blocks(new Src(t)).text(); }       // loops given to one block operation
        if (O.Get("walk") != "0" && (t.Contains("while (") || t.Contains("do {"))) t = rcloop.walked(new Src(t)).text();
        if (env("RC_WHY") == "red") Console.Error.WriteLine(t);                          // the text the sum rules see
        if (O.Get("red") != "0" && t.Contains("do {")) { var s1 = new Src(t); var s2 = rcloop.sums(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); if (env("RC_WHY") == "red") Console.Error.WriteLine("--- after sums\n" + t); }       // the rest of an unrolled sum (LurUnrollReduction 1016ff90), option red
        if (lp != "0" && O.Get("loopix") != "0" && t.Contains("do {")) t = rcloop.natural(new Src(t), w => w == "vec" ? L.fn.packed && L.opts.Get("unr") != "0" : (w == "size" ? O.Get("lp_size") == "1" : O.Get("lp_" + w) != "0") && !(lp is "c" or "p" && w == "elem") && !(lp == "p" && w == "move")).text();     // "c": the constant stays in the stepped address
        if (ix != "0" && O.Get("idx") != "0" && t.Contains("do {")) t = rcloop.indexed(new Src(t)).text();
        if (O.Get("elem") != "0" && t.Contains("while (")) t = rcloop.elements(new Src(t)).text();
        if (O.Get("empt") != "0" && (t.Contains(" > 0) {") || t.Contains("if (0 < "))) { var s1 = new Src(t); var s2 = rcloop.emptied(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a loop that only stepped, gone with its final values (LoptHoistFinalValues 10157220), option empt
        if (t.Contains("do {")) { var s1 = new Src(t); var s2 = rcloop.inits(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a start inside a guard that the code behind it reads
        if (O.Get("prod") != "0" && (t.Contains("do {") || O.Get("prod") == "any")) { var s1 = new Src(t); var s2 = rcloop.products(s1, O.Get("prod") == "any"); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a stepped product of the counter (LoptStrengthReduce 1015e900), option prod
        if (O.Get("rot") != "0" && t.Contains("do {")) { var s1 = new Src(t); var s2 = rcloop.rotated(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a loop tested at the top (LoptCalcLoopCount 1015d1e0 counts only those), option rot
        if (O.Get("unj") != "0" && t.Contains("while (")) { var s1 = new Src(t); var s2 = rcloop.unjoined(s1, L.fn.packed); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // two stepped addresses joined into one pointer and a difference (LoptCombineInductionVariables 1015f1c0), option unj
        // a signed quotient or remainder by 2^k still in its lowered form (LoDivOrRemByPow2 1014d5f0): back to / and % (rcpow2), behind the loop rules, which compare the copies of an unrolled body in the lowered form
        if (O.Get("pw2") != "0" && (t.Contains(" >> 31 & ") || t.Contains(" >> 63) & ") || t.Contains(" & -21474836"))) { var s1 = new Src(t); var s2 = rcpow2.inline(rcpow2.apply(s1)); if (!ReferenceEquals(s1, s2)) t = s2.text(); }
        if (O.Get("vset") != "0" && (t.Contains("_mm_unpacklo_ps(") || t.Contains("_mm_unpacklo_pd(") || t.Contains("_mm_unpacklo_epi32("))) t = rcvecset.sets(t);       // a vector built from its elements (CgiMMCombineArgsUsingUnpack 1014cba0, 13.81)
        if (p.Get("mm") != "0" && t.Contains("*(__m128*)")) t = rcagg.vectors(t, mm, L.ins);
        string van = p.StrOr("van") is { Length: > 0 } vn ? vn : "25";
        if (van != "0" && on(rckeep.empty(L.fn))) t = rckeep.objects(new Src(t), DEF, CALL, block, opens, simple, int64(van)).text();
        if (L.wides != 0) t = rckeep.truth(t, L.opts.Get("ret4") != "0");
        if (O.Get("iv") != "0" && t.Contains(" * ")) t = rckeep.product(new Src(t)).text();
        if (re.search(@"FUN_ed1[0-9a-f]\(\)", t) is not null) t = sehtry(t, sehfilters(L.fn, O));        // `__try` (RC_SEH=0: off): the marker branch becomes __try / __except
        if (t.Contains("FUN_ed01()")) t = sehfin(t, L.fn, O);                                                          // `__try` (RC_SEH=0: off): the marks become __try / __finally
        if (L.seh.Count > 0 && t.Contains("__try {")) t = sehmerge(t, L.seh);                                // `__try` locals: one variable with the registers that copy into them
        if (L.fn.eh is not null && rcdtor.on("retin") && on(rckeep.empty(L.fn))) t = headmark(t, EMPTYSAVE);          // for the printer (rcobj): a register saved and never used (rc_passes 102.40)
        if (O.Get("lkr") != "0" && L.opts.Get("lk") != "0") { var s1 = new Src(t); var s2 = rcalt.likeread(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }      // an element read again where the bytes keep a sum of its multiples apart (row 08)
        if (p.Get("ended") != "0" && any(L.fn.blocks, b => b.term == "tail") && TAKEN.Has(t)) t = ended(new Src(t), p.Get("inner") != "0", O.Get("ends1") != "0").text();
        if (p.Get("fork") != "0" && env("RCOBJ_fork") != "0" && !t.Contains("__try {")) {          // its rewrite of the blocks does not know `__try` (review 24, sr14: braces lost)
            long n = rcjoin.diamonds(L.fn);
            if (n != 0) t = rcjoin.both(t, n);
        }
        if (O.Get("pmask") != "0" && t.Contains(" & ") && t.Contains(" | ")) t = masked(t);
        if (!t.Contains("_FUN_ea00(")) foreach (var (_, n) in L.selfzeros) t = rcagg.zeros(t, n);       // members of a local object with a zero each (Lift.ranked, option bz)
        foreach (string f in L.quiets) if (rcalt.vowed(f)(new Src(t)) is { } wq && !t.Contains($"__declspec(noalias) " + f)) t = wq.text();
        var objs1 = new Set<string>(); if (O.Get("itr") != "0" && t.Contains("volatile s8 v")) { var s1 = new Src(t); var s2 = rcalt.byref(s1, objs1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }
        if (!t.Contains("_FUN_ea00(")) {          // the same for a local whose address was taken (Lift.ranked, option rkw); RC_CELL=all: every one of 8 bytes
            var cl = L.cellnames.SelectMany(v => rcalt.cellsof(new Src(t), v)).Distinct().ToLst(); if (env("RC_CELL") == "all") foreach (System.Text.RegularExpressions.Match m in ADDRCELL.Matches(t)) if (!cl.Contains(m.Groups[1].Value)) cl.Add(m.Groups[1].Value);
            foreach (string v in cl) if (rcalt.celled(v)(new Src(t)) is { } w2) t = w2.text();
        }
        if (!t.Contains("_FUN_ea00(")) foreach (string v in L.firstnames) if (!objs1.Has(v) && VNAME.Is(v) && !t.Takes(v) && wrapped(v)(new Src(t)) is { } w1) t = w1.text();       // registers given out of turn (Lift.ranked)
        if (L.named.Count > 0) { var s2 = new Src(t); var s3 = rclow.numbered(s2, L.named); if (!ReferenceEquals(s2, s3)) t = s3.text(); }       // order of commutative operands (Lift.numbers)
        if ((p.StrOr("roll", "") is { Length: > 0 } ro ? ro : env("RC_ROLL") ?? "0") != "0") t = rcroll.loops(new Src(t)).text();
        if ((p.StrOr("tri", "") is { Length: > 0 } tr ? tr : env("RC_TRI") ?? "0") is var th && th != "0" && t.Contains("    f4 v")) t = rctriple.objects(new Src(t), th).text();
        if ((p.StrOr("unsh", "") is { Length: > 0 } us ? us : env("RC_UNSH") ?? "0") is var uh && uh != "0" && rcalt.unshare(uh, 400)(new Src(t)) is { } us1) t = us1.text();       // values the optimizer shared (GoptOptimizeBlock 1005a0d0, HshEnterAssign): written out at every use
        if ((p.StrOr("ops", "") is { Length: > 0 } os ? os : env("RC_OPS") ?? "0") is var oh && oh != "0" && rctriple.operators(new Src(t), oh) is { } os1) t = os1.text();       // x, y, z calculated alike: operators of one class
        if (t.Contains(" = (P)DAT_")) t = selfset(t);
        if ((p.StrOr("args", null) ?? env("RC_ARGS") ?? "0") is var ag && ag != "0" && rcargs.values(new Src(t), ag) is { } sa) t = sa.text();       // the values handed to an expanded function that sets members
        if ((p.StrOr("onev", null) ?? env("RC_ONEV") ?? "0") != "0" && rcalt.once_copied(new Src(t)) is { } oc) t = oc.text();       // a copy whose source ends there
        if ((p.StrOr("vsrc", "") is { Length: > 0 } vq ? vq : env("RC_VSRC") ?? "0") is var vh && vh != "0" && t.Contains("_mm_")) { var s1 = new Src(t); var s2 = rcalt.asvectors(s1, vh); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // vector code as expanded functions over objects write it
        if ((p.StrOr("rows", "") is { Length: > 0 } rq ? rq : env("RC_ROWS") ?? "a") is var rh && rh != "0" && t.Contains("__m128")) { var s1 = new Src(t); var s2 = rcalt.rows(s1, rh); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // several vectors as members of one object
        if ((p.StrOr("vobj", "") is { Length: > 0 } oq ? oq : env("RC_VOBJ") ?? "0") != "0" && t.Contains("__m128")) { var s1 = new Src(t); var s2 = rcalt.asobjects(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // vector values are class objects
        if ((p.StrOr("globj", "") is { Length: > 0 } gq ? gq : env("RC_GLOBJ") ?? "off") is var gh && gh != "off" && t.Contains("DAT_")) { var s1 = new Src(t); var s2 = rcalt.globjects(s1, long.Parse(gh)); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // members of one global object
        if ((p.StrOr("step", "") is { Length: > 0 } tq ? tq : env("RC_STEP") ?? "1") != "0" && (t.Contains("while (") || t.Contains("for (") || t.Contains("goto L"))) { var s1 = new Src(t); var s2 = rcalt.atend(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a loop's own steps at its end
        if ((p.StrOr("again", "") is { Length: > 0 } nq ? nq : env("RC_AGAIN") ?? "v") is var nh && nh != "0") { var s1 = new Src(t); var s2 = rcalt.reread(s1, nh); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a load used several times is written out at every use
        if ((p.StrOr("vpart", "") is { Length: > 0 } vpq ? vpq : env("RC_VPART") ?? "s") is var vph && vph != "0" && t.Contains("_mm_")) { var s1 = new Src(t); var s2 = rcalt.parts(s1, vph); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // parts of vector variables read in place (ExtractSubreg 100cc9a0)
        if ((p.StrOr("lane", "") is { Length: > 0 } lq ? lq : env("RC_LANE") ?? "sdl") is var lh && lh != "0" && t.Contains("_mm_")) { var s1 = new Src(t); var s2 = rcalt.direct(s1, lh); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // the lowest lane straight to and from memory
        if (O.Get("merged") != "0" && env("RC_MERGED") != "0" && t.Contains("// frame ") && L.mergedplaces() is { Count: > 0 } mp) t = rcalt.merged(new Src(t), mp).text();       // `c ? T(..) : T(..)`: an object for each arm
        if (O.Get("leaf") != "0" && env("RC_LEAF") != "0" && t.Contains("_mm_")) { var s1 = new Src(t); var s2 = rcalt.leaves(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // the order of two operands: a value of its own (OptLeftWeightTree 100abf60)
        if (O.Get("placed") == "1" || O.Get("placed") != "0" && env("RC_PLACED") == "1") { var s1 = new Src(t); var s2 = rcalt.placed(s1); if (!ReferenceEquals(s1, s2)) t = s2.text(); }       // a value that is stored in the frame at once and read on: the frame variable itself (CmdInsertExit 10186800)
        if (O.StrOr("scoped", "") is var sq0 && (sq0.Length > 0 ? sq0 : env("RC_SCOPED") ?? "0") is var sq && sq != "0" && (sq == "own" || t.Contains("// frame "))) { var s1 = new Src(t); if (inblocks(s1, sq == "own") is { } s2) t = s2.text(); }       // objects of the frame in the block that holds their uses
        return rcname.ON ? rcname.mark(t) : t;
    }

    /// <summary>the variables of the text that are no plain values: structs, unions, arrays</summary>
    static Lst<string> objects(Src s) => s.decl.Where(d => re.search(@"^\s*(\w+) v\d+;$", d) is not M m || !SCALAR.Contains(m.g(1)) && !m.g(1).StartsWith("P")).Select(d => OBJECT.search(d)).Where(m => m is not null && m.g(1)[0] == 'v').Select(m => m!.g(1)).ToLst();
    /// <summary>every object of the frame declared in the innermost block that holds its uses (`scope`): that is where a source has it, and the block counts: ComputeLocalLiveness 100d4540 and colorElemental 10052ec0 let objects share
    /// a place by what lives at the same time.  Property bench on 276 big known texts (mut.py): all objects at the top change the code of 69 of 182 functions, this rule of 48 (the source's own bare braces are missing), the true braces with this rule of 29; own: without moving two objects into a common block, the code of 16 of 16 texts comes back</summary>
    internal static Src? inblocks(Src s, bool own = false) {
        if (own) return objects(s) is { Count: > 0 } H ? scope(H, true)(s) : null; var F = frame(s); var V = s.decl.Select(d => OBJECT.search(d)).Where(m => m is not null).Select(m => m!.g(1)).Where(v => v[0] == 'v' && (F.Has(v) || any(s.body, ln => ln.Takes(v)))).ToLst(); return V.Count == 0 ? null : scope(V)(s);
    }

    /// <summary>the text the reader begins with, before anything is compiled: every open point at its first value</summary>
    // rcread.py:1526
    /// <summary>a `__try` construct of the text could not be written (a mark left over, marks that do not pair): rcread.start reads the function again without them (rcfn.Fn.SEHOFF)</summary>
    [ThreadStatic] public static bool SEHFAIL;
    /// <summary>`__try` constructs written into the text; fewer than the scope table has: read again without them (a construct left out changes what the exception does; review 24, sz6)</summary>
    [ThreadStatic] public static int SEHMADE;
    public static string start(string addr, Obj? opts = null) {
        addr = rceh.owner(addr);                              // a cleanup or catch piece is written by its parent's text
        var o = opts is null ? new Obj() : new Obj(opts.Items);
        SEHFAIL = false; SEHMADE = 0;
        var L0 = new rclow.Lift(addr, o);
        var A = rclow.axes(L0);
        string text = rccallee.named(made(addr, dict(A.Items.Where(x => !o.Has(x.k)).Select(x => (x.k, x.v[0]))), A, L0, o));
        if (rcfn.Fn.SEHON && L0.fn.scopes.Count > 0 && SEHMADE < L0.fn.scopes.Count) SEHFAIL = true;
        if (SEHFAIL && rcfn.Fn.SEHON) { SEHFAIL = false; rcfn.Fn.SEHOFF = true; try { return start(addr, opts); } finally { rcfn.Fn.SEHOFF = false; } }
        SEHFAIL = false;
        return TAILCLOSE && L0.tailcall() ? tailclosed(text) : text;
    }
    /// <summary>RC_TAILCLOSE=1: the last call became a jump, so no object of the frame was in its memory sets (LoCheckCallRetToJmp 1016cfe0, ch20 20.45 step 3): the
    /// block of every object whose address is handed out ends in front of it (ItfRepairScopes 10099610, rc_passes 101.30; the steps of `rcalt.same.closings`)</summary>
    static readonly bool TAILCLOSE = env("RC_TAILCLOSE") == "1";
    static string tailclosed(string text) {
        try {
            var s = new Src(text); var o = s;
            foreach (var (k, f) in rcalt_same_closings(s)) if (k.StartsWith("close ") && k != "close all" && f(o) is { } u) o = u;
            return o.text();
        } catch (Exception) { return text; }
    }
    static IEnumerable<(string, Alt)> rcalt_same_closings(Src s) => rcalt.closings(s);

    /// <summary>the lifter's own open points, tried all at a time -> [(rows, choices, flags, text)] best first.  `secs` > 0: no new choice is lifted after that many seconds (one lift of a large function can take a minute)</summary>
    // rcread.py:1535
    public static (Lst<Low>, long, Dict<string, string>) lifted(string addr, long tries = 2, double secs = 0) {
        var clock = System.Diagnostics.Stopwatch.StartNew(); string? held = null;
        string own = rceh.owner(addr);                        // a piece: the text of the parent, the rows of the piece
        var L0 = new rclow.Lift(own, new Obj());
        var A = rclow.axes(L0).Items.Select(x => (x.k, x.v.Copy())).ToDict(x => x.k, x => x.Item2);
        long size = rctruth.size_of(addr) ?? throw new TypeError("the size of " + addr + " is not known");
        long va = int64(addr, 16);
        var seen = new Dict<string, Low>(); var known = new Dict<string, (long r, Lst<string> f)>();
        var fl = L0_flags(addr);

        string make(Dict<string, string> q) => secs > 0 && held is not null && clock.Elapsed.TotalSeconds > secs ? held : made(own, q, A, L0);
        string name(Dict<string, string> q) => Json.dumps(q, sort: true);
        Dict<string, string> choices(string k) => dict(Json.loads(k).As<Obj>()!.Items.Select(x => (x.k, (string)x.v)));

        Lst<Low> judge(Lst<Dict<string, string>> Q) {
            var todo = new Dict<string, string>();
            foreach (var q in Q) {
                string k = name(q);
                if (seen.Has(k)) continue;
                try { todo[k] = make(q); }
                catch (Exception e) { seen[k] = (1 << 20, q, null, $"{errname(e)}: {e.Message.Cut(0, 80)}"); }    // an alternative the lifter or printer cannot do
            }
            var T = new Dict<string, Lst<string>>();
            foreach (var (k, t) in todo.Items)
                if (known.TryGet(t, out var u)) seen[k] = (u.r, choices(k), u.f, t);                      // the same text under other choices
                else T.SetDefault(t, () => []).Add(k);
            foreach (var f in T.Count > 0 ? fl : []) {
                var res = rcbatch.run(new(T.Keys.Select(t => ((Val)t, t, va, size))), f);
                foreach (var (t, ks) in T.Items) {
                    long r = dist(res[t]);
                    if (!known.Has(t) || r < known[t].r) known[t] = (r, f);
                    foreach (string k in ks) if (!seen.Has(k) || r < seen[k].r) seen[k] = (r, choices(k), f, t);
                }
            }
            return new(Q.Select(q => seen[name(q)]));
        }
        Dict<string, string> with(Dict<string, string> q, string k, string v) { var r = q.Copy(); r[k] = v; return r; }

        var cur = dict(A.Items.Select(x => (x.k, x.v[0])));
        var best = judge([cur])[0];
        held = best.t;
        if (best.r != 0 && best.f is not null) {
            var s = new Src(best.t);
            if (!ReferenceEquals(rcalt.knowns(s), s)) {
                A["known"] = ["", "1"];
                cur["known"] = "";
            }
            bool loops = best.t.Contains("do {") || best.t.Contains("while ("); string asleft = loops ? make(with(cur, "loopix", "0")) : best.t;
            if (loops) {                                     // the loops as the loop phase left them (rcloop.natural); it may show only together with another choice
                A["loopix"] = make(with(cur, "loopix", "c")) != best.t ? ["", "0", "c"] : ["", "0"];
                if (L0.fn.unrolls != 0) A["loopix"].Add(L0.fn.stepped ? "i" : "p");         // "p": the pointer steps in the source, "i": it is the address of an element
                cur["loopix"] = "";
            }
            if (best.t.Contains("do {") && make(with(cur, "idx", "0")) != best.t || asleft != best.t && asleft.Contains("do {") && make(with(with(cur, "loopix", "0"), "idx", "0")) != asleft) {
                A["idx"] = ["", "0"];
                cur["idx"] = "";
            }
            if (best.t.Contains("goto L")) {                 // statements that arms share: a copy in each arm (FgCompareMerge, FgTryTailMerge joined them), also where no value proves it (rcalt.unmerged)
                A["ends"] = [.. new Lst<string> { "", "all", "0" }.Where((v, i) => i == 0 || make(with(cur, "ends", v)) != best.t)];
                if (A["ends"].Count > 1) cur["ends"] = ""; else A.Del("ends");
            }
            else if (make(with(cur, "ends", "0")) != best.t) (A["ends"], cur["ends"]) = (["", "0"], "");
            if (L0.opts.Get("rko") != "0" && make(with(cur, "rko", "0")) != best.t) (A["rko"], cur["rko"]) = (["", "0"], "");     // a register given out of turn (Lift.ranked, NColPrioritizeCandidates 10184d70): inferred from the order of the lives, the search may take it back
            if (make(with(cur, "rot", "0")) != best.t) (A["rot"], cur["rot"]) = (["", "0"], "");     // the loop tested at the top, or as the bytes stand
            // the loop rules that give one source form of several: both forms tried (review 11, finding 6: `if (n > 0) { i = n; s = n * k; }` may be the source's own text)
            foreach (string rk in new[] { "red", "empt", "unj", "pw2" }) if (make(with(cur, rk, "0")) != best.t) (A[rk], cur[rk]) = (["", "0"], "");
            if (best.t.Contains("while (") && make(with(cur, "prod", "any")) != best.t) (A["prod"], cur["prod"]) = (["", "any"], "");     // a stepped product of the counter where the reader wrote a while: the pad is not visible there
            if (best.t.Contains("_mm_cvtsi128_si32(") && make(with(cur, "vpart", "is")) != best.t) (A["vpart"], cur["vpart"]) = (["", "is"], "");     // parts of a vector variable read in place (ExtractSubreg 100cc9a0): the extracts come in another order than the intrinsics give
            if (L0.vstats != 0 && make(with(cur, "vst", "i")) != best.t) (A["vst"], cur["vst"]) = (["", "i", "im"], "");     // vector results as statements of their own (Lift.fold, GoptSingleUseCopyProp 1010c770)
            if (env("RC_unshaxis") != "0") { var u0 = make(with(cur, "unsh", "load")) != best.t; var u1 = make(with(cur, "unsh", "all")) != best.t; if (u0 || u1) (A["unsh"], cur["unsh"]) = (u0 && u1 ? ["", "load", "all"] : u0 ? ["", "load"] : ["", "all"], ""); }     // repeated expressions of the source against variables, all at once
            if (env("RC_opsaxis") != "0" && rctriple.operators(s, "c") is not null) (A["ops"], cur["ops"]) = (["", .. rctriple.STYLES], "");
            if (AXIS != "0" && !ReferenceEquals(rcwhole.every(s), s)) {              // no byte shows it but the window it shortens: both are tried
                A["whole"] = ["", "1"];
                cur["whole"] = "";
            }
        }
        // the loops turned back and the loops as they stand: both ways through the other axes, because what helps one form need not help the other
        var cur0 = cur.Copy();
        foreach (string form in A.Has("loopix") ? new[] { "", "0" } : [""]) {
            if (form != "") {
                if (best.r == 0) break;
                cur = with(cur0, "loopix", form);
                best = judge([cur])[0];
            }
            foreach (long _ in range(tries)) {
                var Q = A.Items.SelectMany(x => x.v.Where(v => v != cur[x.k] && !(x.k == "loopix" && (form == "0" || v == "0"))).Select(v => with(cur, x.k, v))).ToLst();
                if (best.r == 0 || Q.Count == 0) break;
                var R = judge(Q);
                var good = sorted(enumerate(R).Where(x => x.x.r < best.r).Select(x => (x.x.r, x.i)));
                if (good.Count == 0) break;
                var @new = R[good[0].i].q.Copy();
                var top = R[good[0].i];
                foreach (var (_, i) in good.Cut(1)) {             // improvements on other axes together
                    var d = dict(R[i].q.Items.Where(x => x.v != cur[x.k]));
                    if (all(d.Keys, k => @new[k] == cur[k])) @new.Update(d);
                }
                var both = judge([@new])[0];
                best = both.r < top.r ? both : top;
                cur = best.q.Copy();
            }
        }
        var @out = sorted(seen.Values.Where(v => v.f is not null), v => v.r);
        if (@out.Count > 0 && @out[0].r != 0) {               // struct copies that do not settle it hide the member copies from the search
            var W = @out.Where(v => !on(v.q.Get("whole"))).ToLst();
            if (W.Count > 0) @out = W;
        }
        if (env("RC_BACK") != "0" && @out.Count > 0 && 0 < @out[0].r && @out[0].r < 1 << 20) {        // the scheduler asked backwards, stretch by stretch (rcback, Schedule 100bf7e0)
            var T = new Lst<Low>();
            foreach (var v in @out) if (!any(T, x => x.t == v.t) && v.r <= @out[0].r * 1.2 + 2) T.Add(v);
            foreach (var (_, q, f, t) in T.Cut(0, 2)) {
                string t0 = new Src(t).text(); var r0 = rcbatch.run([((Val)0L, t0, va, size)], f!)[0L]; if (r0.ok != true) continue;
                var (e, t1, log, _) = rcback.settle(t0, f!, va, size, r0);
                if (log.Count > 0 && e < @out[0].r) @out.Insert(0L, (e, with(q, "back", "; ".Join(log)), f, t1));
                if (e == 0) break;
            }
        }
        if (LOCKS != "0" && @out.Count > 0 && 0 < @out[0].r && @out[0].r < 1 << 20) {                 // an order the game kept and the scheduler changed (rc_passes 37)
            var T = new Lst<Low>();
            foreach (var v in @out) if (!any(T, x => x.t == v.t) && v.r <= @out[0].r * 1.2 + 2) T.Add(v);
            foreach (var (_, q, f, t) in T.Cut(0, 2)) {
                var (e, o, _) = rcsched.settle(new Src(t), va, size, f!, 4, A: (x, r) => rcsched.locks(x, r));
                if (e is long e1 && e1 < @out[0].r) @out.Insert(0L, (e1, with(q, "lock", "; ".Join(o.log)), f, o.text()));
                if (e == 0) break;
            }
        }
        foreach (long _ in range(ROOTS != "0" && @out.Count > 0 ? 3 : 0)) {                             // what the register allocator's first other decision calls for
            var (d, q, f, t) = @out[0];
            if (!(0 < d && d < 1 << 20)) break;
            var C = directed(t, va, size, f!);
            var R = C.Count > 0 ? rcbatch.run(new(C.Select(x => ((Val)x.Item2, x.Item2, va, size))), f!) : new();
            var N = sorted(C.Select(x => (dist(R[x.Item2]), x.Item1, x.Item2)));
            if (N.Count == 0 || N[0].Item1 >= d) break;
            @out.Insert(0L, (N[0].Item1, with(q, "root", (q.Get("root", "") + "; " + N[0].Item2).Strip("; ")), f, N[0].Item3));
        }
        var dflt = dict(A.Items.Select(x => (x.k, x.v[0])));
        dflt["root"] = ""; dflt["lock"] = ""; dflt["back"] = "";
        return (@out, size, dflt);
    }

    /// <summary>a register the game saves and never names held `pointer + C` across a call (rcsub): the lifted texts with such a
    /// pointer in front of the ones without, best first</summary>
    // rcread.py:1628
    public static Lst<Low> subs(string addr, Lst<Low> L, long size, Dict<string, string> dflt) {
        if (L.Count == 0 || L[0].r == 0 || rcsub.unused(addr).Count == 0) return L;
        var @new = new Lst<Low>(); var seen = new Set<string>();
        foreach (var v in L)
            if (seen.Count < 2 && !seen.Has(v.t) && v.r < 1 << 20) {
                seen.Add(v.t);
                foreach (var (r, _, k, t) in rcsub.tried(v.t, addr, v.f!, size).Cut(0, 4)) { var q = v.q.Copy(); q["sub"] = k; @new.Add((r, q, v.f, t)); }
                if (any(@new, x => x.r == 0)) break;
            }
        dflt["sub"] = "";
        return sorted(L + @new.Where(x => x.r <= L[0].r).ToLst(), v => v.r);
    }

    // rcread.py:1644
    public static Lst<Lst<string>> L0_flags(string addr) {
        addr = rceh.owner(addr);
        return rclow.cpp(rcbench.flag_sets_of(addr, rccmp.game(int64(addr, 16), rctruth.size_of(addr) ?? throw new TypeError("the size of " + addr + " is not known"))));
    }

    /// <summary>float(x), int(x) of an option: a number or a text</summary>
    static double number(Val v) => v.IsStr ? float64((string)v) : (double)v;
    static long whole(Val v) => v.IsStr ? int64((string)v) : v.IsFloat ? int64((double)v) : (long)v;

    /// <summary>RC_START: "0" the search starts from the lifted texts with the fewest differing rows, "1" also from the one with every choice as proven, "only" from that one alone</summary>
    static readonly string START = env("RC_START", "0");
    // rcread.py:1652
    public static Obj one((string, Obj) x) {
        var (addr, opts) = x;
        double t0 = time();
        var r = new Obj { { "addr", addr } };
        try {
            var (L, size, dflt) = lifted(addr);
            r["size"] = size;
            L = subs(addr, L, size, dflt);
            if (L.Count == 0 || L[0].r >= 1 << 20) {
                r["err"] = L.Count > 0 ? L[0].t.Cut(-200) : "no text";
                r["sec"] = round(time() - t0, 2);
                return r;
            }
            r["low"] = L[0].r;
            long? best = null; Src? src = null; long tried = 0;
            var log = new Lst<(long, long, Lst<string>)>();
            var tops = new Lst<Low>(); var had = new Set<string>();
            foreach (var v in L)                              // the best lifted texts, one per set of rows
                if (!had.Has(v.t) && v.r <= L[0].r + 2) {
                    had.Add(v.t);
                    tops.Add(v);
                }
            var (secs, texts) = (number(opts.Get("secs", 12)), whole(opts.Get("texts", 0)));
            var F = new Dict<string, Low>();                  // the best text of every partition of the frame
            foreach (var v in L) if (v.r <= L[0].r * 1.5 + 6) F.SetDefault(v.q.Get("fit", ""), v);
            var S = tops.Cut(0, whole(opts.Get("tops", 2))).Select(v => (v, s: (Src?)null, lg: new Lst<(long, long, Lst<string>)>())).ToLst();
            bool form(Low v) => v.q.Get("loopix", "") == "0";     // one start with the loops turned back, one with the loops as they stand: the alternatives reach different texts from them
            if (L[0].r != 0 && S.Count > 0 && S.All(x => form(x.v) == form(S[0].v)) && L.FirstOrDefault(v => form(v) != form(S[0].v) && v.r <= L[0].r * 1.5 + 6) is { f: not null } other) {
                if (S.Count > 1) S.Pop();
                S.Add((other, null, new Lst<(long, long, Lst<string>)>()));
            }
            bool ops(Low v) => v.q.Get("ops", "") != "";          // and one with operators of a class, one with loose members (rctriple.ops): the steps for members do not reach a text with operators
            if (L[0].r != 0 && S.Count > 0 && S.All(x => ops(x.v) == ops(S[0].v)) && L.FirstOrDefault(v => ops(v) != ops(S[0].v)) is { f: not null, r: < 1 << 20 } way) {
                if (S.Count > 1) S.Pop();
                S.Add((way, null, new Lst<(long, long, Lst<string>)>()));
            }
            // the text with every open point as the bytes prove it: another choice can have fewer differing rows and still drop something the original has (an argument the callee ignores), and then no step leads to the end
            bool proven(Low v) => v.q.Items.All(q => !dflt.Has(q.k) || q.v == dflt[q.k]);
            if (START != "0" && L[0].r != 0 && L.FirstOrDefault(v => proven(v)) is { f: not null, r: < 1 << 20 } own) { if (START == "only") { S.Clear(); F.Clear(); } if (!S.Any(x => x.v.t == own.t)) S.Add((own, null, new Lst<(long, long, Lst<string>)>())); }
            if (F.Count > 1 && L[0].r != 0) {                 // a short look from each, then on from the two best
                var P = new Lst<(long b, Low v, Src? s, Lst<(long, long, Lst<string>)> lg)>();
                foreach (var v in sorted(F.Values, v => v.r)) {
                    var lg = new Lst<(long, long, Lst<string>)>();
                    var (b, s, n) = search(new Src(v.t), int64(addr, 16), size, v.f!, log: lg, secs: secs / 6, rounds: 2, texts: fdiv(texts, 6));
                    tried += n;
                    P.Add((b, v, s, lg));
                    if (b == 0) break;
                }
                S = sorted(P, p => p.b).Cut(0, 2).Select(p => (p.v, p.s, p.lg)).ToLst();
            }
            var past = new HashSet<string>();
            foreach (var (v, s0, lg) in S) {
                var (b, s, n) = size >= BIG && L[0].r > 0 && texts == 0 ? steep(s0 ?? new Src(v.t), int64(addr, 16), size, v.f!, lg, secs, best ?? 1 << 20) : search(s0 ?? new Src(v.t), int64(addr, 16), size, v.f!, log: lg, secs: secs, texts: texts, past: past);
                tried += n;
                if (best is null || b < best) {
                    (best, src, log) = (b, s, lg);
                    r["flags"] = Val.Of(v.f);
                    r["how"] = Val.Of(new Obj(v.q.Items.Where(q => q.v != dflt[q.k]).Select(q => (q.k, (Val)q.v))));
                }
                if (best == 0) break;
            }
            r["rows"] = best;
            r["log"] = Val.Of(src!.log.Count > 0 ? new Lst<Val> { new Tup(0, best, Val.Of(src.log)) } : new Lst<Val>());
            r["text"] = src.text();
            r["n"] = tried + L.Count;
        }
        catch (rcfn.Unsupported e) { r["unsup"] = e.Message; }
        catch (Exception e) {
            r["bug"] = $"{errname(e)}: {e.Message.Cut(0, 160)}";
            r["tb"] = (e.StackTrace ?? "").Cut(-600);
        }
        r["sec"] = round(time() - t0, 2);
        return r;
    }
    /// <summary>one((address, options)) for a worker process</summary>
    public static object? job(Val q) => one(((string)q[0], q[1].As<Obj>()!));

    /// <summary>the reader on the samples of rcbench, result files in the format of its table</summary>
    // rcread.py:1706
    public static void bench(Lst<string> names, string tag, long procs, Obj o) {
        // from=FILE.jsonl: results of rcread.job made elsewhere (one process with a time limit per function); a function without a line had none in time
        string? from = o.Has("from") ? (string)o.Pop("from", "") : null; var ready = from is null ? new() : lines(from).Select(l => Json.loads(l).As<Obj>()!).ToDict(r => r.Str("addr").ToLowerInvariant(), r => r);
        foreach (string nm in names) {
            string p = path(rcbench.OUT, $"rcbench_{nm}_v14f.jsonl");
            var old = File.Exists(p) ? lines(p).Select(l => Json.loads(l).As<Obj>()!).ToDict(r => r.Str("addr"), r => r) : new();
            double t0 = time(); var c = new Dict<string, long>(); long both = 0;
            using (var f = writer(path(rcbench.OUT, $"rcbench_{nm}_{tag}.jsonl"), crlf: false))
                foreach (var x in from is null ? Pool.map("rcread.job", rcbench.sample(nm).Select(a => (object?)new Tup(a, Val.Of(o))), procs) : rcbench.sample(nm).Select(a => ready.Get(a.ToLowerInvariant()) is { } y ? Val.Of(y) : Val.Of(new Obj([("addr", a), ("bug", "no result within the time limit")])))) {
                    var r = x.As<Obj>()!; string a = r.Str("addr"); var v = old.Get(a) ?? new();
                    long z = on(r.Get("size")) ? r.Long("size") : on(v.Get("size")) ? v.Long("size") : rctruth.size_of(a) ?? 0;
                    string st = v.Get("status") == "thunk" ? "thunk" : r.Has("unsup") || r.Has("bug") ? "unsupported" : r.Has("err") ? "nobuild" : "ok";
                    var q = new Obj {
                        { "addr", a }, { "size", z }, { "n", on(v.Get("n")) ? v["n"] : rccmp.game(int64(a, 16), z).Count }, { "flags", " ".Join((r.Get("flags").As<Lst<Val>>() ?? []).Select(w => (string)w)) },
                        { "tried", r.Get("n", 0) }, { "compile_errors", 0 }, { "status", st }, { "first_rows", r.Get("low") }, { "best_rows", r.Get("rows") },
                        { "best_label", "rcread" }, { "sec", r.Get("sec") }, { "how", r.Get("how") }, { "log", r.Get("log") }, { "text", r.Get("text") },
                        { "why", on(r.Get("unsup")) ? r["unsup"] : on(r.Get("bug")) ? r["bug"] : r.Get("err") } };
                    f.Write(Json.dumps(q) + "\n");
                    f.Flush();
                    bool exact = st == "ok" && q["best_rows"] == 0, was = v.Get("status") == "ok" && v.Get("best_rows") == 0;
                    c[st] = c.Get(st, 0) + 1;
                    c["exact"] = c.Get("exact", 0) + (exact ? 1 : 0);
                    c["old exact"] = c.Get("old exact", 0) + (was ? 1 : 0);
                    both += was || exact ? 1 : 0;
                }
            print(nm, c, "one of the two readers", both, Fmt.F("%.0f s", time() - t0));
        }
    }

    // rcread.py:1737
    public static void main(Lst<string> argv) {
        var (A, o) = rclow.args(argv.Cut(1));
        if (argv[0] == "bench") { string t = (string)o.Pop("tag", "new"); long n = whole(o.Pop("procs", 2)); bench(A, t, n, o); return; }
        if (argv[0] == "show")
            foreach (string a in A) {
                var r = one((a, o));
                print(r.StrOr("text", ""));
                print(new Obj(r.Items.Where(x => x.k != "text")));
            }
        else if (argv[0] == "rt") {
            string tag = (string)o.Pop("tag", "read"); long procs = whole(o.Pop("procs", 2));
            using var f = writer(rcpath.in_project($"runs/low/{tag}.jsonl"));
            double t0 = time(); var tot = new Dict<string, long>();
            foreach (string nm in A) {
                var c = new Dict<string, long> { { "n", 0 }, { "low", 0 }, { "exact", 0 } };
                foreach (var x in Pool.map("rcread.job", rcprint.sample(nm).Cut(0, whole(o.Get("n", 9999))).Select(a => (object?)new Tup(a, Val.Of(o))), procs)) {
                    var r = x.As<Obj>()!;
                    r["s"] = nm;
                    f.WriteLine(Json.dumps(r));
                    f.Flush();
                    c["n"]++;
                    c["low"] += r.Get("low") == 0 ? 1 : 0;
                    c["exact"] += r.Get("rows") == 0 ? 1 : 0;
                    foreach (string k in new[] { "unsup", "bug", "err" }) c[k] = c.Get(k, 0) + (r.Has(k) ? 1 : 0);
                }
                print(nm, c, Fmt.F("%.0f s", time() - t0));
                foreach (var (k, v) in c.Items) tot[k] = tot.Get(k, 0) + v;
            }
            print("total", tot);
        }
    }
}
