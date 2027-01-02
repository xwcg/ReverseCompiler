using Fail = rcdtor.Fail;
using Flag = rcdtor.Flag;
using Made = (string? w, (string k, string name, Lst<string> A, string target, string f) c, long p, Lst<string> T);
using Out = rcdtor.Out;
using Region = rcdtor.Region;
using State = rcobj.State;

/// <summary>rcscope: local objects, temporaries and results whose destructor the inliner has put into the main path (part of rcobj.Raise)
/// 
/// What the tables give:    the state of an object, and in its cleanup code the function that destroys it (the out-of-line copy)
/// What the main path has:  the copy of that function's body at the end of the scope and at every way out of it (rcdtor finds it)
/// 
///   dtor     a local object: declaration, end of its block; `w = f(&amp;v, ..); .. w ..`: the address of a temporary is the value of the
///            call that builds it, that of a named object is computed again
///   result   an object returned by value: complete where its flag is set (mark FUN_e801); what stands in front of the flag builds it,
///            what stands behind it uses it under a name
///   ghost    a state is in the tables only when it held a call that may throw at the start of the optimizer (EhSyncWalk): a state
///            without one held the call of a destructor that was folded later
///   part     two states of one place side by side: a member at the start of the object is complete, then the object
///   hidden   a value stored and read back, or stored twice, while the result is built: a member was complete in between
///   param    a class parameter: its state is entered first, the cell of the cleanup code is its home, the function destroys it
///   vnew     `new (p) C(args);` at the end of a function without a value; the null value of new set in front of the test
/// 
/// Every rule is switched off by the environment variable RCOBJ_&lt;rule>=0.</summary>
public static partial class rcscope {
    public static readonly Rx NAME = re.compile(@"\b[av]\d+\b");
    public const string CAST = @"(?:\((?:s8|P)\))";

    // rcscope.py:30
    public static bool word(string w, string tx) => re.compile($@"\b{w}\b").Has(tx);

    public static readonly Rx HEAD = re.compile(@"\((?:x\d+_)?FUN_(e[0-9a-f]{3}\((?:[^()]|\([^()]*\))*\)), ");

    /// <summary>marks inside of a condition as statements: in front of an `if`; for a loop in front of it and at the end of its body</summary>
    // rcscope.py:37
    public static Lst<Nd> settle(Lst<Nd> L) {
        Lst<Nd> @out = [];
        foreach (var q in L) {
            if (!q.block) {
                @out.Add(q);
                continue;
            }
            var n = new Nd(q.h, settle(q.b!), q.e is null ? null : settle(q.e), q.z!);
            var m = HEAD.search(n.h);
            if (m is not null && n.h.StartsWith("while (", "if (")) {
                n.h = n.h.Cut(0, m.start() + 1) + n.h.Cut(m.end());
                @out.Add($"FUN_{m.g(1)};");
                if (n.h.StartsWith("while (")) n.b = n.b! + new Lst<Nd> { $"FUN_{m.g(1)};" };
            }
            m = HEAD.search(n.z ?? "");
            if (m is not null) {
                n.z = n.z!.Cut(0, m.start() + 1) + n.z!.Cut(m.end());
                n.b = n.b! + new Lst<Nd> { $"FUN_{m.g(1)};" };
            }
            @out.Add(n);
        }
        return @out;
    }

    /// <summary>the parts of a text whose return value was only left over in the register, as a function without a value; None: it has none</summary>
    // rcscope.py:59
    public static (Lst<string>, string, Lst<string>, Lst<string>, Lst<string>)? novalue((Lst<string>, string, Lst<string>, Lst<string>, Lst<string>) w, bool call = false) {
        var (head, ret, par, decl, B) = w;
        if (ret == "void" || !any(B, x => re.match($@"^return (?:{CAST})*v\d+;$", x) is not null || call && x.StartsWith("return ") && on(rcdtor.calls(x.Cut(7, -1), new())))) return null;
        var L = rcalt.lines(rcdtor.voided(rcdtor.voided(rcalt.parse(B))));      // (twice: without the last return an `if` is the end of the function)
        var dead = decl.Where(d => on(NAME.findall(d))).Select(d => NAME.findall(d)[-1]).Where(v => !word(v, re.sub($@"(?m)^{v} = ", "", "\n".Join(L)))).ToLst();
        Lst<string> @out = [];
        foreach (string q in L) {
            string x = q;
            var m = re.match(@"^(v\d+) = (.*);$", x);
            if (m is not null && dead.Contains(m.g(1))) x = on(rcdtor.calls(m.g(2), new())) ? re.sub(@"^(?:\((?:[suf][1248]|P)\))+", "", m.g(2)) + ";" : "";
            @out.Add(x);
        }
        return (head, "void", par, decl.Where(d => !on(NAME.findall(d)) || !dead.Contains(NAME.findall(d)[-1])).ToLst(), @out.Where(x => on(x)).ToLst());
    }

    /// <summary>parameters that are classes of one pointer (iterators): the function fills their home in front of its prologue although no piece
    /// reads it, because such an object is not taken into a register for the whole function where an exception may pass</summary>
    // rcscope.py:77
    public static string classes(string text, long va) {
        if (!rcdtor.on("classes") || !on(rceh.info(va)?.tries)) return text;    // (without a try block it can be a spilled parameter)
        var c = rceh.cells(va);
        var H = sorted(set(rceh.homes(va)) - set(c.Item1) - set(c.Item2));
        long i = text.Find("rt_fn(", text.RFind("\n", 0, text.Find("\n{")));
        if (!on(H) || i < 0) return text;
        long j = rcdtor.close(text, i + 5);
        string head = text.Cut(null, i), par = text.Cut(i, j), body = text.Cut(j);
        long k = head.RFind("\n") + 1;
        var N = H.Select(o => $"a{fdiv(o, 8) - 1}").ToLst();
        var W = N.Where(a => re.search($@"(?m)^\s*{a} = ", body) is not null).ToLst();       // stepped by the function, and the end of the range it is compared with
        W += N.Where(a => !W.Contains(a) && any(W, w => any(new[] { (a, w), (w, a) }, q => re.search($@"\b{q.Item1}\b\)? ?[!=<>]=? ?(?:\(\w+\))*{q.Item2}\b", body) is not null))).ToLst();
        foreach (long o in H) {
            string a = $"a{fdiv(o, 8) - 1}";
            if (!W.Contains(a)) continue;
            var m = re.search($@"\b(\w+) {a}\b", par);
            if (m is null || body.Takes(a) || m.g(1) is not ("s8" or "u8" or "P")) continue;
            par = par.Replace(m.g(0), $"It{fdiv(o, 8) - 1}_ {a}");
            head = head.Cut(null, k) + F("struct It%d_ { %s p; };\n", fdiv(o, 8) - 1, m.g(1)) + head.Cut(k);
            k = head.RFind("\n") + 1;
            body = re.sub($@"\b{a}\b", a + ".p", body);
        }
        return head + par + body;
    }

    /// <summary>a cast to an address at the start, once or more</summary>
    internal const string CASTS = $"^(?:{CAST})+";
    /// <summary>the name an `extern` line, a struct or a union declares</summary>
    internal static readonly Rx EXTERN = re.compile(@"\b((?:x\d+_)?((?:FUN|DAT)_[0-9a-f]+))\b"), RECORD = re.compile(@"^(?:struct|union) ((\w+))\b");
    /// <summary>the last variable a text names, null when there is none</summary>
    internal static string? last(string tx) => NAME.findall(tx) is var V && on(V) ? V[-1] : null;
    /// <summary>`(a, b)`, nothing when there are none</summary>
    internal static string args(Lst<string> A) => on(A) ? $"({", ".Join(A)})" : "";
    internal static string args(string a) => on(a) ? $"({a})" : "";
    /// <summary>` : a, b`, nothing when there are none</summary>
    internal static string inits(Lst<string> init) => on(init) ? " : " + ", ".Join(init) : "";
    /// <summary>the parameters and arguments of a body put to those of its class, each once</summary>
    internal static void more(Lst<string> par, Lst<string> args, Lst<string> bp, Lst<string> ba) {
        foreach (var (x, v) in zip(bp, ba))
            if (!args.Contains(v)) {
                args.Add(v);
                par.Add(x);
            }
    }
    /// <summary>the statements without the marks of ways out</summary>
    internal static Lst<Nd> stay(IEnumerable<Nd> L) => L.Where(n => n is not Out).ToLst();
    /// <summary>the call that built an object (callof) as it lies in a value</summary>
    internal static Made made(Val data) {
        var q = (Tup)data; var c = (Tup)q[1];
        return (q[0].Obj as string, ((string)c[0], (string)c[1], c[2].As<Lst<string>>()!, (string)c[3], (string)c[4]), (long)q[2], q[3].As<Lst<string>>()!);
    }

    public static readonly Rx MOVE = re.compile($@"^([av]\d+) = (?:{CAST})*([av]\d+);$");
    public static readonly Rx SET = re.compile(@"(?m)^([av]\d+) = ");
    static readonly Rx JUMPS = re.compile(@"^(?:return|break|continue|goto)\b"), LOOSE = re.compile(@"\b(?:break|continue|goto)\b");

    /// <summary>a tree without the moves that give a variable the value it has: the register allocator had split it (`v = a` in front of a call,
    /// `a = v` behind it)</summary>
    // rcscope.py:111
    public static Lst<Nd> halves(Lst<Nd> L) {
        static Set<(string, string)> kill(Set<(string, string)> E, string x) => new(E.Where(p => p.Item1 != x && p.Item2 != x));

        static Set<string> low(Lst<Nd> L) {
            Set<string> r = [];
            foreach (var n in L) {
                if (n.line) r.Update(SET.findall(n.h));
                else if (n is Region q) r.Update(low(q.L));
                else if (n.block) r.Update(low(n.b!) | low(n.e ?? []));
            }
            return r;
        }

        static (Lst<Nd>, Set<(string, string)>) go(Lst<Nd> L, Set<(string, string)> E) {
            Lst<Nd> @out = [];
            foreach (var n in L) {
                if (n.line) {
                    var m = MOVE.match(n.h);
                    if (m is not null) {
                        string x = m.g(1), y = m.g(2);
                        if (x == y || E.Has((x, y))) continue;
                        var Q = set(E.Where(p => p.Item1 == y || p.Item2 == y).SelectMany(p => new[] { p.Item1, p.Item2 })) - new Set<string> { x } | new Set<string> { y };
                        E = kill(E, x) | Q.Select(q => ValueTuple.Create(x, q)).ToSet() | Q.Select(q => ValueTuple.Create(q, x)).ToSet();
                    }
                    else {
                        foreach (string x in SET.findall(n.h)) E = kill(E, x);
                        if (n.h.Contains('&')) foreach (string x in re.findall(@"&([av]\d+)\b", n.h)) E = kill(E, x);
                    }
                    @out.Add(n);
                }
                else if (n is Region r) {
                    var q = new Region(r.k, r.at) { anew = r.anew };
                    (q.L, E) = go(r.L, E);
                    @out.Add(q);
                }
                else if (n.block && n.h.StartsWith("if (")) {
                    var (a, A) = go(n.b!, E);
                    (Lst<Nd>? b, var B) = n.e is not null ? go(n.e, E) : (null, E);
                    if (on(a) && JUMPS.Is(a[-1].ToString())) A = B;
                    else if (on(b) && JUMPS.Is(b[-1].ToString())) B = A;
                    @out.Add(new Nd(n.h, a, b, n.z!));
                    E = A & B;
                }
                else if (n.block) {
                    var W = E;
                    Lst<Nd> a; Set<(string, string)> A;
                    while (true) {
                        (a, A) = go(n.b!, W);
                        A = A & W;
                        if (A == W) break;
                        W = A;
                    }
                    (a, A) = go(n.b!, W);
                    var b = n.e is not null ? go(n.e, W).Item1 : null;
                    @out.Add(new Nd(n.h, a, b, n.z!));
                    if (any(n.b!, z => LOOSE.Has(z.ToString())) || n.e is not null) foreach (string x in low([n])) A = kill(A, x);
                    E = A;
                }
                else @out.Add(n);
            }
            return (@out, E);
        }
        if (any(L, n => n.line && re.match(@"^(?:L\w+:|goto )", n.h) is not null)) return L;
        return go(L, []).Item1;
    }

    /// <summary>the same, asked for what runs behind a scope: the text of a loop around it holds the scope itself, with the variable set anew (option RCOBJ_wanted)</summary>
    public static bool wanted(string v, string text) => rcdtor.on("wanted") ? alive(v, text) : word(v, text);

    /// <summary>is the value the variable has in front of these lines read in them?</summary>
    // rcscope.py:175
    public static bool alive(string v, string text) {
        var R = re.compile($@"\b{v}\b");
        if (!R.Has(text)) return false;
        Lst<Nd> T;
        try { T = rcalt.parse(text.SplitBy("\n").Where(x => on(x.Strip())).Select(x => x.Strip()).ToLst()); }
        catch (Exception) { return true; }                    // not a whole block

        bool? go(Lst<Nd> L) {                                 // True: read first, False: set first or the function ends, None: not touched
            foreach (var n in L) {
                if (n.line) {
                    if (re.match(@"^(?:goto|break|continue)\b|^L\w+:", n.h) is not null) return true;
                    var m = re.match($@"^{v} = (.*)$", n.h);
                    if (m is not null && !R.Has(m.g(1))) return false;
                    if (R.Has(n.h)) return true;
                    if (n.h.StartsWith("return")) return false;
                }
                else if (n.block) {
                    if (R.Has(n.h)) return true;
                    bool? a = go(n.b!), b = n.e is not null ? go(n.e) : null;
                    if (a == true || b == true || R.Has(n.z ?? "")) return true;
                    if (a == false && (b == false || n.h.StartsWith("do"))) return false;
                }
            }
            return null;
        }
        return on(go(T));
    }
}
public static partial class rcobj {
    // rcscope.py:209
    public partial class Raise {
        /// <summary>the text around the object that is being written; null: no object was looked at yet</summary>
        public string? behind;
        /// <summary>name of the class the function returns</summary>
        public string? rclass;
        /// <summary>{frame cell a handler reads: the variable of its own that stands for it}</summary>
        public Dict<long, string> kept = null!;

        /// <summary>f(); what it declared is taken back when it fails</summary>
        // rcscope.py:210
        public T attempt<T>(Func<T> f) {
            var old = (structs.Count, n, used: used.Copy(), head: head.Copy(), @void, gone: gone.Copy());
            try { return f(); }
            catch (Fail) {
                structs.DelCut(old.Count);
                (n, used, head, @void, gone) = (old.n, old.used, old.head, old.@void, old.gone);
                throw;
            }
        }

        /// <summary>declarations that are not needed any more</summary>
        // rcscope.py:220
        public void drop(params string[] names) {
            foreach (string v in names) used.Update(decl.Where(d => re.search($@"\b{v}(?:\[\d+\])?;$", d) is not null).ToLst());
        }

        // ---- new as a statement
        /// <summary>`new (p) C(args);` as the last statement of a function without a value: p and the constructor's value are left over in the
        /// return register, so the text reads v = p; if (p != 0) v = C(..); return v;  -> the region without v at L[i - 1]</summary>
        // rcscope.py:226
        public bool voidnew(Lst<Nd> L, long i) {
            var r = (Region)L[i];
            var t = r.L.FirstOrDefault(n => n.block && COND.match(n.h) is not null);
            var m = L[i - 1].line ? re.match($@"^(v\d+) = {rcscope.CAST}?([av]\d+);$", L[i - 1].h) : null;
            if (t is null || m is null || Py.on(t.e) || L.Count != i + 2 || !L[i + 1].line || re.match($@"^return (?:{rcscope.CAST})*{m[1]};$", L[i + 1].h) is null) return false;
            string w = m.g(1), p = COND.match(t.h)!.g(1);
            if (!(p == w || p == m.g(2)) || !Py.on(t.b) || !t.b[-1].line || !t.b[-1].h.StartsWith(w + " = ")) return false;
            string last = t.b[-1].h.Cut(w.Length + 3);
            if (CALL.match(last) is null || rcscope.word("return", flat(t.b))) return false;
            var q = new Region(r.k, r.at) { anew = r.anew };
            var z = (t.b.Cut(null, -1) + new Lst<Nd> { last }).Select(x => x.line ? new Nd(re.sub($@"\b{w}\b", m.g(2), x.h)) : x).ToLst();
            q.L = r.L.Select(n => !ReferenceEquals(n, t) ? n : new Nd(re.sub($@"\b{w}\b", m.g(2), t.h), z, null, "}")).ToLst();
            L.SetCut(i - 1, null, [q]);
            @void = true;
            return true;
        }

        /// <summary>v = 0; .. if (p != 0) { .. v = C(p, ..); }: the null value of a new expression, set in front of the test -> its other arm</summary>
        // rcscope.py:248
        public bool prenull(Lst<Nd> L, long i, string later) {
            var r = (Region)L[i];
            var t = r.L.FirstOrDefault(n => n.block && COND.match(n.h) is not null);
            var m = t is not null && !Py.on(t.e) && Py.on(t.b) && t.b[-1].line ? re.match(@"^(v\d+) = ", t.b[-1].h) : null;
            if (m is null) return false;
            string w = m.g(1);
            long j = next(range(i - 1, -1, -1).Where(j => rcscope.word(w, flat([L[j]]))), -1);
            if (j < 0 || !L[j].line || re.match($@"^{w} = (?:\((?:s8|P)\))?0i64;$", L[j].h) is null ||
                !rcscope.word(w, flat(L.Cut(i + 1)) + "\n" + later) || rcscope.word(w, flat(r.L.Where(n => !ReferenceEquals(n, t)).ToLst() + t!.b!.Cut(null, -1)) + t.h)) return false;
            var q = new Region(r.k, r.at) { anew = r.anew };
            q.L = r.L.Select(n => !ReferenceEquals(n, t) ? n : new Nd(t.h, t.b!, [L[j]], "}")).ToLst();
            L[i] = q;
            L.Del(j);
            return true;
        }

        public static readonly Rx NEW = re.compile(@"^(v\d+) = (\(\w+\)new \(.*\));$");

        /// <summary>v = new (p) C(..); f(&amp;T(v)): the new expression is the argument of the temporary: its cells for the cleanup code live as
        /// long as the full expression and share no place with the temporary</summary>
        // rcscope.py:268
        public Lst<Nd> nested(Lst<Nd> L) {
            Lst<Nd> @out = [];
            foreach (var x in L) {
                var n = x;
                if (n.block) n = new Nd(n.h, nested(n.b!), n.e is null ? null : nested(n.e), n.z!);
                var m = n.line && Py.on(@out) && @out[-1].line ? NEW.match(@out[-1].h) : null;
                if (m is not null && re.search($@"\bO\d+_\w*\({m[1]}\)", n.h) is not null && re.findall($@"\b{m[1]}\b", flat(L)).Count == 2) {
                    n = new Nd(re.sub($@"\b(O\d+_\w*\(){m[1]}\)", q => q.g(1) + m.g(2) + ")", n.h));
                    @out.Pop();
                }
                @out.Add(n);
            }
            return @out;
        }

        readonly Dict<Id, string> _named = new();
        /// <summary>objects of a class without fields: the cleanup code passes the address of a place nothing in the function reads or writes, and the copy of the destructor in the main path does not
        /// use it either (`struct Scope { Scope(const char* n) { start(n); } ~Scope() { stop(); } };`).  The place exists because the call of the destructor in the cleanup code takes its address
        /// (option RCOBJ_nofield)</summary>
        readonly Set<string> _bare = [];
        /// <summary>objects whose scopes do not overlap lie in one place of the frame: StackPack::colorElemental 10052ec0 puts a variable into the last colour that holds none it conflicts with
        /// (and that is at least half as big), so two temporaries of one class get the same cell.  States with the same cell are different objects: from the statement that builds it on, each
        /// one behind the first gets a name of its own (option RCOBJ_share)</summary>
        public Lst<Nd> parted(Lst<Nd> L) {
            if (!rcdtor.on("share")) return L;
            var K = once(regs(L).Select(r => r.k)).Where(k => S[k].kind == "obj" && S[k].cell.IsInt).ToLst();
            foreach (var g in K.GroupBy(k => (long)S[k].cell).Where(g => g.Count() > 1).ToLst()) {
                string v;
                try { v = this.var(S[g.First()]); } catch (Fail) { continue; }
                foreach (long k in g.Skip(1).Reverse()) {
                    if (regs(L).Count(r => r.k == k) != 1) continue;
                    string w = $"v{700 + _named.Count}";
                    if (part(L, k, v, w) is not { } M) continue;
                    L = M; _named[new Id(S[k])] = w; type[w] = type[v]; frame[w] = frame[v];
                    string d = decl.FirstOrDefault(y => re.search($@"\b{v}(?:\[\d+\])?;$", y) is not null) ?? $"{type[v]} {v};";
                    decl = decl + new Lst<string> { re.sub($@"\b{v}\b", w, d) };
                }
            }
            if (rcdtor.on("cell")) foreach (long k in K) {
                if (_named.Has(new Id(S[k])) || regs(L).Count(r => r.k == k) != 1) continue;
                string v, w = $"v{700 + _named.Count}", u = $"v{800 + _named.Count}";
                try { v = this.var(S[k]); } catch (Fail) { continue; }
                if (!type.Has(v) || !frame.Has(v) || extent(L, k, v, w, u) is not { } M || !rcscope.word(v, flat(M)) && !rcscope.word(u, flat(M))) continue;
                L = M; _named[new Id(S[k])] = w;
                string d = decl.FirstOrDefault(y => re.search($@"\b{v}(?:\[\d+\])?;$", y) is not null) ?? $"{type[v]} {v};";
                foreach (string x in new[] { w, u }) if (rcscope.word(x, flat(M))) { type[x] = type[v]; frame[x] = frame[v]; decl = decl + new Lst<string> { re.sub($@"\b{v}\b", x, d) }; }
                L = plainer(plainer(L, v), u); _shared.Add(v); _shared.Add(u);
            }
            return L;
        }
        /// <summary>variables that share their place with an object</summary>
        readonly Lst<string> _shared = [];
        /// <summary>the declaration of v in the smallest block that holds its uses: a variable whose address is taken lives from its first definition to the end of its scope
        /// (StackPack::ComputeLiveOnDef 100d3980), so only variables of blocks that lie apart get one place</summary>
        (Lst<string>, Lst<string>) inblock(Lst<string> D, Lst<string> B, string v) {
            var U = range(B.Count).Where(i => rcscope.word(v, B[(int)i])).ToLst(); string? d = D.FirstOrDefault(y => re.search($@"\b{v};$", y) is not null);
            if (d is null || U.Count == 0) return (D, B);
            if (re.search($@"\b{v}\b", B[U[0]]) is not { } f || !B[U[0]].Cut(0, f.start()).EndsWith("&") && re.match($@"^{v}(?:\.\w+)* = ", B[U[0]]) is null) return (D, B);     // read before it is written
            Lst<(long a, long b)> blocks = []; Lst<long> up = [];
            for (long i = 0; i < B.Count; i++) {
                if (B[i].StartsWith("}")) blocks.Add((up.Pop(), i));
                if (B[i].EndsWith("{")) up.Add(i);
            }
            var (lo, hi) = blocks.Where(q => q.a < U[0] && q.b > U[-1]).OrderBy(q => q.b - q.a).Append((-1L, (long)B.Count)).First();
            long a = -1, b = -1;
            for (long i = lo + 1; i < hi; ) {                                 // the statements of this block, one after the other
                long e = i;
                while (B[e].EndsWith("{")) e = blocks.First(q => q.a == e).b;
                if (a < 0 && U.Any(u => i <= u && u <= e)) a = i;
                if (U[-1] <= e) { b = e; break; }
                i = e + 1;
            }
            if (a < 0 || b < 0 || a == lo + 1 && b == hi - 1 && lo < 0) return (D, B);
            string rest = "\n".Join(B.Cut(0, a) + B.Cut(b + 1));
            if (B.Cut(a, b + 1).Any(x => re.match(@"^[A-Z]\w* (\w+)[;(]", x) is { } m && rcscope.word(m.g(1), rest) || re.match(@"^\w+:", x) is not null)) return (D, B);
            return (D.Where(y => y != d).ToLst(), B.Cut(0, a) + new Lst<string> { "{", d } + B.Cut(a, b + 1) + new Lst<string> { "}" } + B.Cut(b + 1));
        }
        /// <summary>a variable declared as a struct for the object that shares its place, of which only the first member is used: that member alone</summary>
        Lst<Nd> plainer(Lst<Nd> L, string x) {
            string tx = flat(L);
            if (!type.TryGet(x, out string t) || !t.StartsWith("U_") || re.search($@"(?<!\(s8\)&)\b{x}\b(?!\.o0\b)", tx) is not null || !tx.Contains(x + ".o0")) return L;
            if (re.search($@"(?m)^struct {t} \{{ (\w+) o0;", "\n".Join(head)) is not { } m || re.match(@"[suf]([1248])$", m.g(1)) is not { } z) return L;
            type[x] = m.g(1); if (frame.Has(x)) frame[x] = (frame[x].Item1, int64(z.g(1)));
            decl = decl.Select(d => d == $"{t} {x};" ? $"{m.g(1)} {x};" : d).ToLst();
            return each(L, h => re.sub($@"\b{x}\.o0\b", x, h));
        }
        /// <summary>a value the call L[b] gets by its address (`exception("..")`, whose parameter is a reference to the pointer) is a temporary of the same call: its start value belongs to the constructor as
        /// well.  The index of the first of these statements in front of the call, -1 when one of the values is set further up</summary>
        int starts(Lst<Nd> L, int b, string v) {
            var A = set(re.findall(@"&(v\d+)\b", L[b].h)); A.Discard(v); int c = b;
            while (c > 0 && L[c - 1].line && A.Any(x => L[c - 1].h.StartsWith(x + " = "))) c--;
            return A.Any(x => flat(L.Cut(null, c)).Contains(x + " = ") && !L.Cut(c, b).Any(n => n.h.StartsWith(x + " = "))) ? -1 : c;
        }
        /// <summary>the constructor of a derived class: the call of the base's constructor for the place v in front of the stores L[b .. i), the first of which is the address of the class's own table.  The
        /// index of that call, b without one (option RCOBJ_based)</summary>
        int based(Lst<Nd> L, int b, int i, string v) {
            if (b == 0 || b == i || !rcdtor.on("based") || !L[b - 1].line) return b;
            if (!L.Cut(b, i).Any(n => re.match($@"^(?:{v}(?:\.o0)? = |\*\(s8\*\)\(?\(s8\)&{v}\)? = )\(s8\)&?DAT_", n.h) is not null)) return b;
            if (re.match($@"^(?:v\d+ = )?(?:\(\w+\))?(?:x\d+_)?FUN_[0-9a-f]+\((?:\(s8\))?&{v}[,)]", L[b - 1].h) is null) return b;
            return starts(L, b - 1, v) is var c && c >= 0 ? c : b;
        }
        /// <summary>the same for an object and other variables in one place (StackPack::colorElemental 10052ec0 asks for the lifetimes and the size only, not for the kind): the list with w for v from
        /// the statement that builds the object of region k to the call of its destructor behind the region, or to the end of the list where the destructor is expanded; behind it u stands for v (the object has overwritten what was there); null: nothing builds v
        /// there (option RCOBJ_cell)</summary>
        Lst<Nd>? extent(Lst<Nd> L, long k, string v, string w, string u) {
            for (int i = 0; i < L.Count; i++) {
                var n = L[i];
                if (n is Region q && q.k == k) {
                    int b = i, e = L.Count;
                    if (b > 0 && L[b - 1].line && re.search($@"\w\((?:.*, )?(?:\(s8\))?&{v}[,)]", L[b - 1].h) is not null) b--;
                    else while (b > 0 && L[b - 1].line && re.match($@"^(?:{v}(?:\.\w+)* = |\*\(\w+\*\)\(?\(s8\)&{v}\b)", L[b - 1].h) is not null) b--;
                    b = based(L, b, i, v);
                    if (b == i) return null;
                    for (int j = b - 1; j >= 0 && (L[j].line || L[j].block && !rcscope.word(v, flat([L[j]])) && rcdtor.on("past")); j--)              // a store in front of it that nothing reads is the object's as well: to another variable it would be dead
                        if (L[j].line && rcscope.word(v, L[j].h)) { if (re.match($@"^{v}(?:\.\w+)* = ", L[j].h) is null || re.search($@"\b{v}\b", L[j].h.Cut(L[j].h.Index(" = "))) is not null) break; b = j; }
                    if (S[k].call is { } D && i + 1 < L.Count && L[i + 1].line && re.match($@"^(?:return )?\(*(?:\w+\(\*\)\([^()]*\)\))?(?:\w+_)?FUN_{D.Cut(2)}\)?\(\(s8\)&{v}\);$", L[i + 1].h) is not null) e = i + 2;
                    return L.Cut(null, b) + each(L.Cut(b, e), t => re.sub($@"\b{v}\b", w, t)) + each(L.Cut(e), t => re.sub($@"\b{v}\b", u, t));
                }
                if (n is Region r && extent(r.L, k, v, w, u) is { } a) return L.Cut(null, i) + new Lst<Nd> { new Region(r.k, r.at) { anew = r.anew, L = a } } + L.Cut(i + 1);
                if (n.block && extent(n.b!, k, v, w, u) is { } c) return L.Cut(null, i) + new Lst<Nd> { new Nd(n.h, c, n.e, n.z!) } + L.Cut(i + 1);
                if (n.block && n.e is not null && extent(n.e, k, v, w, u) is { } d) return L.Cut(null, i) + new Lst<Nd> { new Nd(n.h, n.b!, d, n.z!) } + L.Cut(i + 1);
            }
            return null;
        }
        /// <summary>the list with w for v from the statements that build the object of region k to the end of the list it stands in; null: nothing in front of it builds v</summary>
        Lst<Nd>? part(Lst<Nd> L, long k, string v, string w) {
            for (int i = 0; i < L.Count; i++) {
                var n = L[i];
                if (n is Region q && q.k == k) {
                    int b = i;
                    if (b > 0 && L[b - 1].line && re.search($@"\w\((?:.*, )?(?:\(s8\))?&{v}[,)]", L[b - 1].h) is not null) b--;
                    else while (b > 0 && L[b - 1].line && re.match($@"^(?:{v}(?:\.\w+)* = |\*\(\w+\*\)\(?\(s8\)&{v}\b)", L[b - 1].h) is not null) b--;
                    b = based(L, b, i, v);
                    if (b == i) return null;
                    return L.Cut(null, b) + each(L.Cut(b), t => re.sub($@"\b{v}\b", w, t));
                }
                if (n is Region r && part(r.L, k, v, w) is { } a) return L.Cut(null, i) + new Lst<Nd> { new Region(r.k, r.at) { anew = r.anew, L = a } } + L.Cut(i + 1);
                if (n.block && part(n.b!, k, v, w) is { } c) return L.Cut(null, i) + new Lst<Nd> { new Nd(n.h, c, n.e, n.z!) } + L.Cut(i + 1);
                if (n.block && n.e is not null && part(n.e, k, v, w) is { } d) return L.Cut(null, i) + new Lst<Nd> { new Nd(n.h, n.b!, d, n.z!) } + L.Cut(i + 1);
            }
            return null;
        }

        // ---- the class of an object from its lifted destructor
        // rcscope.py:283
        public string var(State s) {
            string? v = null;
            if (_named.TryGet(new Id(s), out string own)) return own;
            foreach (var (x, (o, z)) in frame.Items)
                if (o <= s.cell && s.cell < o + z) {
                    v = x;
                    break;
                }
            if (v is null && rcdtor.on("nofield") && s.kind == "obj" && s.cell.IsInt && (long)s.cell < 0) {
                v = $"v{800 + _bare.Count}"; _bare.Add(v); _named[new Id(s)] = v; type[v] = "s1"; frame[v] = ((long)s.cell, 1); decl = decl + new Lst<string> { $"s1 {v};" };
                return v;
            }
            if (v is null || s.cell != frame[v].Item1 || (type.Get(v) is string t && t != "" ? t : "{").Contains('{')) {
                if (env("RCOBJ_SAY") == "1") print(F("noname: cell %s call %s v %s type %s | %s", s.cell, s.call, v ?? "-", v is null ? "-" : type.Get(v), "; ".Join(frame.Items.Select(x => F("%s:%s+%s", x.k, x.v.Item1, x.v.Item2)))));
                throw new Fail("object without a name");
            }
            return v;
        }

        /// <summary>the body the copies of the destructor of state s have: lifted from the function the cleanup code calls; or "call"</summary>
        // rcscope.py:289
        public Val lifted(State s) {
            var B = swap.Get(new Id(s));
            if (B.IsNone) B = re.match("^0x[0-9a-f]+$", s.call ?? "") is not null ? Val.Of(rcdtor.body(s.call!, _named.TryGet(new Id(s), out string own) && _bare.Has(own))) : default;
            if (B == "asis") return B;
            if (B.IsNone || B != "call" && Py.on(B.As<rcdtor.Body>()!.why)) throw new Fail("body of the destructor");
            return B;
        }

        /// <summary>bodies to look for behind the state: the lifted one, a call of it, the lifted one with calls the main path still has</summary>
        // rcscope.py:298
        public IEnumerable<Val> variants(State s, Lst<Nd> L) {
            Val V = default; Fail? none = null;
            try { V = lifted(s); }
            catch (Fail e) { none = e; }
            if (none is not null) {
                yield return "call";
                throw none;
            }
            yield return V;
            yield return "call";
            var B = V.As<rcdtor.Body>() ?? throw new AttributeError("'str' object has no attribute 'cls'");
            if (Py.on(B.cls)) yield break;
            var q = B.drop();
            if (q is not null) yield return Val.Of(q);
            var own = rcdtor.calls(rcdtor.text(B.flat), B.slot).Select(c => c.Item2).ToSet();
            foreach (string c in once(rcdtor.calls(flat(L), new()).Where(c => c.Item1 == "c" && c.Item3.Count == 1).Select(c => c.Item2))) {
                var F = !own.Has(c) ? rcdtor.body("0x" + c.Cut(4)) : null;
                q = F is not null ? B.back(F) : null;
                if (q is not null) yield return Val.Of(q);
            }
        }

        /// <summary>the copy of the destructor at the start of L</summary>
        // rcscope.py:319
        public rcdtor.Found? copy(Val B, State s, Lst<Nd> L, string v, Dict<long, string> last, string later) {
            if (B == "asis") return asis(s, L, v, later);
            if (B != "call") return B.As<rcdtor.Body>()!.match(L, v, head + structs, last, later);
            var m = Py.on(L) && L[0].line ? re.match($@"^(return )?(?:v\d+ = )?{rcscope.CAST}*(?:(?:\w+_)?FUN_{s.call!.Cut(2)}|\(\(\w+\(\*\)\([^()]*\)\)(?:\w+_)?FUN_{s.call!.Cut(2)}\))\(\(s8\)&{v}\);$", L[0].h) : null;
            return m is not null ? new rcdtor.Found(L.Cut(1), [], Py.on(m[1])) : null;
        }

        /// <summary>destructors written as they stand in the main path: {state: text}</summary>
        readonly Dict<Id, string> _asis = new();
        /// <summary>the destructor as the main path has it: the statements at the start of L up to the last one that uses the object or a value taken from it.  The cleanup code calls the destructor as a
        /// function of its own, the main path has it expanded, and the inliner decides at each of the two places anew which calls inside are expanded as well (InlineCandidate / the size limits of
        /// ch. 04): the two need not look alike, so the function's body is no pattern for the copy.  Every copy in the function must be the same; no value comes in from outside or goes out
        /// (option RCOBJ_asis)</summary>
        rcdtor.Found? asis(State s, Lst<Nd> L, string v, string later) {
            int n = -1, first = -1;
            for (int j = 0; j < L.Count && (L[j].line || L[j].block); j++) if (rcscope.word(v, flat([L[j]]))) { n = j; if (first < 0) first = j; }
            if (n < 0 || L.Cut(null, first).Any(x => !x.line || re.match(@"^v\d+ = ", x.h) is null || rcdtor.calls(x.h, new()).Count > 0)) return null;
            for (int go = 0; go < 20; go++) {
                var X = L.Cut(null, n + 1);
                if (any(X, x => !(x.line || x.block)) || rcscope.word("return", flat(X))) return null;
                try {
                    var (par, _, tx) = this.body(plain(owned(X, v)), null, 0, flat(L.Cut(n + 1)) + "\n" + later);
                    if (par.Count > 0) return null;
                    Dict<string, string> N = new();
                    string same(string t) { N.Clear(); return rcscope.NAME.sub(m => N.SetDefault(m.g(), () => "w" + N.Count), t); }
                    if (_asis.TryGet(new Id(s), out string old)) { if (same(old) != same(tx)) return null; }
                    else _asis[new Id(s)] = tx;
                    return new rcdtor.Found(L.Cut(n + 1), [], false);
                }
                catch (Fail e) when (e.name is { } w) {           // a value of the copy that is used behind it: the copy goes on
                    int m = -1; for (int j = n + 1; j < L.Count; j++) if (rcscope.word(w, flat([L[j]]))) { m = j; break; }
                    if (m < 0) return null;
                    n = m;
                }
            }
            return null;
        }

        /// <summary>the body of a lifted destructor as text for a class, its declarations added to those of the function</summary>
        // rcscope.py:326
        public string adopt(Val V, State? s = null) {
            if (V == "call") return dtor(s!);
            if (V == "asis") return _asis[new Id(s!)];
            var B = V.As<rcdtor.Body>()!;
            var (ren, @new) = (new Dict<string, string>(), new Lst<string>());
            n += 1;
            string tag = $"y{n}_";
            if (Py.on(B.cls)) return adopted(B, tag);
            foreach (string x in B.head) {
                string h = x;
                var have = head + structs + @new;
                if (!Py.on(h.Strip()) || h.StartsWith("typedef", "//") || have.Contains(h)) continue;
                if (h.StartsWith("#include")) {
                    head.Insert(0L, h);
                    continue;
                }
                var m = h.StartsWith("extern") ? rcscope.EXTERN.search(h) : rcscope.RECORD.match(h);
                if (m is not null && rcscope.word(m.g(1), "\n".Join(have))) ren[m.g(1)] = tag + m.g(2);
                foreach (var (a, b) in ren.Items) h = re.sub($@"\b{a}\b", b, h);
                @new.Add(h);
            }
            structs.Extend(@new);
            string tx = " ".Join(B.decl + rcalt.lines(plain(B.tree)));
            foreach (var (a, b) in ren.Items) tx = re.sub($@"\b{a}\b", b, tx);
            string ty = Py.on(B.par) ? B.par[0].Cut(null, -2).Strip() : "s8";
            if (re.search(@"(?:^|[ ;{(])a0 = ", tx) is not null) return $"{ty} a0; a0 = ({ty})(s8)this; {tx}";
            if (ty == "s8") return re.sub(@"\ba0\b", "(s8)this", tx);
            return re.sub(@"\ba0\b", $"(({ty})(s8)this)", re.sub(@"\(s8\)a0\b", "(s8)this", tx));
        }

        /// <summary>the same for a destructor with bases and members of its own: the class rcobj wrote for it, its destructor called on this</summary>
        // rcscope.py:359
        public string adopted(rcdtor.Body B, string tag) {
            var L = B.cls!.SplitBy("\n");
            long j = next(range(L.Count).Where(i => L[i].StartsWith("rt_fn::~rt_fn()")));
            long e = max(range(L.Count).Where(i => L[i] == "}"));
            string own = " ".Join(L.Cut(j + 2, e).Select(x => x.Strip()));
            Dict<string, string> ren = new() { ["rt_fn"] = tag + "rt" };
            string have = "\n".Join(head + structs);
            foreach (string x in L.Cut(null, j)) {
                var m = re.match(@"^(?:struct|union) (\w+)\b", x);
                if (m is not null && m.g(1) != "rt_fn" && re.match(@"^B\d+$", m.g(1)) is null) ren[m.g(1)] = tag + m.g(1);
                m = x.StartsWith("extern") ? re.search(@"\b((?:[xyd]\d+_)?((?:FUN|DAT)_[0-9a-f]+))\b", x) : null;
                if (m is not null && !head.Contains(x) && rcscope.word(m.g(1), have)) ren[m.g(1)] = tag + m.g(2);
            }
            foreach (string y in L.Cut(null, j)) {
                string x = y;
                if (!Py.on(x.Strip()) || x.StartsWith("typedef", "//") || head.Contains(x)) continue;
                if (x.StartsWith("#include")) {
                    head.Insert(0L, x);
                    continue;
                }
                if (x.StartsWith("struct rt_fn ")) x = x.Replace("~rt_fn();", F("__forceinline ~rt_fn() { %s }", own));
                foreach (var (a, b) in ren.Items) x = re.sub($@"\b{a}\b", b, x);
                if (!head.Contains(x) && !structs.Contains(x)) structs.Add(x);
            }
            return $"(({tag}rt*)this)->~{tag}rt();";
        }

        // ---- the fields of an object in the frame
        /// <summary>the line that declares the type of the frame object v, '' for a plain type</summary>
        // rcscope.py:389
        public string shape(string v) => head.FirstOrDefault(h => re.match(F(@"^(?:struct|union) %s \{", re.escape(type[v])), h) is not null) ?? "";

        /// <summary>offsets a member path of a frame object covers</summary>
        // rcscope.py:394
        public static Lst<long> offsets(string path) {
            if (!Py.on(path)) return [0];
            var m = re.match(@"^\.(?:o(\d+)|m(\d+)_\d+_(\d+)\.f)$", path);
            if (m is null) return [];
            if (Py.on(m[1])) return [int64(m.g(1))];
            return range(int64(m.g(2)), int64(m.g(2)) + int64(m.g(3)), 8).ToLst();
        }

        /// <summary>{offset: value} the object v holds behind the statements L, as far as they tell</summary>
        // rcscope.py:405
        public Dict<long, string> last(string v, Lst<Nd> L) {
            Dict<long, string> @out = new();
            foreach (var n in L) {
                string tx = flat([n]);
                var m = n.line ? re.match($@"^{v}((?:\.\w+)*) = (.*);$", n.h) : null;
                if (m is not null) foreach (long o in offsets(m.g(1))) @out[o] = m.g(2).Contains("_mm_setzero") ? "0i64" : m.g(2);
                else if (n is Region q) @out.Update(last(v, q.L));
                else if (re.search($@"&{v}\b", tx) is not null || re.search($@"(?m)^{v}(?:\.\w+)* = ", tx) is not null) @out = new();
            }
            return @out;
        }

        /// <summary>a field of the frame object v</summary>
        // rcscope.py:420
        public string cell(string v, long off, string ty) {
            string h = shape(v);
            if (!Py.on(h) && off == 0) return v;
            if (re.search(F(@"[ {]\w+ o%d;", off), h) is not null) return $"{v}.o{off}";
            var m = re.search(F(@"\} (m%d_\d+_%d);", off, rcdtor.SIZE.Get(ty, 0)), h);
            return m is not null ? $"{v}.{m[1]}.f" : $"*({ty}*)((s8)&{v} + {off}i64)";
        }

        /// <summary>statements about the frame object v, now an object of a class around its old type</summary>
        // rcscope.py:430
        public Lst<Nd> inside(Lst<Nd> L, string v) {
            string h = shape(v);
            if (h.StartsWith("struct") && type[v].Contains("U_")) return L;

            string g(string n) => h.StartsWith("union") ? re.sub($@"(?<!&)\b{v}\b", v + ".u", n) : field(n, v);
            Nd f(Nd n) {
                if (n.line) return g(n.h);
                if (n.block) return new Nd(g(n.h), n.b!.Select(f).ToLst(), n.e is null ? null : n.e.Select(f).ToLst(), g(n.z!));
                if (n is Region r) return new Region(r.k, r.at) { anew = r.anew, L = r.L.Select(f).ToLst() };
                return n;
            }
            return L.Select(f).ToLst();
        }

        // ---- how an object was built
        /// <summary>(variable that takes the value, call, place of v among the arguments, parameter types) for `w = f(.., v, ..);`</summary>
        // rcscope.py:449
        public Made? callof(Nd n, string v) {
            var m = n.line && !n.h.StartsWith("return") ? re.match(@"^(?:(v\d+) = )?(.*);$", n.h) : null;
            if (m is null) return null;
            string e = re.sub(rcscope.CASTS, "", m.g(2));
            var C = rcdtor.calls(e, rcdtor.slots(head));
            if (!Py.on(C) || !e.EndsWith(')')) return null;
            var (k, name, A, target) = C[-1];
            long d = 0, i = e.Length - 1;
            while (i >= 0) {
                d += e.At(i) is ')' or ']' or '}' ? 1 : 0;
                d -= e.At(i) is '(' or '[' or '{' ? 1 : 0;
                if (d == 0) break;
                i -= 1;
            }
            string f = e.Cut(null, i);
            Lst<string>? T;
            if (k == "c" && re.fullmatch(@"\w+", f) is not null) T = @params(f);
            else if (k == "v" && f.StartsWith("((") && f.EndsWith("->v")) {
                var q = re.search(F(@"struct %s : \w*VB<\d+> \{ virtual [\w ]+?\bv\(([^()]*)\);", re.match(@"^\(\((\w+)\*", f)!.g(1)), "\n".Join(head));
                T = q is not null ? rcdtor.split(q.g(1)) : null;
            }
            else if (k is "c" or "i" && f.StartsWith("((") && rcdtor.close(f, 0) == f.Length - 1) {
                var q = re.match(@"^\(\([\w ]+?(?: ?\*)?\(\*\)\(([^()]*)\)\)", f);
                T = q is not null ? rcdtor.split(q.g(1)) : null;
            }
            else return null;
            var p = range(A.Count).Where(j => rcdtor.bare(A[j]) == v).ToLst();
            if (p.Count != 1 || T is null || T.Count != A.Count) return null;
            return (m[1], (k, name, A, target, f), p[0], T);
        }

        /// <summary>an expression whose value is an object of the class c, for a call that gets the place of its result as an argument</summary>
        // rcscope.py:482
        public string gives(string c, Made q) {
            var (_, (k, name, A, target, f), p, T) = q;
            bool me = k == "c" && p == 1;                     // a member function: this first, then the place of the result
            string rest = ", ".Join(range(A.Count).Where(j => j != p && !(me && j == 0)).Select(j => A[j]));
            string ty = ", ".Join(range(T.Count).Where(j => j != p && !(me && j == 0)).Select(j => T[j]));
            n += 1;
            if (me) {
                structs.Add(F("struct M%d { %s %s(%s); };", n, c, name, ty));
                return $"((M{n}*){A[0]})->{name}({rest})";
            }
            if (k == "v" && p == 0) {
                var m = re.match(@"^\(\((\w+)\*\)(.*)\)->v$", f)!;
                string z = rcdtor.slots(head)[m.g(1)];
                structs.Add(F("struct M%d : VB<%s> { virtual %s v(%s); };", n, z, c, ty));
                return $"((M{n}*){m[2]})->v({rest})";
            }
            if (k == "i" && p == 0) return $"(({c}(*)({ty})){target})({rest})";
            throw new Fail("call that builds an object");
        }

        /// <summary>the state of an object begins behind its constructor, so all that stands between its first store and the beginning of its state is the constructor's (stores to other places too); behind an empty or a
        /// shorter constructor the same statements lie inside the state: the same bytes, another table "place in the code -> state".  Tried first by local() (option RCOBJ_upto).  Not verified in the code: shown on
        /// probes with known source (rc_passes 102.30); the front end's routines that place the state are not read</summary>
        bool upto;
        /// <summary>how the object v in front of L[i] was made: (index of its first statement, "call" | "stores" | "body" | "early", data):
        /// the call (callof), its stores, (statements of the constructor, statements behind it), None</summary>
        // rcscope.py:501
        public (long, string, Val) built(Lst<Nd> L, long i, string v) {
            long j = i - 1;
            while (j >= 0 && L[j] is Out or Flag) j -= 1;
            var q = j >= 0 ? callof(L[j], "&" + v) : null;
            if (q is not null && !rcscope.word(v, flat(L.Cut(null, j)))) return (j, "call", Val.Of(q));
            var stores = re.compile($@"^{v}(?:\.\w+)* = ");
            long b = i;
            while (b != 0 && L[b - 1].line && stores.Is(L[b - 1].h)) b -= 1;
            if (!rcscope.word(v, flat(L.Cut(null, b)))) return (b, "stores", Val.Of(L.Cut(b, i)));
            b = next(range(L.Count).Where(x => rcscope.word(v, flat([L[x]]))));
            if (upto && b < i && !any(L.Cut(b, i), n => n is Out or Flag or Region) && !rcscope.word("return", flat(L.Cut(b, i)))) {
                if (L[b].line && rcdtor.on("based") && starts(L, (int)b, v) is var a && a >= 0) b = a;
                return (b, "body", Val.Of((L.Cut(b, i), new Lst<Nd>())));
            }
            long e = maxOr(range(b, i).Where(x => Py.on(rcdtor.calls(flat([L[x]]), new()))), -1);
            if (e >= 0 && rcdtor.on("ctor") && !any(L.Cut(b, i), n => n is Out or Flag or Region) && !rcscope.word("return", flat(L.Cut(b, i)))) {
                while (e + 1 < i && L[e + 1].line && stores.Is(L[e + 1].h)) e += 1;     // calls between its first store and its state: they are the constructor's
                if (L[b].line && rcdtor.on("based") && starts(L, (int)b, v) is var c && c >= 0) b = c;
                return (b, "body", Val.Of((L.Cut(b, e + 1), L.Cut(e + 1, i))));
            }
            return (b, "early", default);
        }

        // ---- a member (or base) that was complete in front of the whole object
        /// <summary>two states of one place side by side: in the first one a member at the start of the object is complete and the rest of
        /// the constructor runs, in the second one the object is -> one region of the whole object at L[i]</summary>
        // rcscope.py:523
        public bool part(Lst<Nd> L, long i) {
            var r = (Region)L[i];
            var s = S[r.k];
            long j = next(range(i + 1, L.Count).Where(j => !(L[j].line || L[j] is Out)), -1);
            if (j < 0 || L[j] is not Region R || halves.Has(r.k)) return false;
            var q = S[R.k];
            if (q.kind != "obj" || q.cell != s.cell || q.to != s.to || any(r.L, n => n is Region) || halves.Has(R.k)) return false;
            var between = L.Cut(i + 1, j).Where(n => n.line).ToLst();
            string tx = flat(r.L + between);
            if (rcscope.word("return", tx) || any(r.L, n => n is Out)) return false;
            halves[R.k] = (s, r.L + between);
            L.SetCut(i, j + 1, [R]);
            return true;
        }

        /// <summary>the class of an object with such a member</summary>
        // rcscope.py:542
        public (string, string) whole_of(string v, State s, string how,
            [As(typeof((string?, (string, string, Lst<string>, string, string), long, Lst<string>)), typeof((Lst<Nd>, Lst<Nd>)), typeof(Lst<Nd>))] Val data, string later) {
            var (first, own) = halves[next(range(S.Count).Where(k => ReferenceEquals(S[k], s)))];
            Made q = how == "call" ? rcscope.made(data) : default;
            if (how == "call" && (q.c.k != "c" || q.p != 0)) throw new Fail("constructor of a member");
            string D = outer(s, first);
            var (_, e) = klasse(v, first, how, data);
            var m = re.match(@"^(\w+)\((.*)\)$", e)!;
            string c1 = m.g(1), args = m.g(2), first_;
            var (par, arg, tx) = this.body(owned(own, v), null, 0, later);
            Lst<string> P, A;
            if (how == "call") {
                P = enumerate(q.T.Cut(1)).Select(t => $"{t.x} q{t.i}").ToLst() + par;
                A = q.c.A.Cut(1) + arg;
                first_ = ", ".Join(range(q.T.Count - 1).Select(j => $"q{j}"));
            }
            else {
                A = rcdtor.split(args);
                P = A.Select(x => $"{type[x]} {x}").ToLst() + zip(par, arg).Where(z => !A.Contains(z.b)).Select(z => z.a).ToLst();
                first_ = ", ".Join(A);
                A = A + arg.Where(a => !A.Contains(a)).ToLst();
            }
            n += 1;
            string c = $"O{n}_D{s.call!.Cut(2)}";
            structs.Add(F("struct %s : %s { __forceinline %s(%s) : %s(%s) { %s } __forceinline ~%s() { %s } };", c, c1, c, ", ".Join(P), c1, first_, tx, c, D));
            return ($"{al(v)}{c} {v}{rcscope.args(A)};", $"{c}({", ".Join(A)})");
        }

        /// <summary>statements about the frame object v as part of a member function of its class</summary>
        // rcscope.py:566
        public Lst<Nd> owned(Lst<Nd> L, string v) {
            bool union = shape(v).StartsWith("union");

            string g(string n) {
                n = re.sub($@"\(s8\)&{v}\b", "(s8)this", n);
                n = re.sub($@"\b{v}\.", union ? "this->u." : "this->", n);
                return re.sub($@"\b{v}\b", "this->o0", n);
            }
            Nd f(Nd n) {
                if (n.block) return new Nd(g(n.h), n.b!.Select(f).ToLst(), n.e is null ? null : n.e.Select(f).ToLst(), g(n.z!));
                return g(n.s);
            }
            return L.Select(f).ToLst();
        }

        /// <summary>the part of the whole object's destructor that is not the member's; the destructor of the member</summary>
        // rcscope.py:578
        public string outer(State s, State first) {
            var (V, M) = (lifted(s), rcdtor.body(first.call!));                 // the end of the whole destructor is the member's
            Lst<Nd>? d = null;
            var B = V.As<rcdtor.Body>();
            if (B is null || M is null || Py.on(M.why) || Py.on(B.cls) || Py.on(M.cls)) throw new Fail("parts of a destructor");
            foreach (var C in new[] { M, M.drop() })
                for (long j = B.flat.Count; j >= 0; j--) {
                    var m = C is not null && d is null ? C.match(B.flat.Cut(j), "a0", B.head, new(), "") : null;
                    if (m is not null && !Py.on(m.put) && (Py.on(C!.T) || j == B.flat.Count) && (j < B.flat.Count || !Py.on(C.T)) && !any(m.rest, n => !n.line || !n.h.StartsWith("return"))) {
                        d = B.flat.Cut(null, j);
                        swap[new Id(first)] = Val.Of(C);
                    }
                }
            if (d is null) throw new Fail("parts of a destructor");
            string D = "";
            if (Py.on(rcdtor.nodes(d, B.mine, B.slot)) && Py.on(d)) {
                var q = new rcdtor.Body(B.call, B.head, B.par, B.decl, d, d);
                q.cls = null;
                D = adopt(Val.Of(q));
            }
            return D;
        }

        /// <summary>declares the class of the frame object v: (statement that declares it, expression for a temporary of it)</summary>
        // rcscope.py:599
        public (string, string) klasse(string v, State s, string how,
            [As(typeof((string?, (string, string, Lst<string>, string, string), long, Lst<string>)), typeof((Lst<Nd>, Lst<Nd>)), typeof(Lst<Nd>))] Val data) {
            string t = type[v];
            n += 1;
            string c = $"O{n}_D{s.call!.Cut(2)}";
            var B = lifted(s);
            if (frame.Has(v) && B.As<rcdtor.Body>() is { } b && !Py.on(b.cls)) {
                var z = re.finditer(@"\(\(s8\)a0 \+ (\d+)i64\)", rcdtor.text(b.flat)).Select(m => int128(m.g(1))).ToLst();
                if (Py.on(z) && max(z) >= frame[v].Item2) throw new Fail("object of several variables");
            }
            string d = adopt(B, s);
            string U = shape(v);
            bool whole = U.StartsWith("struct") && t.Contains("U_");
            var (@base, fld) = whole ? (" : " + t, "") : ("", $"{t} {(U.StartsWith("union") ? "u" : "o0")};");
            string ctor = ""; Lst<string> args = [];
            Made q = how == "call" ? rcscope.made(data) : default;
            if (how == "call" && q.c.k == "c" && q.p == 0) {
                c = $"{c}_{q.c.name}";
                (ctor, args) = ($"{c}({", ".Join(q.T.Cut(1))});", q.c.A.Cut(1));
            }
            else if (how == "stores") {
                var stores = data.As<Lst<Nd>>()!.Select(x => x.s).ToLst();
                args = once(rcscope.NAME.findall("\n".Join(stores))).Where(x => x != v).ToLst();
                if (any(args, x => type.Get(x) is null || type[x].Contains("U_"))) throw new Fail("constructor of an object");
                var seg = stores.Select(x => U.StartsWith("union") ? re.sub($@"^{v}\.", "u.", x) : x).ToLst();
                ctor = F("__forceinline %s(%s) { %s }", c, ", ".Join(args.Select(x => $"{type[x]} {x}")), " ".Join(seg.Select(x => member(x, v))));
            }
            else if (how == "early") ctor = F("__forceinline %s() { }", c);
            else if (how == "body") {
                (var par, args, string tx) = this.body(plain(owned(((Tup)data)[0].As<Lst<Nd>>()!, v)), null, 0, behind ?? throw new AttributeError("'Raise' object has no attribute 'behind'"));
                ctor = F("__forceinline %s(%s) { %s }", c, ", ".Join(par), tx);
            }
            structs.Add(F("struct %s%s { %s %s __forceinline ~%s() { %s } };", c, @base, fld, ctor, c, d));
            if (how == "call" && !Py.on(ctor)) {
                string e = gives(c, q);
                return ($"{al(v)}{c} {v} = {e};", e);
            }
            return ($"{al(v)}{c} {v}{rcscope.args(args)};", $"{c}({", ".Join(args)})");
        }

        // ---- its scope
        /// <summary>the stores that have to stand at the end of the scope</summary>
        Lst<Nd> sc_put(string v, rcdtor.Found f) => f.put.Select(p => new Nd($"{cell(v, p.Item1, p.Item2)} = {p.Item3};")).ToLst();

        /// <summary>the copies of the destructor at the ways out of the object's scope</summary>
        // rcscope.py:635
        public Lst<Nd> ways(Lst<Nd> L, long k, Val B, string v, Dict<long, string> last, string later, State? s = null) {
            Lst<Nd> @out = [];
            for (long i = 0; i < L.Count; i++) {
                var n = L[i];
                var now = last.Copy();
                now.Update(this.last(v, L.Cut(null, i)));
                if (n is Out o && o.k == k) {
                    var f = copy(B, s!, L.Cut(i + 1), v, now, later);
                    if (f is null && dead(@out)) return @out;
                    if (f is null) throw new Fail("way out without the destructor");
                    @void |= f.@void;
                    if (f.rest.Any(x => !(x.line && (plainset(x.h) || !falls([x]))))) effrest = true;       // see closed
                    return @out + sc_put(v, f) + ways(f.rest, k, B, v, now, later, s);
                }
                if (n.block) {
                    var (nb, ne) = facts(n.h, now);
                    n = new Nd(n.h, ways(n.b!, k, B, v, nb, later, s), n.e is null ? null : ways(n.e, k, B, v, ne, later, s), n.z!);
                }
                else if (n is Region r) n = new Region(r.k, r.at) { anew = r.anew, L = ways(r.L, k, B, v, now, later, s) };
                @out.Add(n);
            }
            return @out;
        }

        /// <summary>does every way through L leave the object's region k (a way out of k) or end the function there?  Then nothing falls out of the scope with the object alive, and no copy of
        /// the destructor has to stand behind it: `{ D b(n); if (n) return g3(n); g1(n); }`, whose way that falls out has b's destructor at the end of its own arm, in front of the tail shared
        /// with the return (the ways out of both arms end in one block: FgCppDestructorMerge 10166760, row 03 exceptions).  Option RCOBJ_closed</summary>
        // probes: runs/low/claude/leafold/ejc.cpp ejc2, ejc5; rc_passes 102.41
        /// <summary>set by ways: a way out keeps more than plain register assignments behind the destructor's copy.  closed would print them inside the scope, in front of the destructor
        /// (review 26: `{ D b(n+1); if (n) return g3(n); g1(2); } g1(3);` got g1(3) in front of ~b)</summary>
        bool effrest;
        /// <summary>`v = E;` with v a register variable and E pure</summary>
        bool plainset(string h) => re.match(@"^([av]\d+) = (.+);$", h) is { } m && !frame.Has(m.g(1)) && !taken.Contains(m.g(1)) && pure(m.g(2));
        bool closed(Lst<Nd> L, long k) {
            foreach (var n in L) if (n is Out o && o.k == k) return true;
            if (L.Count == 0) return false;
            var x = L[-1];
            if (x is Region r) return closed(r.L, k);
            if (x.block) return x.e is not null && closed(x.b!, k) && closed(x.e, k);
            return x.line && !falls([x]);
        }

        static readonly Rx EQFACT = re.compile(@"^if \((\w+) (==|!=) (-?\d+)(?:i64)?\) \{$");
        /// <summary>the members' last values in the two arms of `if (x == c)` / `if (x != c)`: where the test says x == c, a member that holds x holds c.  The optimizer puts the constant in x's
        /// place there (GoptDetermineCondition 100a3fc0 with the artificial assignments of GdfInsertArtificialAssigns 10060140; row 10 facts), in the expanded destructor as well: `if (n) return
        /// g3(n); g1(n);` inside the scope of `D b(n)` has `f1(0)` for b's destructor on the way that falls out.  Option RCOBJ_facts</summary>
        // probes: runs/low/claude/leafold/ejc.cpp ejc2, ejc5; rc_passes 102.41
        static (Dict<long, string>, Dict<long, string>) facts(string h, Dict<long, string> now) {
            if (!rcdtor.on("facts") || EQFACT.match(h) is not { } m || !now.Values.Contains(m.g(1))) return (now, now);
            var c = now.Copy(); foreach (var (o, x) in now.Items) if (x == m.g(1)) c[o] = m.g(3);
            return m.g(2) == "==" ? (c, now) : (now, c);
        }

        /// <summary>the object of the region L[i]: (name, index of its first statement, how, data, statements of its scope, statements behind)</summary>
        // rcscope.py:656
        public (string, long, string, Val, Lst<Nd>, Lst<Nd>) scope(Lst<Nd> L, long i, string later) {
            var s = S[((Region)L[i]).k];
            this.var(s);
            Fail? why = null;
            try {
                foreach (var B in variants(s, L.Cut(i))) {
                    try {
                        var @out = attempt(() => scoped(L, i, later, s, B));
                        swap[new Id(s)] = B;
                        return @out;
                    }
                    catch (Fail e) { why ??= e; }
                }
            }
            catch (Fail e) { why ??= e; }
            if (s.kind == "obj" && rcdtor.on("asis")) {
                try {
                    if (_asis.Has(new Id(s))) _asis.Del(new Id(s));
                    var @out = attempt(() => scoped(L, i, later, s, "asis"));
                    if (_asis.Has(new Id(s))) { swap[new Id(s)] = "asis"; return @out; }
                }
                catch (Fail e) { if (env("RCOBJ_SAY") == "1") print($"asis: {e.Message} {e.name}"); }
            }
            throw why!;
        }

        /// <summary>`T s = f(U(..), ..);`: the object s is complete while the temporaries of its declaration are alive.  NumOPDTORACTION 100983e0 destroys a temporary that is not the top of the state
        /// stack like this: the object on top and the temporary are popped, a copy of the top's record is pushed (new_copy_ehinfo, ehstate_push 10098370): the same object with a new number whose
        /// chain has no temporary.  So the region behind that of the temporary r, with the same state behind it, is the object made inside r, and it begins with the temporary's destructor</summary>
        public Region? survivor(Region r, Lst<Nd> after) {
            if (!rcdtor.on("outlive") || after.Count == 0 || after[0] is not Region q) return null;
            var (s, t) = (S[r.k], S[q.k]);
            if (t.kind != "obj" || t.to != s.to || t.cell == s.cell) return null;
            if (regs(r.L).Any(x => S[x.k].kind == "obj" && S[x.k].cell == t.cell)) return q;
            string? v = _named.TryGet(new Id(t), out string own) ? own : frame.Items.Where(x => x.v.Item1 == t.cell).Select(x => x.k).FirstOrDefault();
            return v is not null && rcscope.word(v, flat(r.L)) ? q : null;
        }
        internal static bool nothing(Lst<Nd> L) => L.All(n => n is Region r ? nothing(r.L) : n.line && n.h == GHOST);

        // rcscope.py:670
        public (string, long, string, Val, Lst<Nd>, Lst<Nd>) scoped(Lst<Nd> L, long i, string later, State s, Val B) {
            var r = (Region)L[i];
            string v = this.var(s);
            var next = survivor(r, L.Cut(i + 1));
            if (next is not null && r.L.Count > 0 && r.L[-1] is Region z && S[z.k].cell == S[next.k].cell && nothing(z.L)) r = new Region(r.k, r.at) { anew = r.anew, L = r.L.Cut(null, -1) };
            var (b, how, data) = built(L, i, v);
            var front = how == "early" ? L.Cut(b, i) : how == "body" ? ((Tup)data)[1].As<Lst<Nd>>()! : [];
            var after = L.Cut(i + 1);
            effrest = false;
            var body = front + ways(r.L, r.k, B, v, last(v, L.Cut(b, i)), flat(after) + "\n" + later, s);
            if (falls(body) && !(rcdtor.on("closed") && !effrest && closed(r.L, r.k))) {
                var q = halves.Has(r.k) ? halves[r.k].Item2 : [];
                var f = copy(B, s, next is not null ? next.L : after, v, last(v, L.Cut(b, i) + q + r.L), later);
                if (f is not null) {
                    @void |= f.@void;
                    if (next is null) after = f.rest;
                    else if (nothing(f.rest) && (after.Count == 1 || after[1] is Region w && S[w.k].cell == S[next.k].cell)) after = after.Cut(1);      // the number between two temporaries
                    else after = new Lst<Nd> { new Region(next.k, next.at) { anew = next.anew, L = f.rest } } + after.Cut(1);
                    body.Extend(sc_put(v, f));
                }
                else if (!dead(body)) {
                    if (env("RCOBJ_SAY") == "1") print(F("copy: state %d %s cell %s call %s B %s | behind: %s | end of body: %s", r.k, v, s.cell, s.call, B == "call" ? "call" : "body",
                        flat(after).Replace("\n", " ~ ").Cut(null, 420), flat(body).Replace("\n", " ~ ").Cut(-200)));
                    throw new Fail("copy of the destructor");
                }
            }
            if (rcscope.word(v, flat(L.Cut(null, b) + after))) throw new Fail("object used outside of its scope");
            return (v, b, how, data, body, after);
        }

        /// <summary>a local object or a temporary whose destructor is expanded: (index of its first statement, the list from there on)</summary>
        // rcscope.py:689
        public (long, Lst<Nd>) local(Lst<Nd> L, long i, string later = "") {
            if (!upto && rcdtor.on("upto")) {
                var d0 = decl.Copy();
                try { return attempt(() => { upto = true; try { return local1(L, i, later); } finally { upto = false; } }); }
                catch (Fail) { decl = d0; }
            }
            return local1(L, i, later);
        }
        (long, Lst<Nd>) local1(Lst<Nd> L, long i, string later) {
            long k = ((Region)L[i]).k;
            var s = S[k];
            var (v, b, how, data, body, after) = scope(L, i, later);
            string? w = how == "call" ? rcscope.made(data).w : null;
            string z = flat(after) + "\n" + later, dec, e;
            behind = "\n".Join([flat(L.Cut(null, b)), flat(body), z]);
            if (Py.on(w) && rcscope.wanted(w, z)) throw new Fail("value of the call that builds an object");
            if (halves.Has(k)) {
                (dec, e) = whole_of(v, s, how, data, behind);
                w = null;
            }
            else (dec, e) = klasse(v, s, how, data);
            drop(v);
            if (Py.on(w) && rcscope.word(w, flat(body))) {    // its address is the value of that call: a temporary
                if (rcscope.word(v, flat(body))) throw new Fail("temporary with a name");
                drop(w);
                return (b, temporary(write(body, z), w, e, z) + after);
            }
            var (inret, rest) = retin(after);                  // `return E;` inside the scope (rc_passes 102.40)
            return (b, new Lst<Nd> { new Nd("{", new Lst<Nd> { dec } + write(inside(body, v), z) + inret, null, "}") } + rest);
        }

        /// <summary>the statements of a temporary's life as one full expression; w = its address</summary>
        // rcscope.py:711
        public Lst<Nd> temporary(Lst<Nd> body, string w, string e, string later) {
            body = body.Where(n => n is not (Out or Flag)).ToLst();
            string tx = flat(body);
            if (body.Count == 1 && body[0].line && re.findall($@"\b{w}\b", tx).Count == 1) return [put(w, e, body[0].h, type.Get(w))];
            var @out = once(re.findall(@"(?m)^(v\d+) = ", tx)).Where(x => rcscope.wanted(x, later)).ToLst();
            if (@out.Count > 1 || rcscope.word("return", tx)) throw new Fail("values of a temporary's scope");
            var used = this.used.Copy();
            var (p, a, t) = this.body(body, null, 0, $"{(Py.on(@out) ? re.sub($@"\b{@out[0]}\b", "", later) : later)}\n{w}");
            n += 1;
            string ty = Py.on(@out) ? type.Get(@out[0]) ?? "None" : "void";
            if (Py.on(@out)) this.used = this.used.Where(d => used.Has(d) || re.search($@"\b{@out[0]};$", d) is null).ToSet();     // declared inside for the helper, outside for its value
            structs.Add(F("static __forceinline %s h%d_(%s) { %s%s }", ty, n, ", ".Join(p), t, Py.on(@out) ? $" return {@out[0]};" : ""));
            return [$"{(Py.on(@out) ? @out[0] + " = " : "")}h{n}_({", ".Join(a.Select(x => x == w ? $"({type.Get(w) ?? "s8"})&{e}" : x))});"];
        }

        /// <summary>the temporary e in the place of its address w</summary>
        // rcscope.py:730
        public static string put(string w, string e, string tx, string? ty = null) =>
            re.sub($@"{rcscope.CAST}{w}\b|\b{w}\b", m => $"({(m.g()[0] == '(' ? "s8" : Py.on(ty) ? ty : "s8")})&{e}", tx);

        // ---- an object returned by value, placed by its flag
        // rcscope.py:735
        public bool holds(Lst<Nd> L) => any(L, n => n is Flag || n is Region r && holds(r.L));

        /// <summary>an object returned by value: the cleanup code destroys it when its flag is set, and the flag is set where it is complete</summary>
        // rcscope.py:738
        public Lst<Nd> result(Lst<Nd> L) {
            long i = next(range(L.Count).Where(i => L[i] is Region r && S[r.k].kind == "returned"), -1);
            if (i < 0) throw new Fail("result in a block");
            var R = (Region)L[i];
            var s = S[R.k];
            long K = s.cell > 0 && (long)s.cell % 8 == 0 ? fdiv((long)s.cell, 8) - 1 : 9;
            if (K > 1 || K >= this.par.Count) throw new Fail("place of the result");
            quiet = !Py.on(rcdtor.calls(flat(R.L), new()));
            return result(L.Cut(null, i) + R.L + L.Cut(i + 1), s, K);
        }

        /// <summary>the flag of the result is set to 0 and never to 1 (mark `// result`, rclow.flagstore): nothing behind the place where the result is built can throw, so the expanded destructors behind it are `throw()`.
        /// The compiler takes the state and the store of 1 away; the front end makes the flag for a class with a destructor only</summary>
        public Lst<Nd> unthrown(Lst<Nd> L) {
            var m = Py.on(L) && L[-1].line ? re.match($@"^return (?:{rcscope.CAST})*a([01]);$", L[-1].h) : null;
            if (m is null) throw new Fail("place of the result");
            string v = "a" + L[-1].h.TrimEnd(';')[^1];
            // behind the last statement that names the place of the result
            Lst<Nd> flagged(Lst<Nd> Q) {
                long j = next(range(Q.Count - 1, -1, -1).Where(j => rcscope.word(v, flat([Q[j]]))), -1);
                if (j < 0) throw new Fail("result not built");
                if (Q[j] is Region r) return Q.Cut(null, j) + new Lst<Nd> { new Region(r.k, r.at) { anew = r.anew, L = flagged(r.L) } } + Q.Cut(j + 1);
                if (!Q[j].line) throw new Fail("result in a block");
                return Q.Cut(null, j + 1) + new Lst<Nd> { new Flag() } + Q.Cut(j + 1);
            }
            long K = v == "a0" ? 0 : 1;
            var @out = result(flagged(L.Cut(null, -1)) + new Lst<Nd> { L[-1] }, new State(-1, 0, 0) { kind = "returned", cell = 8 * (K + 1), call = "0x0" }, K);
            structs = structs.Select(x => re.sub(@"(__forceinline ~\w+\(\)) \{", m => m.g(1) + " throw() {", x)).ToLst();
            return @out;
        }

        Lst<Nd> result(Lst<Nd> M, State s, long K) {
            string v = $"a{K}";
            if (!Py.on(M) || !M[-1].line || re.match($@"^return (?:{rcscope.CAST})*{v};$", M[-1].h) is null || rcscope.word("return", flat(M.Cut(null, -1)))) throw new Fail("other returns");
            n += 1;
            rclass = $"R{n}_D{s.call!.Cut(2)}";
            var @out = rvalue(M.Cut(null, -1), v, s);
            string c = rclass;
            var par = range(this.par.Count).Where(j => j != K).Select(j => this.par[j]).ToLst();
            if (K == 0) {
                sig = $"{c} rt_fn({", ".Join(par)})";
                return @out;
            }
            structs.Add(F("struct Q_ { %s rt_fn(%s); };", c, ", ".Join(par.Cut(1))));
            sig = $"{c} Q_::rt_fn({", ".Join(par.Cut(1))})";
            return plain(@out).Select(n => me(n)).ToLst();
        }

        /// <summary>statements that end with the return of the object built at v; ctx: names that come from outside of M</summary>
        // rcscope.py:764
        public Lst<Nd> rvalue(Lst<Nd> M, string v, State s, string ctx = "") {
            long f = next(range(M.Count).Where(i => M[i] is Flag || M[i] is Region r && holds(r.L)), -1);
            if (f < 0) {                                      // nothing behind it can throw: the store of the flag is dead and gone
                if (any(M, n => n is Region)) throw new Fail("flag of the result");
                M = M + new Lst<Nd> { new Flag() };
                f = M.Count - 1;
            }
            string dec, e; long b; Lst<Nd> pre;
            if (M[f] is Flag) {
                var rest = rcscope.stay(M.Cut(f + 1));
                var g = Py.on(rest) ? leftover(M, f, v, rest) : null;
                if (g is not null) return rtemp(M, f, v, s, g.Value.Item1, g.Value.Item2, g.Value.Item3, g.Value.Item4);
                (b, e, dec) = rctor(M, f, v, s, flat(rest), ctx);
                pre = write(rcscope.stay(M.Cut(null, b)), flat(M.Cut(b)));
                if (quiet && rcdtor.on("ghost")) {            // the state is in the table, so it held a call when the tables were made
                    structs.Add("struct G_ { s8 f; __forceinline G_() { f = 0; } __forceinline ~G_() { if (f) ((void(*)())f)(); } };");
                    pre.Add("G_ g0;");
                }
                if (!Py.on(rest)) return pre + new Lst<Nd> { $"return {e};" };
                var lines = rcalt.lines(plain(write(rest))).Select(x => re.sub($@"{rcscope.CAST}{v}\b|\b{v}\b", "(s8)&r0", x)).ToLst();
                return pre + new Lst<Nd> { dec } + rcalt.parse(lines) + new Lst<Nd> { "return r0;" };
            }
            var t = S[((Region)M[f]).k];
            if (t.kind != "obj") throw new Fail("state around the result: " + t.kind);
            (string x, b, string how, var data, var body, var after) = scope(M, f, "");
            if (Py.on(rcscope.stay(after))) throw new Fail("statements behind the result");
            string? w = how == "call" ? rcscope.made(data).w : null;
            var inner = rvalue(body, v, s, $"{ctx} {flat(M.Cut(null, b))} {x} {w ?? ""}");
            behind = "\n".Join([ctx, flat(M.Cut(null, b)), flat(body)]);
            (dec, e) = klasse(x, t, how, data);
            drop(x);
            pre = write(rcscope.stay(M.Cut(null, b)), flat(M.Cut(b)));
            if (Py.on(w) && rcscope.word(w, flat(inner))) return pre + bound(inner, w, x, e);
            return pre + new Lst<Nd> { new Nd("{", new Lst<Nd> { dec } + inside(inner, x), null, "}") };
        }

        /// <summary>the return statement with the temporary e in it</summary>
        // rcscope.py:802
        public Lst<Nd> bound(Lst<Nd> inner, string w, string x, string e) {
            if (rcscope.word(x, flat(inner)) || rcscope.word(w, flat(inner.Cut(null, -1))) || !inner[-1].line || re.findall($@"\b{w}\b", inner[-1].h).Count != 1) throw new Fail("temporary in the result");
            drop(w);
            return inner.Cut(null, -1) + new Lst<Nd> { put(w, e, inner[-1].h, type.Get(w)) };
        }

        /// <summary>statements behind the finished result that only destroy a temporary whose own state held no call (the tables do not keep it):
        /// (its name, index of the statement that built it, data of that call, statements)</summary>
        // rcscope.py:810
        public (string, long, Made, Lst<Nd>)? leftover(Lst<Nd> M, long f, string v, Lst<Nd> rest) {
            string tx = flat(rest);
            if (rcscope.word(v, tx) || !rcdtor.on("ghost")) return null;
            var X = once(rcscope.NAME.findall(tx)).Where(x => frame.Has(x)).ToLst();
            if (X.Count != 1 || any(rcscope.NAME.findall(tx), x => x != X[0] && re.search($@"(?m)^{x} = ", tx) is null)) return null;
            long j = next(range(f - 1, -1, -1).Where(j => re.search($@"&{X[0]}\b", flat([M[j]])) is not null), -1);
            var q = j >= 0 ? callof(M[j], "&" + X[0]) : null;
            return q is not null && Py.on(q.Value.w) ? (X[0], j, q.Value, rest) : null;
        }

        // rcscope.py:823
        public Lst<Nd> rtemp(Lst<Nd> M, long f, string v, State s, string x, long b, Made data, Lst<Nd> rest) {
            var inner = rvalue(M.Cut(b + 1, f + 1), v, s, $"{flat(M.Cut(null, b))} {data.w}");
            string t = type[x];
            string tx = " ".Join(rcalt.lines(plain(rest)));
            var loc = decl.Where(d => (rcscope.NAME.findall(d) is var N && Py.on(N) ? N[-1] : x) != x && rcscope.NAME.findall(tx).Contains(rcscope.NAME.findall(d)[-1])).ToLst();
            tx = re.sub($@"\(s8\)&{x}\b", "(s8)this", tx);
            tx = t.Contains("U_") ? re.sub($@"\b{x}\.", "this->", tx) : re.sub($@"\b{x}\b", "this->o0", tx);
            n += 1;
            string c = $"O{n}_";
            var (@base, fld) = t.Contains("U_") ? (" : " + t, "") : ("", t + " o0;");
            string ctor = "";
            if (data.c.k == "c" && data.p == 0) {
                c = $"{c}_{data.c.name}";
                ctor = $"{c}({", ".Join(data.T.Cut(1))});";
            }
            structs.Add(F("struct %s%s { %s %s __forceinline ~%s() { %s %s } };", c, @base, fld, ctor, c, " ".Join(loc), tx));
            string e = Py.on(ctor) ? $"{c}({", ".Join(data.c.A.Cut(1))})" : gives(c, data);
            drop(x);
            used.Update(loc);
            return write(rcscope.stay(M.Cut(null, b)), flat(M.Cut(b))) + bound(inner, data.w!, x, e);
        }

        /// <summary>how the result was built in front of its flag M[f]: (index of the first statement, expression, declaration as r0)</summary>
        // rcscope.py:843
        public (long, string, string) rctor(Lst<Nd> M, long f, string v, State s, string later, string ctx = "") {
            string c = rclass!, a;
            long j = f - 1;
            while (j >= 0 && M[j] is Out or Flag) j -= 1;
            var g = j >= 0 ? callof(M[j], v) : null;
            if (g is Made q && !rcscope.word(v, flat(M.Cut(null, j)))) {
                if (Py.on(q.w) && rcscope.wanted(q.w, later)) throw new Fail("value of the result's constructor");
                if (q.c.k == "c" && q.p == 0) {
                    rclass = c = $"{c}_{q.c.name}";
                    structs.Add(F("struct %s { char b[16]; %s(%s); ~%s(); };", c, c, ", ".Join(q.T.Cut(1)), c));
                    a = ", ".Join(q.c.A.Cut(1));
                    return (j, $"{c}({a})", $"{c} r0{rcscope.args(a)};");
                }
                structs.Add(F("struct %s { char b[16]; ~%s(); };", c, c));
                string e = gives(c, q);
                return (j, e, $"{c} r0 = {e};");
            }
            long b = next(range(f).Where(i => rcscope.word(v, flat([M[i]]))), -1);
            if (b < 0) {
                structs.Add(F("struct %s { char b[16]; __forceinline %s() { } ~%s(); };", c, c, c));
                return (f, c + "()", c + " r0;");
            }
            later = $"{later}\n{flat(M.Cut(null, b))}\n{ctx}";
            var seg = rcscope.stay(M.Cut(b, f));
            long? h = !any(seg, n => n is Region) ? hidden(seg, v) : null;
            if (Py.on(h) && rcdtor.on("hidden")) {            // a member that is destroyed too: complete in front of the statement h
                var (p, A0, tx0) = this.body(seg.Cut(null, h), v, 0, later + "\n" + flat(seg.Cut(h)));
                var (r, d, ty) = this.body(seg.Cut(h), v, 0, later + "\n" + flat(seg.Cut(null, h)));
                structs.Add(F("struct V%s { char b[8]; __forceinline V%s(%s) { %s } ~V%s(); };", c, c, ", ".Join(p), tx0, c));
                var (P, A) = (p.Copy(), A0.Copy());
                foreach (var (x, y) in zip(r, d))
                    if (!A.Contains(y)) {
                        A.Add(y);
                        P.Add(x);
                    }
                structs.Add(F("struct %s { V%s v; char b[8]; __forceinline %s(%s) : v(%s) { %s } ~%s(); };", c, c, c, ", ".Join(P), ", ".Join(A0), ty, c));
                a = ", ".Join(A);
                return (b, $"{c}({a})", $"{c} r0{rcscope.args(a)};");
            }
            var (K, init, par, args, own) = klass(c, seg, v, s.cell, later);
            var (bp, ba, tx) = this.body(write(own), v, 0, later);
            rcscope.more(par, args, bp, ba);
            structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s } ~%s(); };", c, " ".Join(K), c, ", ".Join(par), rcscope.inits(init), tx, c));
            a = ", ".Join(args);
            return (b, $"{c}({a})", $"{c} r0{rcscope.args(a)};");
        }

        // ---- a global object
        /// <summary>the start-up / exit function of a global object: its constructor / destructor, expanded.  The cleanup code destroys a base
        /// or a member of the object at a fixed address: `new ((void*)&amp;g) T(..); atexit(..)` / `((T*)&amp;g)->~T();`</summary>
        // rcscope.py:893
        public Lst<Nd> globe(Lst<Nd> L) {
            var G = this.S.Where(s => s.cell == "g").ToLst();
            long g = min(G.Select(s => s.glob)), hi = max(G.Select(s => s.glob + s.add)) + 8;
            foreach (var s in G) s.add += s.glob - g;
            string name = F("(s8)&DAT_%x", g), me = "a90";
            foreach (string h in head) {
                var m = re.match(@"^extern ""C"" (\w+) DAT_([0-9a-f]+)(\[\])?;$", h);
                if (m is null || !(g <= int128(m.g(2), 16) && int128(m.g(2), 16) < hi)) continue;
                long d = int64(m.g(2), 16) - g;
                string x = "DAT_" + m.g(2), at = d != 0 ? $"(s8){me} + {d}i64" : "(s8)" + me, t = m.g(1);
                if (d == 0 && Py.on(m[3])) name = "(s8)" + x;
                L = each(L, tx => {
                    tx = re.sub($@"(?<=[(])\(s8\)&?{x}(?=[,)])|(?<=, )\(s8\)&?{x}(?=[,)])", at, tx);
                    string b = d != 0 ? $"({at})" : at;
                    tx = re.sub($@"\(s8\)&?{x}\b|&{x}\b", b, tx);
                    return re.sub($@"\b{x}\b", $"*({t}*){b}", tx);
                });
            }
            if (name.StartsWith("(s8)&DAT_") && !any(head, h => re.search($@"\b{name.Cut(5)}\b", h) is not null)) {     // only parts of the object are named in the main path
                head.Add($"extern \"C\" char {name.Cut(5)}[];");
                name = "(s8)" + name.Cut(5);
            }
            type[me] = "s8";
            long i = next(range(L.Count).Where(i => L[i] is Region r && S[r.k].cell == "g"), -1);
            if (i < 0) throw new Fail("global object in a block");
            var (N, own) = nest((Region)L[i], L.Cut(i + 1), me, "g");
            n += 1;
            string c = $"T{n}";
            Lst<Nd> @out;
            if (any(N, q => q.Item3)) {
                // a call of the destructor is one statement; expanded, it is all there is: the exit function of a global object holds nothing else
                long few = N[0].Item2.Count > 1 && N[0].Item2[0] is { line: true } l0 && !rcobj.Raise.CALLED.Is(l0.h) && ret == "void" ? N[0].Item2.Count : 1;
                var K = N[0].Item2.Cut(few);
                N[0] = (N[0].Item1, N[0].Item2.Cut(null, few), N[0].Item3);
                var M = bases(N, me);
                // statements in front of the state stay in front of the destructor (see destructor in rcobj.cs)
                Lst<Nd> front = []; string? tx = null;
                string filled(Lst<Nd> Q) { var (p, _, x) = this.body(write(Q), me, 0, flat(K)); if (Py.on(p)) throw new Fail("value for a destructor"); return x; }
                if (i > 0 && rcdtor.on("front") && !shares(L.Cut(null, i), own, me)) try { tx = attempt(() => filled(own.Copy())); front = L.Cut(null, i); } catch (Fail) { }
                tx ??= filled(L.Cut(null, i) + own);
                structs.Add($"{outer(c, M)} __forceinline ~{c}() {{ {tx} }} }};");
                @out = front + new Lst<Nd> { $"(({c}*){name})->~{c}();" } + K;
            }
            else {
                var K = L.Cut(i + 1);
                (var M, var init, var par, var args, own) = klass(c, L.Cut(null, i + 1), me, "g", flat(K));
                own = write(own, flat(K));
                var (bp, ba, tx) = this.body(own, me, 0, flat(K));
                rcscope.more(par, args, bp, ba);
                structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s } };", c, " ".Join(M), c, ", ".Join(par), rcscope.inits(init), tx));
                @out = new Lst<Nd> { $"(({c}*){name})->{c}::{c}({", ".Join(args)});" } + K;       // not `new`: that keeps the place in a cell
            }
            if (ret != "void" && !any(@out, n => n.line && n.h.StartsWith("return "))) @void = true;
            return each(write(@out), tx => re.sub($@"\(s8\){me}\b|\b{me}\b", name, tx));
        }

        static readonly Rx ONCE = re.compile(@"^if \(\(DAT_([0-9a-f]+) & (\d+)\) == 0\) \{$"), NAMED = re.compile(@"\bDAT_([0-9a-f]+)\b");
        /// <summary>`static T x(..);` in a function: the front end writes `if (!(guard &amp; bit)) { guard |= bit; construct; atexit(..); }` with the state that takes the bit back (rceh kind guard),
        /// one guard for 32 objects, bits in their order.  The block L[i] becomes the declaration, its statements the constructor, x keeps its address in its name.  Null: not this form
        /// (option RCOBJ_static)</summary>
        Lst<Nd>? @static(Lst<Nd> L, long i, string later) {
            if (!rcdtor.on("static") || ONCE.match(L[i].h) is not { } o || L[i].e is not null || L[i].b is not { Count: >= 2 } B) return null;
            long g = int64(o.g(1), 16), bit = int64(o.g(2));
            long k = next(range(B.Count).Where(j => B[j] is Region q && S[q.k].kind == "guard"), -1);
            if (k < 0 || S[((Region)B[k]).k] is not { } s || s.glob != g || s.n != bit) return null;
            var front = B.Cut(null, k).Where(q => !(q.line && q.h == $"DAT_{o[1]} = DAT_{o[1]} | {bit};")).ToLst();
            if (front.Count > 0 || k + 1 != B.Count) throw new Fail("local static with more around it");
            var K = ((Region)B[k]).L.Copy(); bool exit = false; Lst<long> X = [];
            if (K.Count > 0 && K[-1].line && re.match(@"^(?:x\d+_)?FUN_[0-9a-f]+\(\(s8\)&?FUN_([0-9a-f]+)\);$", K[-1].h) is { } at) { exit = true; X = exitof(int64(at.g(1), 16)); K = K.Cut(null, -1); }
            var N = NAMED.findall(flat(K)).Select(q => int64((string)q, 16)).Where(q => q != g && rcpe.image().variable(q)).ToLst();
            if (any(N, q => any(X, a => abs(q - a) < 1024))) N = N.Where(q => any(X, a => abs(q - a) < 1024)).ToLst();
            if (N.Count == 0) throw new Fail("local static without a name");
            long x = min(N);
            long hi = Enumerable.Max(N.Where(q => q >= x && q < x + 4096 && (g < x || q < g)).Append(x)) + 8;
            string me = "a91", c;
            n += 1; c = $"T{n}"; type[me] = "s8";
            K = laid(K, x, hi, me);
            var K2 = L.Cut(i + 1);
            var (M, init, par, args, own) = klass(c, K, me, "g", flat(K2) + "\n" + later, hi - x);
            own = write(own, flat(K2) + "\n" + later);
            var (bp, ba, tx) = this.body(own, me, 0, flat(K2) + "\n" + later);
            rcscope.more(par, args, bp, ba);
            structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s }%s };", c, " ".Join(M), c, ", ".Join(par), rcscope.inits(init), tx, exit ? $" ~{c}();" : ""));
            string name = F("DAT_%x", x), decl = $"static {c} {name}" + (args.Count > 0 ? $"({", ".Join(args)});" : ";");
            var rest = each(laid(K2, x, hi, me), t => re.sub($@"\(s8\){me}\b|\b{me}\b", $"(s8)&{name}", t));
            return L.Cut(null, i) + new Lst<Nd> { decl } + rest;
        }
        /// <summary>the variables an exit function names: the object it destroys or its members, and others</summary>
        static Lst<long> exitof(long va) {
            Lst<long> x = [];
            try {
                foreach (var q in rceh.funclet(va).Item4) {
                    var m = re.search(@"\[rip ([+-]) (0x[0-9a-f]+)\]", str(q));
                    if (m is null) continue;
                    long a = q.addr + q.raw.Count + int64(m.g(2), 16) * (m[1] == "+" ? 1 : -1);
                    if (rcpe.image().variable(a)) x.Add(a);
                }
            } catch (Exception e) when (e is ValueError or ArgumentException) { }
            return x;
        }
        /// <summary>the data from g to hi, named by its addresses, as places behind the address me</summary>
        Lst<Nd> laid(Lst<Nd> L, long g, long hi, string me) {
            foreach (string h in head) {
                var m = re.match(@"^extern (?:""C"" )?(\w+) DAT_([0-9a-f]+)(\[\])?;$", h);
                if (m is null || !(g <= int128(m.g(2), 16) && int128(m.g(2), 16) < hi)) continue;
                long d = int64(m.g(2), 16) - g;
                string x = "DAT_" + m.g(2), at = d != 0 ? $"(s8){me} + {d}i64" : "(s8)" + me, t = m.g(1);
                L = each(L, tx => {
                    tx = re.sub($@"(?<=[(])\(s8\)&?{x}(?=[,)])|(?<=, )\(s8\)&?{x}(?=[,)])", at, tx);
                    string b = d != 0 ? $"({at})" : at;
                    tx = re.sub($@"\(s8\)&?{x}\b|&{x}\b", b, tx);
                    return re.sub($@"\b{x}\b", $"*({t}*){b}", tx);
                });
            }
            return L;
        }

        /// <summary>f applied to every line of a tree</summary>
        // rcscope.py:948
        public Lst<Nd> each(Lst<Nd> L, Func<string, string> f) {
            Lst<Nd> @out = [];
            foreach (var n in L) {
                if (n.line) @out.Add(f(n.h));
                else if (n.block) {
                    string h = f(n.h); var b = each(n.b!, f); var e = n.e is null ? null : each(n.e, f);
                    @out.Add(new Nd(h, b, e, Py.on(n.z) ? f(n.z) : n.z!));
                }
                else if (n is Region r) @out.Add(new Region(r.k, Py.on(r.at) ? f(r.at) : r.at) { anew = r.anew, L = each(r.L, f) });
                else @out.Add(n);
            }
            return @out;
        }

        // ---- an object that lies elsewhere: a member or a base of another object, a pointer
        /// <summary>the variable that holds the address the cleanup code of the region L[i] uses</summary>
        // rcscope.py:965
        public string based(Lst<Nd> L, long i) {
            string at = ((Region)L[i]).at!, p = re.sub(rcscope.CASTS, "", at);
            if (rcscope.NAME.fullmatch(p) is not null) return p;
            throw new Fail("pointer of a destructor: " + at);
        }

        /// <summary>(variable, offset) of an address, variables that are set once put through; None when it is something else</summary>
        // rcscope.py:972
        public (string, long)? where(string tx) {
            if (env is null) {
                Counter<string> n = new(); env = new();
                foreach (string x in flat(tree).SplitBy("\n")) {
                    var m = re.match(@"^(v\d+) = (.*);$", x);
                    if (m is not null) {
                        n[m.g(1)] += 1;
                        env[m.g(1)] = m.g(2);
                    }
                }
                env = new(env.Items.Where(q => n[q.k] == 1 && re.fullmatch(@"[-+() \d]+", re.sub(@"\((?:s8|u8|P)\)|i64|\b[av]\d+\b", "", q.v)) is not null));
            }
            for (int k = 0; k < 6; k++) {
                string q = rcscope.NAME.sub(m => env.TryGet(m.g(), out var e) ? $"({e})" : m.g(), tx);
                if (q == tx) break;
                tx = q;
            }
            return rcdtor.place(tx);
        }

        /// <summary>the lifted destructor the cleanup code of the state calls, null when it calls something else</summary>
        static rcdtor.Body? sc_dtor(State s) => re.match("^0x[0-9a-f]+$", s.call ?? "") is not null ? rcdtor.body(s.call!) : null;

        /// <summary>how many statements of `rest` are the copy of the destructor the cleanup code calls, for the object at var; None: none</summary>
        // rcscope.py:990
        public long? spot(Lst<Nd> rest, string var, State s) {
            var at = where($"(s8){var} + {s.add}i64");
            var B = sc_dtor(s);
            if (at is null || B is null) return null;
            foreach (var C in new[] { B, B.drop() }) {
                long? n = C?.placed(rest, at.Value, where, head + structs);
                if (Py.on(n)) return n;
            }
            return null;
        }

        /// <summary>does the object of the region L[i] die behind it: the destructor of the cleanup code is called there, or its copy stands there</summary>
        // rcscope.py:1002
        public bool dying(Lst<Nd> L, long i, string p) {
            var s = S[((Region)L[i]).k];
            var rest = rcscope.stay(L.Cut(i + 1));
            string a = $@"\(s8\){p}" + (s.add != 0 ? $@" \+ {s.add}i64" : "");
            if (Py.on(rest) && rest[0].line && re.match($@"^(?:return )?(?:\(\w+\))?(?:x\d+_)?FUN_{s.call!.Cut(2)}\({a}\);$", rest[0].h) is not null) return true;
            if (Py.on(spot(rest, p, s))) return true;
            var B = sc_dtor(s);
            return B is null && any(rest, n => n.line);
        }

        /// <summary>a constructor expanded in the function: the cleanup code destroys the bases and members that are complete, and nothing
        /// destroys the object behind it: `((T*)p)->T::T(..);`  -> (index behind it, list)</summary>
        // rcscope.py:1014
        public (long, Lst<Nd>) @implicit(Lst<Nd> L, long i, string p, Val cell, string later) {
            long j = i;
            while (j != 0 && L[j - 1].line) {
                var m = STORE.match(L[j - 1].h);
                var q = CALL.match(L[j - 1].h);
                string? a = m is not null ? (Py.on(m[2]) ? m[2] : m[3]) :
                    q is not null && Py.on(q[4]) && !Py.on(q[1]) && !Py.on(q[2]) ? re.sub($"^{rcscope.CAST}", "", rcdtor.split(q.g(4))[0]) : null;
                if (a != p) break;
                j -= 1;
            }
            var rest = L.Cut(i + 1);
            string z = flat(rest) + "\n" + later;
            n += 1;
            string c = $"K{n}";
            var (M, init, par, args, own) = klass(c, L.Cut(j, i + 1), p, cell, z);
            own = write(own, z);
            var (bp, ba, tx) = this.body(own, p, 0, z);
            rcscope.more(par, args, bp, ba);
            structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s } };", c, " ".Join(M), c, ", ".Join(par), rcscope.inits(init), tx));
            return (j, L.Cut(null, j) + new Lst<Nd> { $"{through(c, p, (Region)L[i])}{c}::{c}({", ".Join(args)});" } + rest);
        }

        /// <summary>statements of a destructor: a value read from the object in front of them is read again there (the compiler had forwarded it)</summary>
        // rcscope.py:1040
        public Lst<Nd> again(Lst<Nd> L, string var) {
            if (!rcdtor.on("again")) return L;
            string tx = flat(tree), Q = flat(L);
            foreach (string v in once(re.findall(@"\bv\d+\b", Q))) {
                var E = re.findall($@"(?m)^{v} = (.*);$", tx).Select(e => re.sub(rcscope.CASTS, "", e)).ToSet();
                if (E.Count != 1 || re.search($@"(?m)^{v} = ", Q) is not null) continue;
                string e = E.Pop();
                if (re.match($@"^\*\(\w+\*\)(?:\(s8\){var}|\(\(s8\){var} \+ \d+i64\))$", e) is not null) L = each(L, t => re.sub($@"\(s8\){v}\b|\b{v}\b", _ => e, t));
            }
            return L;
        }

        /// <summary>the address of a frame object in the cell the cleanup code reads, when the text has a variable there because something else
        /// uses the cell too (an empty argument whose address is taken)</summary>
        // rcscope.py:1054
        public string? aimed(Lst<Nd> L, long i, State s) {
            string? v = rcdtor.on("pinobj") ? _named.TryGet(new Id(s), out string own) ? own : frame.Items.Where(q => s.cell == q.v.Item1).Select(q => q.k).FirstOrDefault() : null;
            if (Py.on(v)) for (long j = i - 1; j >= 0; j--) {
                var m = L[j].line ? re.match($@"^{v} = ((?:\((?:s8|P)\))*&v\d+);$", L[j].h) : null;
                if (m is not null) {
                    L[j] = "";
                    return m.g(1);
                }
            }
            return null;
        }

        /// <summary>the cleanup code of the region L[i] has the address of a frame object: the object behind a pointer, written with its name</summary>
        // rcscope.py:1065
        public Lst<Nd> pinned(Lst<Nd> L, long i, string later) {
            string v = re.sub($"^(?:{rcscope.CAST})+&", "", ((Region)L[i]).at!), me = "v9" + v.Cut(1), text = "\n".Join(head + structs);

            string f(string tx) {
                tx = re.sub($@"&{v}\b", me, re.sub($@"\(s8\)&{v}\b", "(s8)" + me, tx));
                return re.sub($@"\b{v}\.o(\d+)\b", m => {
                    var t = re.search(F(@"struct U_%s \{[^{}]*?(\w+) o%s;", v, m[1]), text);
                    if (t is null) throw new Fail("field of a frame object");
                    return $"*({t[1]}*){(m[1] != "0" ? $"((s8){me} + {m[1]}i64)" : "(s8)" + me)}";
                }, tx);
            }
            if (decl.Contains($"P {me};")) throw new Fail("frame object of a plain type");      // been here before: the address is still the object's (a text with another cast in front of it)
            L = each(L, f);
            if (rcscope.word(v, flat(L))) throw new Fail("frame object of a plain type");
            type[me] = "s8";
            decl = decl + new Lst<string> { $"P {me};" };     // the place is a variable: the parameter or the temporary the caller fills

            string h(string tx) {
                tx = re.sub($@"\(s8\){me}\b|(?<!\*\))\b{me}\b", "(s8)&" + v, tx);
                return rcscope.word(me, tx) ? $"{me} = (P)&{v};\n{tx}" : tx;
            }
            return each(write(L, later), h);
        }

        /// <summary>L without the moves between the halves of a variable, and without halves nobody reads any more</summary>
        // rcscope.py:1091
        public Lst<Nd> split(Lst<Nd> L) {
            L = rcscope.halves(L);
            while (true) {
                string tx = flat(L);
                var D = once(rcscope.SET.findall(tx)).Where(v => v[0] == 'v' && !frame.Has(v) && !kept.Values.Contains(v) &&
                    re.findall($@"\b{v}\b", tx).Count == re.findall($@"(?m)^{v} = (?:{rcscope.CAST})*[av]\d+;$", tx).Count).ToLst();
                if (!Py.on(D)) return L;
                L = each(L, t => any(D, v => t.StartsWith(v + " = ")) ? "" : t);
                L = empty(L);
            }
        }

        // rcscope.py:1103
        public Lst<Nd> empty(Lst<Nd> L) {
            Lst<Nd> @out = [];
            foreach (var x in L) {
                var n = x;
                if (n.line && n.h == "") continue;
                if (n is Region r) n = new Region(r.k, r.at) { anew = r.anew, L = empty(r.L) };
                else if (n.block) n = new Nd(n.h, empty(n.b!), n.e is null ? null : empty(n.e), n.z!);
                @out.Add(n);
            }
            return @out;
        }

        // ---- variables the pieces read, try blocks
        static readonly Rx sc_PINNED = re.compile(@"^(?:x\d+_)?FUN_ea([0-9a-f]{2})\((.*)\);$");
        static readonly Rx WITHIN = re.compile(@"\b(v\d+) = ((?:[^(),]|\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\))*), (?:x\d+_)?FUN_ea([0-9a-f]{2})\((?:\((?:s8|P)\))*\1\)");
        /// <summary>stores into a cell a handler reads that stand inside of a condition: `(v = new .., store(v), v == 0)`, and a store of a constant right behind `v = constant;`.  Both are the
        /// one variable v, whose every value goes to its cell because the handler reads it (the allocation of a container with its `try` behind it).  The marks inside lose their place, the
        /// constant becomes v.  Only when every store of the cell is one of v (option RCOBJ_within)</summary>
        void within(Lst<string> B, Lst<string> @out, Lst<(long i, long c, string e)> P, Set<long> C) {
            Dict<long, Set<string>> N = new();
            foreach (string b in B) foreach (var m in WITHIN.finditer(b)) N.SetDefault(cells[int64(m.g(3), 16)], () => []).Add(m.g(1));
            foreach (var (c, V) in N.Items) {
                if (!C.Has(c) || V.Count != 1) continue;
                string v = min(V);
                var Q = range(P.Count).Where(k => P[k].c == c).ToLst();
                if (Q.Count == 0 || !all(Q, k => P[k].e == v || P[k].i > 0 && re.fullmatch($@"{v} = {rcscope.CAST}*{re.escape(P[k].e)};", B[P[k].i - 1]) is not null)) continue;
                foreach (long k in Q) {
                    P[k] = (P[k].i, c, v);
                    @out[P[k].i] = re.sub(@"\(.*\);$", _ => $"({v});", B[P[k].i]);
                }
                foreach (long i in range(@out.Count)) @out[i] = WITHIN.sub(m => m.g(1) == v && cells[int64(m.g(3), 16)] == c ? $"{v} = {m.g(2)}" : m[0]!, @out[i]);
            }
        }

        /// <summary>lines: the store of a variable into a cell a handler reads, when the variable changes later without another store: the cell
        /// is a variable of its own (the start of a range that is destroyed again)</summary>
        // rcscope.py:1118
        public Lst<string> older(Lst<string> B) {
            Set<long> C = x is not null && rcdtor.on("try") ? rceh.caught(va) : [];
            Dict<long, string> H = Py.on(C) ? rceh.homes(va) : new();
            kept = new();
            Lst<(long i, long c, string e)> P = [];
            foreach (var (i, b) in enumerate(B)) if (sc_PINNED.match(b) is M m) P.Add((i, cells[int64(m.g(1), 16)], re.sub(@"^(?:\((?:s8|P)\))+", "", m.g(2))));
            var @out = B.Copy();
            if (rcdtor.on("within")) within(B, @out, P, C);
            foreach (long c in sorted(set(P.Select(p => p.c).Where(C.Has)))) {
                var Q = P.Where(p => p.c == c).Select(p => (p.i, p.e)).ToLst();
                var V = Q.Select(q => q.e).ToSet();
                string v = min(V);
                var S = range(B.Count).Where(i => V.Count == 1 && re.match($@"^{re.escape(v)} = ", B[i]) is not null).ToLst();
                bool z = H.Has(c) && Py.on(S) && re.match($@"^{re.escape(v)} = {rcscope.CAST}*a{fdiv(c, 8) - 1};$", B[S[0]]) is not null;
                S = z ? S.Cut(1) : S;
                bool name = V.Count == 1 && rcscope.NAME.fullmatch(v) is not null;
                if (name && all(S, i => any(Q, q => i < q.i && !any(S, k => i < k && k < q.i)))) continue;
                string w = $"v{600 + kept.Count}";
                kept[c] = w;
                type[w] = name ? type.Get(v) ?? "s8" : "s8";
                decl = decl + new Lst<string> { $"{type[w]} {w};" };
                foreach (var (i, e) in Q) @out[i] = $"{w} = {(e == v && type[w] == type.Get(v) ? e : $"({type[w]}){e}")};";
            }
            return @out;
        }

        /// <summary>a variable that is stored into the home of a parameter, which the function itself has filled in front of its prologue, is
        /// that parameter: `v = aK;` at the start and a name of its own came from the lifter</summary>
        // rcscope.py:1144
        public Lst<Nd> homed(Lst<Nd> L) {
            Dict<long, string> H = x is not null ? rceh.homes(va) : new();
            Dict<long, Lst<string>> cand = new(held.Items.Where(q => H.Has(q.k)));
            if (x is not null && Py.on(x.tries))              // the loops of a try block step their parameters themselves
                foreach (string q in par) {
                    string a = rcscope.NAME.findall(q)[-1];
                    var m = L.Where(n => n.line).Select(n => re.match($@"^(v\d+) = {rcscope.CAST}*{a};$", n.h)).Where(m => m is not null).Select(m => m!.g(1)).ToLst();
                    long c = 8 * int64(a.Cut(1)) + 8;
                    if (m.Count == 1 && !cand.Has(c) && re.findall($@"(?m)^{m[0]} = ", flat(L)).Count > 1) cand[c] = [m[0]];
                }
            foreach (var (c, V) in cand.Items) {
                string a = $"a{fdiv(c, 8) - 1}";
                var W = V.Where(v => v != a).ToSet();
                if (!type.Has(a) || W.Count != 1 || re.fullmatch(@"v\d+", min(W)) is null) continue;
                string v = W.Pop();
                long i = next(range(L.Count).Where(i => L[i].line && re.match($@"^{v} = {rcscope.CAST}*{a};$", L[i].h) is not null), -1);
                if (i < 0 || rcscope.word(a, flat(L.Cut(null, i) + L.Cut(i + 1))) || !type.Has(v)) continue;
                var T = held.Items.Where(q => q.k != c && q.v.ToSet() == new Set<string> { a }).Select(q => q.k).ToLst();
                foreach (long d in T) {                       // another cell keeps what the parameter was at the start
                    kept[d] = $"v{600 + kept.Count}";
                    type[kept[d]] = type[v];
                    decl = decl + new Lst<string> { $"{type[v]} {kept[d]};" };
                }
                L = L.Cut(null, i) + T.Select(d => new Nd($"{kept[d]} = {a};")).ToLst() + each(L.Cut(i + 1), tx => re.sub($@"\b{v}\b", a, tx));
                type[a] = type[v];
                par = par.Select(q => rcscope.last(q) == a ? $"{type[v]} {a}" : q).ToLst();
                decl = decl.Where(d => re.search($@"\b{v};$", d) is null).ToLst();
                if (held.Has(c)) {
                    held[c] = V.Select(_ => a).ToLst();
                    pins[c] = a;
                }
            }
            return L;
        }

        /// <summary>parameters nobody uses: such a parameter keeps its home, that of a parameter which lives in a register is given to the first
        /// variable that needs a cell.  A cell of the compiler above homes that stand empty, or below the frame, tells how many there are.
        /// MdmInitParamShadowUsage 1008f910 with MdmAddDummyParams 1008fb20: homes of parameters that do not exist are free for variables, up to four; ColorStackElements 100e1b40 takes the first free one.
        /// A register saved in such a home says nothing: MdmCalculateFrameInfo 1006c4c0 uses the homes nothing mentions, whether the parameter exists or not</summary>
        // rcscope.py:1178
        public void unused() {
            long n = par.Count;
            var N = x is not null && rcdtor.on("unused2") ? rceh.newcells(va) : new();
            var U = x is not null && rcdtor.on("unused") ? sorted(set(held) | set(kept) | N).Where(c => !(rceh.homes(va).Has(c) && fdiv(c, 8) <= n)).ToLst() : [];
            if (!Py.on(U) || n > 3 || any(enumerate(par), q => rcscope.last(q.x) != $"a{q.i}")) return;
            U.Extend(frame.Values.Where(q => q.Item2 <= 8).Select(q => q.Item1));
            long top = min(U) < 0 ? 40 : max(U);
            var E = new Lst<long> { 8, 16, 24, 32 }.Where(c => c < top && fdiv(c, 8) > n && !U.Contains(c) && !(rcdtor.on("unused2") ? rceh.cells(va).Item1.Has(c) || rceh.cells(va).Item2.Has(c) : rceh.taken(va).Has(c))).ToLst();
            foreach (long i in range(n, Py.on(E) ? fdiv(max(E), 8) : 0)) {
                par = par + new Lst<string> { $"s8 a{i}" };
                type[$"a{i}"] = "s8";
            }
        }

        // ---- class parameters taken by value
        /// <summary>the function destroys its class parameters: such a state is entered before anything is called, its cell is the home of the
        /// parameter, which the function fills in front of its prologue, and the destructor stands behind it (called or expanded).
        /// The last parameter has the outermost state</summary>
        // rcscope.py:1193
        public Lst<Nd> given(Lst<Nd> L) {
            var H = rceh.homes(va); bool done = false;
            while (true) {
                long i = next(range(L.Count).Where(i => L[i] is Region), -1);
                var s = i >= 0 ? S[((Region)L[i]).k] : null;
                string? v = s is not null && s.kind == "ptr" && s.cell != "g" && (H.Has((long)s.cell) || s.cell >= 40) && s.add == 0 && (s.cell != 8 || own) ? $"a{fdiv((long)s.cell, 8) - 1}" : null;
                if (v is null || !type.Has(v) || type[v].Contains("U_") || Py.on(rcdtor.calls(flat(L.Cut(null, i)), new()))) {
                    if (!done) throw new Fail("no parameter of a class");
                    return L;
                }
                Fail? why = null; bool hit = false;
                foreach (var B in variants(s!, L.Cut(i))) {
                    var keep = (type.Copy(), par.Copy(), swap.Copy());
                    try {
                        var M = L;
                        L = attempt(() => givenone(M, i, s!, v, B));
                        done = hit = true;
                        break;
                    }
                    catch (Fail e) {
                        (type, par, swap) = keep;
                        why ??= e;
                    }
                }
                if (!hit) throw why!;
            }
        }

        // rcscope.py:1220
        public Lst<Nd> givenone(Lst<Nd> L, long i, State s, string v, Val B) {
            L = turned(L, v, B);
            var (r, after) = ((Region)L[i], L.Cut(i + 1));
            var body = L.Cut(null, i) + ways(r.L, r.k, B, v, new(), flat(after), s);
            if (falls(body)) {
                var f = copy(B, s, after, v, new(), "");
                if (f is null && !dead(body) || f is not null && Py.on(f.put)) throw new Fail("copy of the destructor");
                if (f is not null) { @void |= f.@void; after = f.rest; }
            }
            if (any(after, n => !n.line || !n.h.StartsWith("return"))) throw new Fail("code behind a parameter");
            swap[new Id(s)] = B;
            string c = klasse(v, s, "param", default).Item1.Words()[0];
            par = par.Select(q => rcscope.last(q) == v ? $"{c} {v}" : q).ToLst();
            return body + after;
        }

        /// <summary>the statements with the object v itself in place of its address; its type gets a field for every place that is used</summary>
        // rcscope.py:1237
        public Lst<Nd> turned(Lst<Nd> L, string v, Val B) {
            string tx = flat(L);
            if (re.search($@"(?m)^{v} = ", tx) is not null) throw new Fail("the address of a parameter changes");
            string q = B == "call" ? tx : tx + "\n" + re.sub(@"\ba0\b", v, rcdtor.text(B.As<rcdtor.Body>()!.flat));
            Dict<long, Set<string>> types = new();             // {offset: types it is used with}, {offset: type of its field}
            Dict<long, string?> fields = new();
            string me = $@"\*\((\w+)\*\)(?:\(s8\){v}\b(?! \+)|{v}\b|\((?:\(s8\))?{v} \+ (\d+)i64\))";
            foreach (var m in re.finditer(me, q)) types.SetDefault(int64(m[2] ?? "0"), () => []).Add(m.g(1));
            long at = 0; Lst<string> body = [];
            foreach (long o in sorted(types)) {
                string t = min(types[o]);
                bool one = types[o].Count == 1 && rcdtor.SIZE.Has(t);
                long z = rcdtor.SIZE.Get(t, 0);
                if (one && o >= at) {
                    if (o > at) body.Add($"char p{at}[{o - at}];");
                    body.Add($"{t} o{o};");
                    at = o + z;
                }
                fields[o] = one && at == o + z ? t : null;
            }
            long end = max(new Lst<long> { 16 } + types.Select(o => fdiv(o + 15, 8) * 8).ToLst());
            if (end > at) body.Add($"char p{at}[{end - at}];");
            head.Add(F("struct U_%s { %s };", v, " ".Join(body)));
            type[v] = "U_" + v;

            string g(M m) {
                long o = int64(m[2] ?? "0");
                return fields[o] == m[1] ? $"{v}.o{o}" : o != 0 ? $"*({m[1]}*)((s8)&{v} + {o}i64)" : $"*({m[1]}*)(s8)&{v}";
            }
            return each(L, t => re.sub($@"\(s8\){v}\b(?!\.)|(?<!&)\b{v}\b(?!\.)", "(s8)&" + v, re.sub(me, g, t)));
        }

        /// <summary>the variable whose value lies in the frame cell c when a piece runs</summary>
        // rcscope.py:1270
        public string holder(long c) {
            if (kept.TryGet(c, out var k)) return k;
            var V = set(held.Get(c, []));
            string a = $"a{fdiv(c, 8) - 1}";
            if (V.Count == 1 && rcscope.NAME.fullmatch(min(V)) is not null) return min(V);
            if (!Py.on(V) && rceh.homes(va).Has(c) && type.Has(a)) return a;
            if (!Py.on(V) && c >= 40 && c % 8 == 0 && type.Has(a) && rcdtor.on("fifth")) return a;   // from the fifth parameter on the caller stored it: no store at the entry shows it
            string? v = frame.Items.Where(q => q.v.Item1 == c).Select(q => q.k).FirstOrDefault();
            if (!Py.on(V) && v is not null) return v;
            if (Py.on(Py.env("RCOBJ_SAY"))) print($"holder: cell {c} held {string.Join(",", V)} homes {string.Join(",", rceh.homes(va))} frame {string.Join(",", frame.Items.Select(q => q.k + "@" + q.v.Item1))} par {string.Join(",", par)}");
            throw new Fail("value for a handler");
        }

        /// <summary>the statements of a try block with its handler: [try node, catch node]</summary>
        // rcscope.py:1285
        public Lst<Nd> tried(Region r, (long, long, long, Lst<(long, long, long, long, long)>) t, string later) {
            var H = t.Item4;
            if (H.Count != 1 || H[0].Item1 != 64) throw new Fail("handler of a type");
            var L = ways_out(r.L, r.k);
            var h = handler(H[0].Item4);
            return [new Nd("try {", write(L, "\n".Join(h) + "\n" + later), null, "}"), new Nd("catch (...) {", rcalt.parse(h), null, "}")];
        }

        /// <summary>L without the marks that leave state k</summary>
        // rcscope.py:1294
        public Lst<Nd> ways_out(Lst<Nd> L, long k) {
            Lst<Nd> @out = [];
            foreach (var x in L) {
                var n = x;
                if (n is Out o && o.k == k) continue;
                if (n.block) n = new Nd(n.h, ways_out(n.b!, k), n.e is null ? null : ways_out(n.e, k), n.z!);
                else if (n is Region r) n = new Region(r.k, r.at) { anew = r.anew, L = ways_out(r.L, k) };
                @out.Add(n);
            }
            return @out;
        }

        /// <summary>declarations of another text added to those of the function -> {name: new name}</summary>
        // rcscope.py:1309
        public Dict<string, string> bring(Lst<string> head, string tag) {
            Dict<string, string> ren = new();
            foreach (string x in head) {
                string h = x;
                var have = this.head + structs;
                if (!Py.on(h.Strip()) || h.StartsWith("typedef", "//", "template") || have.Contains(h)) continue;
                if (h.StartsWith("#include")) {
                    this.head.Insert(0L, h);
                    continue;
                }
                var m = h.StartsWith("extern") ? rcscope.EXTERN.search(h) : rcscope.RECORD.match(h);
                if (m is not null && rcscope.word(m.g(1), "\n".Join(have))) ren[m.g(1)] = tag + m.g(2);
                foreach (var (a, b) in ren.Items) h = re.sub($@"\b{a}\b", b, h);
                structs.Add(h);
            }
            return ren;
        }

        /// <summary>the call `throw;` becomes: _CxxThrowException, wherever this program has it</summary>
        static string THROW => "(?:x\\d+_)?FUN_(?:" + "|".Join(rcpe.throwers().Select(a => F("%x", a))) + ")";

        /// <summary>the statements of a catch piece: lifted like a function whose second argument is the frame of this one</summary>
        // rcscope.py:1329
        public Lst<string> handler(long va) {
            string a = hex(va);
            (Lst<string> head, string, Lst<string> par, Lst<string> decl, Lst<string> B)? lifted;
            try {
                var L0 = new rclow.Lift(a, new());
                var A = rclow.axes(L0);
                lifted = rcobj.split(rcobj.flat(rcread.made(a, new(A.Items.Select(q => (q.k, q.v[0]))), A, L0, new())));
            }
            catch (Exception e) when (e is not SystemExit) { throw new Fail("handler: " + str(e).Cut(null, 40)); }      // not liftable
            if (lifted is not { } w || !Py.on(w.B) || re.match($@"^{THROW}\(0, 0\);$", w.B[-1]) is null) throw new Fail("handler that returns");
            n += 1;
            var ren = bring(w.head.Where(h => re.search($@"\b{THROW}\b", h) is null).ToLst(), $"y{n}_");
            long T = rceh.depth(this.va);
            string f = w.par.Count > 1 ? rcscope.NAME.findall(w.par[1])[-1] : "a1";
            string tx = "\n".Join(w.decl + w.B.Cut(null, -1));
            foreach (var (x, y) in ren.Items) tx = re.sub($@"\b{x}\b", y, tx);
            tx = re.sub(@"\bv(\d+)\b", m => $"v{700 + int64(m.g(1))}", re.sub(@"\ba0\b", "a98", re.sub($@"\b{f}\b", "a99", tx)));
            f = "a99";

            string cell(M m) {
                string v = holder(int64(m[2] ?? "0") - T);
                return m[1] != "s8" ? $"({m[1]})(s8){v}" : "(s8)" + v;
            }
            tx = re.sub($@"\*\((\w+)\*\)(?:\(\(s8\){f} \+ (\d+)i64\)|\(s8\){f}\b(?! \+))", cell, tx);
            if (rcscope.word("a99", tx) || rcscope.word("a98", tx)) throw new Fail("frame of a handler");
            var D = tx.SplitBy("\n").Where(x => DECL.match(x) is not null).ToLst();
            var B = rcalt.lines(whiled(rcalt.parse(tx.SplitBy("\n").Where(x => !D.Contains(x)).ToLst())));
            D = D.Where(d => rcscope.word(rcscope.NAME.findall(d)[-1], "\n".Join(B))).ToLst();
            return D + B + new Lst<string> { "throw;" };
        }

        /// <summary>`if (c) { x = V; do { .. x .. } while (c); }` was `while (c) { .. V .. }`: the loop was turned over and the value taken out</summary>
        // rcscope.py:1365
        public Lst<Nd> whiled(Lst<Nd> L) {
            Lst<Nd> @out = [];
            foreach (var x in L) {
                var n = x;
                if (n.block && n.h.StartsWith("if (") && !Py.on(n.e) && Py.on(n.b) && n.b[-1] is { block: true, h: "do {" } q && q.z == $"}} while ({n.h.Cut(4, -3)});" &&
                    all(n.b.Cut(null, -1), y => y.line && re.match(@"^v\d+ = \(s8\)[av]\d+;$", y.h) is not null)) {
                    var b = q.b!;
                    foreach (var y in n.b.Cut(null, -1)) {
                        var S = y.h.Cut(null, -1).SplitBy(" = "); string v = S[0], e = S[1];
                        b = each(b, tx => re.sub($@"\(s8\){v}\b|\b{v}\b", e, tx));
                    }
                    n = new Nd($"while ({n.h.Cut(4, -3)}) {{", b, null, "}");
                }
                @out.Add(n);
            }
            return @out;
        }
    }
}
