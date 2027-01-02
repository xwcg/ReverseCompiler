using static rcread;

/// <summary>rcmut: one type of the text exchanged for a neighbour, at every place that names one: variables, parameters, the result, the declarations of called functions, casts, loads.
/// The front end puts a conversion wherever two types meet (chapter 02: RdrConvert at assignments, arguments, operands, returns), so each of these types is a decision of its own.  The other rules change a
/// type together with its uses; this one is for texts that are close already, where a single conversion is too many, missing or of the wrong sign.  Whether the text still says the same is decided by the bytes</summary>
public static class rcmut {
    static readonly Dict<string, Lst<string>> NEXT = new([("s1", ["u1", "s4", "u4"]), ("u1", ["s1", "u4", "s4"]), ("s2", ["u2", "s4", "u4"]), ("u2", ["s2", "u4", "s4"]),
        ("s4", ["u4", "s8", "u8", "s1", "u1"]), ("u4", ["s4", "u8", "s8", "u1", "s1"]), ("s8", ["u8", "s4", "u4", "P"]), ("u8", ["s8", "u4", "s4"]), ("P", ["s8", "u8"])]);
    static readonly Lst<string> CASTS = ["s1", "u1", "s2", "u2", "s4", "u4", "s8", "u8"];
    static readonly Rx LOCAL = re.compile(@"^\s*(\w+) (v\d+);$"), CAST = re.compile(@"\(([su][1248])\)"), LOAD = re.compile(@"\*\(([su][1248])\*\)"), HEAD = re.compile(@"^(?:extern ""C"" )?(\w+) (FUN_\w+|rt_fn)\(([^()]*)\);?$"),
        VIRT = re.compile(@"^(struct VC\d+ : .*? )(\w+)( v\()([^()]*)(\).*)$");
    static readonly Rx CALLED = re.compile(@"\b(\w+)\(\*\)\(([^()]*)\)");
    static string flip(string t) => (t[0] == 's' ? "u" : "s") + t[1..];

    /// <summary>a parameter of 8 bytes stays one: LoLoadArgIntoReg 10147ae0 moves as many bytes as the parameter has, and the lifter gives 8 only where the bytes move 8 (rclow, moved8).  Nothing is known for a constant
    /// (`xor r32, r32` and `mov r32, imm` serve both) and for an own parameter that is only handed on</summary>
    static bool narrower(string was, string now) => was is "s8" or "u8" or "P" && now is "s4" or "u4";
    static readonly Rx OPEN = re.compile(@"^(?:\([su][1248]\))*\(?(?:\([su][1248]\))*(?:-?\d+(?:u|i64|ui64)?|a\d+)\)?$");
    /// <summary>is an argument handed over as parameter k one whose width the bytes show?  c: the bracket that opens the arguments</summary>
    static bool shown(string x, long c, long k) {
        long d = 0; foreach (long j in range(c, x.Length)) {
            d += (x.At(j) == '(' ? 1 : 0) - (x.At(j) == ')' ? 1 : 0); if (d != 0) continue;
            var A = rccall.handed(x, c, j + 1); return k < A.Count && !OPEN.Is(x.Cut(A[k].Item1, A[k].Item2).Strip());
        }
        return false;
    }
    /// <summary>the same for every plain call of f in the text</summary>
    static bool shown(Src s, string f, long k) { var rx = re.compile($@"\b{f}\("); return s.body.Any(x => rx.finditer(x).Any(m => shown(x, m.end() - 1, k))); }

    /// <summary>[(kind, name, function)]</summary>
    public static Lst<(string, string, Alt)> alternatives(Src s) {
        Lst<(string, string, Alt)> M = [];
        void body(long i, string was, string now, string name) => M.Add(("mut", name, x => { if (i >= x.body.Count || x.body[i] != was) return null; var o = x.copy(); o.body = list(x.body); o.body[i] = now; return o; }));
        void head(long i, string was, string now, string name) => M.Add(("mut", name, x => { if (i >= x.head.Count || x.head[i] != was) return null; var o = x.copy(); o.head = list(x.head); o.head[i] = now; return o; }));
        foreach (string d in s.decl)
            if (LOCAL.match(d) is M m && NEXT.Get(m.g(1)) is { } T)
                foreach (string t in T) { string now = d.Replace($"{m.g(1)} {m.g(2)};", $"{t} {m.g(2)};"); M.Add(("mut", $"declared {m.g(2)} {t}", x => { if (!x.decl.Contains(d)) return null; var o = x.copy(); o.decl = new(x.decl.Select(y => y == d ? now : y)); return o; })); }
        foreach (var (i, h) in enumerate(s.head)) {
            if (HEAD.match(h) is M m) {
                string f = m.g(2);
                foreach (string t in NEXT.Get(m.g(1)) ?? []) head(i, h, h.Cut(0, m.start(1)) + t + h.Cut(m.end(1)), $"{f} returns {t}");
                var P = m.g(3).SplitBy(",").ToLst();
                foreach (long k in range(P.Count)) {
                    string p = P[k].Strip(), a = p.SplitBy(" ")[0];
                    foreach (string t in NEXT.Get(a) ?? []) { if (narrower(a, t) && shown(s, f, k)) continue; var Q = P.Copy(); Q[k] = P[k].Replace(a + (p == a ? "" : " "), t + (p == a ? "" : " ")); head(i, h, h.Cut(0, m.start(3)) + ",".Join(Q) + h.Cut(m.end(3)), $"{f} parameter {k} {t}"); }
                }
            }
            else if (VIRT.match(h) is M v) {
                foreach (string t in NEXT.Get(v.g(2)) ?? []) head(i, h, v.g(1) + t + v.g(3) + v.g(4) + v.g(5), $"virtual {i} returns {t}");
                var P = v.g(4).SplitBy(",").ToLst();
                foreach (long k in range(P.Count)) foreach (string t in NEXT.Get(P[k].Strip()) ?? []) { var Q = P.Copy(); Q[k] = (k > 0 ? " " : "") + t; head(i, h, v.g(1) + v.g(2) + v.g(3) + ",".Join(Q) + v.g(5), $"virtual {i} parameter {k} {t}"); }
            }
        }
        foreach (var (i, y) in enumerate(s.body)) {
            foreach (var m in CAST.finditer(y)) {
                string t = m.g(1); Lst<string> T = [flip(t)]; long k = CASTS.IndexOf(t);
                if (t[1] is '1' or '4') T.Add(t[0] + (t[1] == '1' ? "4" : "8"));
                if (t[1] is '8') T.Add(t[0] + "4");
                // an address keeps 8 bytes: `(u4)&v` cuts the pointer, a text of another meaning (fr.cpp fr3: the search kept `f((u4)&v2)`)
                if (y.Cut(m.end()).TrimStart().StartsWith("&")) T = new(T.Where(n => n[1] == '8'));
                foreach (string n in T) body(i, y, y.Cut(0, m.start(1)) + n + y.Cut(m.end(1)), $"cast {i}:{m.start(1)} {n}");
                body(i, y, y.Cut(0, m.start()) + y.Cut(m.end()), $"no cast {i}:{m.start(1)}");
            }
            foreach (var m in CALLED.finditer(y)) {      // the type of a function called through a pointer
                long args = opened(y, m.end());
                foreach (string t in NEXT.Get(m.g(1)) ?? []) body(i, y, y.Cut(0, m.start(1)) + t + y.Cut(m.end(1)), $"called {i}:{m.start(1)} returns {t}");
                var P = m.g(2).SplitBy(",").ToLst();
                foreach (long k in range(P.Count)) foreach (string t in NEXT.Get(P[k].Strip()) ?? []) { if (narrower(P[k].Strip(), t) && args >= 0 && shown(y, args, k)) continue; var Q = P.Copy(); Q[k] = (k > 0 ? " " : "") + t; body(i, y, y.Cut(0, m.start(2)) + ",".Join(Q) + y.Cut(m.end(2)), $"called {i}:{m.start(1)} parameter {k} {t}"); }
            }
            foreach (var m in LOAD.finditer(y)) {
                body(i, y, y.Cut(0, m.start(1)) + flip(m.g(1)) + y.Cut(m.end(1)), $"load {i}:{m.start(1)} {flip(m.g(1))}");
                body(i, y, y.Cut(0, m.start(1)) + "volatile " + y.Cut(m.start(1)), $"load {i}:{m.start(1)} volatile");
            }
        }
        foreach (var (i, y) in enumerate(s.body)) {
            // a store of 0: two stores of half the size, joined by the late optimizer (constant stores side by side, chapter 19a; the zero stands in a register then)
            if (ZERO.match(y) is M z) {
                long n = int64(z.g(1)); string h = "u" + n / 2, a = z.g(2);
                M.Add(("mut", $"two stores for {i}", x => { if (i >= x.body.Count || x.body[i] != y) return null; var o = x.copy(); o.body = x.body.Cut(0, i) + [$"*({h}*)({a}) = 0;", $"*({h}*)((s8)({a}) + {n / 2}i64) = 0;"] + x.body.Cut(i + 1); return o; }));
            }
            // x != 0 and x == 0 as x > 0 and x <= 0 without a sign: PpSsaNotUseCarryOverflow 10080510 makes the first of the second, folds for == and != have passed it by then
            foreach (var m in NIL.finditer(y)) {
                long e = m.start(), d = 0, b = e - 1;
                while (b >= 0) { char c = y.At(b); d += c is ')' or ']' ? 1 : c is '(' or '[' ? -1 : 0; if (d < 0 || d == 0 && b >= 2 && y.Cut(b - 2, b + 1) is "&& " or "|| ") break; b--; }
                if (d >= 0 && b < 0) continue;
                string x = y.Cut(b + 1, e).Strip(), u = m.g(2).EndsWith("i64") ? "u8" : "u4"; if (x == "") continue;
                body(i, y, y.Cut(0, b + 1) + $"({u})({x}) {(m.g(1) == "!=" ? ">" : "<=")} 0" + y.Cut(m.end()), $"{(m.g(1) == "!=" ? "above" : "not above")} 0 at {i}:{e}");
            }
            // a bound that stands one further with the other relation
            foreach (var m in BOUND.finditer(y)) {
                Int c = num(m.g(2)); string r = m.g(1); var (r2, c2) = r switch { "<" => ("<=", c - 1), "<=" => ("<", c + 1), ">" => (">=", c + 1), _ => (">", c - 1) };
                body(i, y, y.Cut(0, m.start(1)) + r2 + " " + c2 + (m[3] ?? "") + y.Cut(m.end()), $"bound {i}:{m.start(1)}");
            }
        }
        return M;
    }
    /// <summary>the bracket that opens the arguments behind `((R(*)(T, ..))f)`: position e stands behind the types</summary>
    static long opened(string x, long e) {
        long d = 1; foreach (long j in range(e, x.Length)) { d += (x.At(j) == '(' ? 1 : 0) - (x.At(j) == ')' ? 1 : 0); if (d == -1) return j + 1 < x.Length && x.At(j + 1) == '(' ? j + 1 : -1; }
        return -1;
    }
    static readonly Rx ZERO = re.compile(@"^\*\([su]([248])\*\)(.*) = (?:\([su][248]\))?0(?:u|i64|ui64)?;$"), NIL = re.compile(@" (!=|==) (?:\([su]\d\))*(0(?:u|i64|ui64)?)(?![\w.])"),
        BOUND = re.compile(@" (<=?|>=?) (-?\d+)(u|i64|ui64)?(?![\w.])");
    static Int num(string t) => Int.Parse(t);
}
