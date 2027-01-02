using System.Numerics;
/// <summary>rclow: stage C of the reverse compiler: machine code back to a list the optimizer could have ended with.
/// 
///     lift(addr, opts) -> F       F: the format of rcil0.capture, printed by rcil2c.Printer
/// 
/// What the passes behind the optimizer did to the list, and how it is undone here:
///   Lower                  an operator became a machine operation; its first operand is copied into the result register
///                          -> one statement per instruction, copies put through
///   LoProcessFormalParams  incoming registers are copied into the parameters' registers -> copies put through
///   NColor                 variables and temporaries got registers and frame slots, one register serves many of them
///                          -> webs: definitions joined by the uses they reach
///   LoFinalLower           prologue, epilogue, saved registers -> dead once registers are webs
///   Schedule               order inside a block by the dependence graph -> a value with one reader goes back to it
///   flow opts              returns joined behind one epilogue -> a return at the end of every way there
/// 
///   rclow show ADDR [key=value ..]        statements, text, comparison with the game
///   rclow cmp ADDR.. [asm=1]              the lifted text beside the text of the compiler's own list
///   rclow rt SAMPLE.. [key=value ..]      every function of the samples; results in runs/low/&lt;tag>.jsonl</summary>
public static partial class rclow {
    static readonly bool UNSIGNED = (System.Environment.GetEnvironmentVariable("RCLOW_unsigned") ?? "1") != "0";
    public static readonly Dict<string, (long, long)> REL = new() { ["e"] = (1, 0), ["ne"] = (2, 0), ["l"] = (3, 1), ["g"] = (4, 1), ["le"] = (5, 1), ["ge"] = (6, 1), ["b"] = (3, 2), ["a"] = (4, 2), ["be"] = (5, 2), ["ae"] = (6, 2) };
    public static readonly Dict<long, long> INV = new() { [1] = 2, [2] = 1, [3] = 6, [6] = 3, [4] = 5, [5] = 4 };
    public static readonly Dict<string, string> NCC = new(new[] { "e ne", "l ge", "le g", "b ae", "be a", "s ns", "p np", "o no" }.Select(p => p.Words()).SelectMany(p => new[] { (p[0], p[1]), (p[1], p[0]) }));
    public static readonly Dict<long, long> SWAP = new() { [1] = 1, [2] = 2, [3] = 4, [4] = 3, [5] = 6, [6] = 5 };
    public const long ADD = 0x52c, SUB = 0x52d, MUL = 0x52e, SHL = 0x530, AND = 0x531, OR = 0x532, XOR = 0x533, DIV = 0x534, REM = 0x535, SHR = 0x537, NEG = 0x516, NOT = 0x515;
    public static readonly Dict<long, long> LOG = new() { [1] = 0, [2] = 1, [4] = 2, [8] = 3 };
    /// <summary>classes of the vector types</summary>
    public static readonly Lst<long> VCL = [12, 13, 14];
    public static readonly Dict<long, string> LOADU = new() { [12] = "_mm_loadu_ps", [13] = "_mm_loadu_pd", [14] = "_mm_loadu_si128" };
    public static readonly Dict<long, string> STOREU = new() { [12] = "_mm_storeu_ps", [13] = "_mm_storeu_pd", [14] = "_mm_storeu_si128" };
    public static readonly Dict<long, string> SSOP = new() { [ADD] = "_mm_add_ss", [SUB] = "_mm_sub_ss", [MUL] = "_mm_mul_ss", [DIV] = "_mm_div_ss" };
    public static readonly Dict<string, string> SSIN = new() { ["sqrtf"] = "_mm_sqrt_ss", ["maxss"] = "_mm_max_ss", ["minss"] = "_mm_min_ss" };
    public static readonly Dict<string, (long, long)> VT = new() { ["__m128"] = (12, 16), ["__m128d"] = (13, 16), ["__m128i"] = (14, 16), ["int"] = (1, 4), ["unsigned int"] = (2, 4), ["__int64"] = (1, 8) };
    public static readonly Dict<string, long> _TLS = new();
    public static (long, long)? _IAT;
    public static Dict<long, Lst<Val>>? _FVARS;
    public static readonly Lst<string> SIDE = ["_Inter", "_mm_mfence", "_mm_pref", "_m_pref", "_mm_pause", "__debugbreak", "__rdtsc", "vupd", "_setjmp"];      // _setjmp(ex): a call of the library (review 22)
    public static readonly Dict<string, Lst<Obj>> _VEC = new();
    public static readonly Dict<string, long> _INTR = new();
    /// <summary>a statement of this number marks a loop that was not rotated</summary>
    public const long TOP = 7499636;
    /// <summary>rules switched off for a comparison: OFF = ["hand", "keep", ..]</summary>
    public static Lst<string> OFF = [];
    public static readonly Lst<string> SHIFTS = ["shl", "shr", "sar", "rol", "ror", "shld", "shrd"];
    public static readonly Set<string> KEPT = ["rbx", "rbp", "rsi", "rdi", "r12", "r13", "r14", "r15"];
    public static readonly Set<string> EPI = KEPT | new Set<string> { "rsp", "r11" } | new Set<string>(range(6, 16).Select(i => $"xmm{i}"));
    public static readonly Rx LOCKED = re.compile(@"^\s*(v\d+) = ((?:\(\w+\))?_Interlocked\w+\(.*\));$");
    /// <summary>partitions of the frame (rcframe) by function</summary>
    public static readonly Dict<Tup, Lst<(double, Lst<(long, long, long, long, long)>)>> FITS = new();
    public static readonly Lst<(string, Lst<string>)> AXES = [("exit", ["", "one", "same", "keep"]), ("ret", ["", "value", "void", "float"]), ("tail", ["1", "0"]),
        ("rep", ["", "1", "0"]), ("thr", ["", "1", "0"]), ("vain", ["", "res", "0", "new", "two", "again"]), ("place", ["", "0"]), ("cond", ["", "sel"]), ("res", ["", "fold"]), ("dep", ["", "0"]), ("back", ["", "0"]), ("vt", ["", "0"]), ("split", ["", "1", "0"]),
        ("edge", ["", "all", "0"]), ("part", ["", "0"]), ("vars", ["named", "cse"]), ("form", ["", "loops", "flat"]), ("lock", ["", "0"])];
    /// <summary>the others change the lifted list itself</summary>
    public static readonly Lst<string> PRINT = ["vars", "form", "lock", "van", "mm", "ques"];

    /// <summary>signed value of the low n bytes</summary>
    // rclow.py:47
    public static long sx(Int v, long n) => (long)sxi(v, n);
    /// <summary>sx of a value that can have more than 8 bytes; of 16 bytes on a value is its own signed value</summary>
    static Int sxi(Int v, long n) {
        if (n >= 16) return v;
        v &= mask(8 * n);
        return shr(v, 8 * n - 1) != 0 ? v - shl(1, 8 * n) : v;
    }

    static readonly Rx SIGNS = re.compile(@":[su](\d)");

    /// <summary>an expression as text without the signedness its readers gave it</summary>
    // rclow.py:97
    public static string bare(rclow.N n) => SIGNS.sub(@":\1", repr(n));

    /// <summary>the same value, whatever signedness their readers gave the parts: it counts only where it decides the value</summary>
    // rclow.py:102
    public static bool alike(rclow.N a, rclow.N b) {
        if (bare(a) != bare(b)) return false;
        foreach (var (p, q) in zip(a.walk(), b.walk()))
            if (p.op == "cv" && p.a[0]!.T.c != q.a[0]!.T.c || p.op is "cmp" or "sel" or "in" && repr(p) != repr(q) ||
                    p.op == "b" && p.i is SHR or DIV or REM && p.T.c != q.T.c) return false;
        return true;
    }

    // rclow.py:125
    public static rclow.N C(Int v, long n) => new("c", null, (0, n), sxi(v, n));

    // rclow.py:129
    public static rclow.N B(long op, rclow.N a, rclow.N b, long n, long cls = 0) => new("b", [a, b], (cls, n), op);

    // rclow.py:133
    static readonly bool UZF = env("RC_UZF") != "0";
    public static rclow.N cv(Ty T, rclow.N a) => simp(new N("cv", [a], T));

    /// <summary>(multiplier, shift, whether the dividend is added) of a division by d (MsGetSignedMagic, MsGetUnsignedMagic)</summary>
    // rclow.py:137
    public static (Int, long, bool) magic(Int d, long n, bool signed) => magicOf(d, n, signed);
    static (Int, long, bool) magicOf(BigInteger d, long n, bool signed) {
        BigInteger full = BigInteger.One << (int)n, a, lim, q; long p;
        if (signed) {
            a = BigInteger.Abs(d);
            var t = (full >> 1) + (d < 0 ? 1 : 0);
            (lim, p) = (t - 1 - mod(t, a), n - 1);
        } else {
            a = d;
            (lim, p) = (full - 1 - mod(full - d, d), n - 1);
        }
        while (true) {
            p += 1;
            q = BigInteger.One << (int)p;
            if (signed ? q > lim * (a - mod(q, a)) : q >= lim * (a - 1 - mod(q - 1, a)) && p >= n && fdiv(q + a - mod(q, a), a) * a - q <= q >> (int)n) break;
        }
        var m = fdiv(q + a - mod(q, a), a);
        if (signed) {
            Int w = sxi((Int)(d < 0 ? -m : m), fdiv(n, 8));
            return (w, p - n, (w < 0) != (d < 0));
        }
        return ((Int)(m & full - 1), p - n, m >= full);
    }

    /// <summary>the constant whose division gives this multiplier and shift, or None (one of more than 63 bits: the signed value of its low 8 bytes)</summary>
    // rclow.py:159
    public static long? divisor(Int m, long s, bool add, long n, bool signed) {
        BigInteger full = BigInteger.One << (int)n;
        BigInteger k = !signed ? add ? m + full : m : add && m < 0 ? m + full : add ? m - full : m;
        if (k.IsZero) return null;
        if (n + s < 0) throw new ValueError("negative shift count");
        BigInteger ak = BigInteger.Abs(k), e = fdiv((BigInteger.One << (int)(n + s)) + fdiv(ak, 2), ak);
        foreach (var a in new[] { e, e - 1, e + 1 }) {
            var d = k.Sign < 0 ? -a : a;
            if (a > 1 && !(a & a - 1).IsZero && magicOf(d, n, signed) == (signed ? sxi(m, fdiv(n, 8)) : m, s, add)) return sx((Int)d, 8);
        }
        return null;
    }

    /// <summary>(x, c) with n = x * c</summary>
    // rclow.py:212
    public static (rclow.N, Int) scaled(rclow.N n) {
        if (n.op == "b" && n.a[1]!.op == "c" && n.T.c != 5) {
            if (n.i == MUL) return (n.a[0]!, (Int)n.a[1]!.x);
            if (n.i == SHL && (Int)n.a[1]!.x < 31 && !(n.a[0]!.op == "b" && n.a[0]!.i is AND or OR or XOR or SHR)) return (n.a[0]!, shl(1, n.a[1]!.i));
        }
        return (n, 1);
    }

    // rclow.py:222
    public static rclow.N product(rclow.N x, Int c, long n) => c == 1 ? x : B(MUL, x, C(c, n), n);

    /// <summary>(x, m) with n = x &amp; m</summary>
    // rclow.py:226
    public static (rclow.N?, Int) masked(rclow.N n) {
        if (n.op == "b" && n.i == AND && n.a[1]!.op == "c") return (n.a[0], (Int)n.a[1]!.x);
        if (n.op == "cv" && n.T.c is 0 or 1 or 2 && n.a[0]!.T.c == 2 && n.a[0]!.T.n < n.T.n) {
            var (y, z) = (n.a[0]!, n.a[0]!.T.n);
            while (y.op == "cv" && y.a[0]!.T.c is 0 or 1 or 2 && y.a[0]!.T.n >= y.T.n) y = y.a[0]!;
            return (y, mask(8 * z));
        }
        return (null, 0);
    }

    /// <summary>((A ^ B) &amp; m) ^ B = (A &amp; m) | (B &amp; ~m): Mul2Shift writes the mix of two values this way</summary>
    // rclow.py:238
    public static rclow.N? merged(rclow.N n, rclow.N l, rclow.N r) {
        foreach (var (p, b) in new[] { (l, r), (r, l) }) {
            var (q, m) = masked(p);
            if (q is null || q.op != "b" || q.i != XOR || q.T.n < n.T.n) continue;
            foreach (var (a, c) in new[] { (q.a[0]!, q.a[1]!), (q.a[1]!, q.a[0]!) })
                if (alike(c, b) && !any(b.walk(), o => o.op is "call" or "in")) {
                    long z = n.T.n;
                    return B(OR, B(AND, a, C(m, z), z), B(AND, b.copy(), C(~m, z), z), z);
                }
        }
        return null;
    }

    /// <summary>the float a vector is made of when its other places are zero</summary>
    // rclow.py:251
    public static rclow.N? lowest(rclow.N n) {
        if (n.op == "in" && n.x == "_mm_load_ss") {
            var q = n.a[0]!;
            return q.op == "ea" ? new N("m", q.a, (5, 4), q.x) : new N("m", [q, null], (5, 4), new Mem(0, 0, null, null));
        }
        if (n.op == "in" && n.x == "_mm_set_ss") return n.a[0];
        if (n.op == "in" && n.x == "_mm_setzero_ps") return new N("f", null, (5, 4), 0.0);
        return null;
    }

    /// <summary>intrinsics that belong together: one float written and read again, four floats put into a vector</summary>
    // rclow.py:263
    public static rclow.N packed(rclow.N n) {
        var a = n.a;
        if (n.x == "sat" && a[0]!.op == "c" && a[1]!.op != "c") return new N("in", [a[1], a[0], a[2]], n.T, n.x);
        if (n.x == "_mm_set_ss" && a[0]!.op == "in" && a[0]!.x == "_mm_cvtss_f32") return a[0]!.a[0]!;
        // a variable that stays in memory (puns): only its address in the load keeps it there, `_mm_set_ss(x)` would put it into a register
        if (n.x == "_mm_set_ss" && a[0] is { op: "m" } c && c.T == (5, 4) && c.mem.so is >= Lift.PUN) return new N("in", [address(new N("ea", c.a, (0, 8), c.x))], n.T, "_mm_load_ss");
        if (n.x == "_mm_cvtss_f32" && a[0]!.op == "in" && a[0]!.x == "_mm_set_ss") return a[0]!.a[0]!;
        if (n.x == "_mm_unpacklo_ps" && all(a, x => x!.op == "in" && x.x == "_mm_unpacklo_ps")) {
            var L = new Lst<N?>(a.SelectMany(q => q!.a.Select(x => lowest(x!))));
            if (all(L, x => x is not null)) return new N("in", [L[3], L[1], L[2], L[0]], n.T, "_mm_set_ps");
        }
        return n;
    }

    /// <summary>one node, its operands being simple already.  Products and quotients: Mul2Shift, LoDivOrRemByPow2 undone</summary>
    // rclow.py:279
    public static rclow.N simp(rclow.N n) {
        var a = n.a;
        if (n.op == "in") return packed(n);
        if (n.op == "cv") {
            var x = a[0]!;
            if (x.T.c == 0 && x.op is "r" or "m" or "b" or "u" or "sel" or "cv" or "call" && n.T.c is 1 or 2 && n.T.n > x.T.n) x.T = (n.T.c, x.T.n);                 // the extension shows the signedness of the value
            if (n.T.c == 5 && x.op == "cv" && x.T == (2, 8) && x.a[0]!.T.n == 4 && x.a[0]!.T.c != 5) {
                x.a[0]!.T = (2, 4);                           // unsigned int -> float goes through 64 bits
                return new N("cv", [x.a[0]], n.T);
            }
            if (x.op == "cv" && x.T == (1, 8) && x.a[0]!.T.c == 5 && n.T.n == 4 && n.T.c != 5) return new N("cv", [x.a[0]], (2, 4));
            // `cvttss2si ecx, x; mov ecx, ecx`: the 4 bytes are widened with zeros.  A conversion widens by the sign of its source (the float gives a signed int), so the unsigned int in between belongs to the text
            if (UZF && n.T == (2, 8) && x.op == "cv" && x.T == (1, 4) && x.a[0]!.T.c == 5) return new N("cv", [new N("cv", [x], (2, 4))], (2, 8));
            if (x.op == "c" && n.T.c != 5 && n.T.n == 2 && x.T.n == 4 && (Int)x.x is var h && 0x8000 <= h && h <= 0xffff) return new N("c", null, (2, 2), x.x);       // `mov r32, 0xffff`: an unsigned one; a signed one fills the upper half
            if (x.op == "c" && n.T.c != 5 && x.T.c != 5) {
                Int v = x.T.c != 2 ? (Int)x.x : (Int)x.x & mask(8 * x.T.n);
                return new N("c", null, n.T, sxi(v, n.T.n));
            }
            if (n.T.c is 0 or 1 or 2 && x.T.c is 0 or 1 or 2) {
                if (x.op == "cv" && a[0]!.a[0]!.T.c is 0 or 1 or 2 && n.T.n <= x.T.n) {      // a part of a widened value
                    var y = x.a[0]!;
                    if (n.T.n == y.T.n) return y;
                    return simp(new N("cv", [y], n.T.n < y.T.n ? n.T : (x.T.c, n.T.n)));
                }
                if (n.T.n == x.T.n) return x;
                if (x.op == "bool" || x.op == "sel" && (n.T.n < x.T.n || x.a[1]!.op == x.a[2]!.op && x.a[2]!.op == "c")) {
                    var y = new N(x.op, x.a, (x.T.c, n.T.n), x.x);
                    if (x.op == "sel") y.a = [x.a[0], .. x.a.Cut(1).Select(z => simp(new N("cv", [z], n.T)))];
                    return y;
                }
            }
        } else if (n.op == "b") {
            var (l, r) = (a[0]!, a[1]!);
            if (l.op == "c" && r.op == "c" && n.i is ADD or SUB or AND or OR or XOR && n.T.c != 5) {
                var (p, q) = ((Int)l.x, (Int)r.x);
                Int v = n.i switch { ADD => p + q, SUB => p - q, AND => p & q, OR => p | q, _ => p ^ q };
                return new N("c", null, n.T, sxi(v, n.T.n));
            }
            if (n.i == ADD && r.op == "c" && l.op == "b" && l.i == ADD && l.a[1]!.op == "c" && n.T.c != 5) return simp(new N("b", [l.a[0], C((Int)l.a[1]!.x + (Int)r.x, n.T.n)], n.T, ADD));
            if (n.i == ADD && r.op == "c" && r.x == 0) return l;
            if (n.i == ADD && l.op is "ga" or "sa" && r.op == "c") return new N(l.op, null, l.T, (Int)l.x + (Int)r.x);
            if (n.i == ADD && "tlsblk".In(l.op, r.op)) return address(new N("ea", [l, r], (0, 8), new Mem(0, 0, null, null)));
            if (n.i is ADD or SUB && l.op == "in" && l.s.StartsWith("_InterlockedExchangeAdd") && r.op == "c" && (Int)r.x is var one && (one == 1 || one == -1) && l.a[1]!.op == "c" && l.a[1]!.x == (n.i == ADD ? one : -one))
                return new N("in", l.a.Cut(null, 1), l.T, "_Interlocked" + (l.a[1]!.x == 1 ? "In" : "De") + "crement" + l.s.Cut(23));
            if (n.T.c != 5 && n.i is ADD or SUB or MUL or SHL && n.T.n >= 4) {
                var m = products(n, l, r);
                if (m is not null) return m;
            }
            if (n.i == OR && n.T.n == 8)                      // rdtsc: the upper half (edx) put above the lower one again
                foreach (var (p, q) in new[] { (l, r), (r, l) })
                    if (p.op == "r" && q.op == "b" && q.i == SHL && q.a[1]!.op == "c" && q.a[1]!.x == 32 && q.a[0]!.op == "b" &&
                            q.a[0]!.i == SHR && q.a[0]!.a[1]!.op == "c" && q.a[0]!.a[1]!.x == 32 && q.a[0]!.a[0]!.op == "r" && q.a[0]!.a[0]!.x == p.x) return p;
            if (n.i == XOR && n.T.c != 5 && n.T.n >= 4) {
                var m = merged(n, l, r);
                if (m is not null) return m;
            }
            if (n.i == SHR && n.T.c == 1 && r.op == "c" && l.op == "b" && (Int)r.x > 0) {
                var x = l.a[0]!;
                if (l.i == ADD && l.a[1]!.op == "b" && l.a[1]!.i == AND && l.a[1]!.a[1]!.op == "c" &&
                        (Int)r.x < 127 && (Int)l.a[1]!.a[1]!.x == mask(r.i) && issign(l.a[1]!.a[0]!, x) ||
                        l.i == SUB && r.x == 1 && issign(l.a[1]!, x)) return B(DIV, x, C(shl(1, r.i), n.T.n), n.T.n, 1);
            }
        } else if (n.op is "m" or "ea") n = address(n);
        else if (n.op == "cc" && a[0]!.op == "fl") return condition(n.s, a[0]!);
        return n;
    }

    /// <summary>n is the sign of x in every bit</summary>
    // rclow.py:353
    public static bool issign(rclow.N n, rclow.N x) => n.op == "b" && n.i == SHR && n.T.c == 1 && n.a[1]!.op == "c" && n.a[1]!.x == 8 * n.T.n - 1 && alike(n.a[0]!, x);

    static readonly bool LIKE0 = env("RC_LK") == "0";
    /// <summary>the volatile frame cells of the function being lifted (the frame scan), for the folds that must not join two of their reads</summary>
    public static readonly ThreadLocal<Set<long>> VOLC = new(() => []);
    // rclow.py:359
    public static rclow.N? products(rclow.N n, rclow.N l, rclow.N r) {
        long z = n.T.n;
        // `lea d, [x*2 + c]; add d, x`: a three-part lea x + x*2 + c split in two (PpSsaSplitComplexLea 100e7920, LoFinalLower 100b00b0), of the product x*3 + c that Mul2Shift 1004dc70 wrote as x + x*2 (probe runs/low/claude/leafold/ur.cpp u5)
        if (n.i == ADD && l.op == "b" && l.i == ADD && l.a[1]!.op == "c" && l.a[0]!.op != "c" && r.op != "c" && products(new N("b", [l.a[0], r], n.T, ADD), l.a[0]!, r) is { } lp) return new N("b", [lp, l.a[1]], n.T, ADD);
        if (n.i == ADD && r.op == "b" && r.i == ADD && r.a[1]!.op == "c" && r.a[0]!.op != "c" && l.op != "c" && products(new N("b", [l, r.a[0]], n.T, ADD), l, r.a[0]!) is { } rp) return new N("b", [rp, r.a[1]], n.T, ADD);
        // `lea t, [x + s]; lea d, [t + x*2]`: BuildAddr 10062950 (12.7, the exchange) behind Mul2Shift 1004dc70: for `s + x*3` = `s + (x + x*2)` it moves s into the definition of x + x*2, so the sum
        // reads `(x + s) + x*2`.  Back: the two parts of x that stand apart are one product again, the other term stays (integers only; probes runs/low/claude/leafold/ur2.cpp u9, runs/low/review16/h1.cpp h3)
        if (n.i == ADD && n.T.c is 0 or 1 or 2 && l.op == "b" && l.i == ADD && r.op != "c" && scaled(r).Item2 > 1) {
            var (x, _) = scaled(r);
            for (int side = 0; side < 2; side++) {
                var (pp, qq) = (l.a[side]!, l.a[1 - side]!);
                if (pp.op != "c" && qq.op != "c" && alike(scaled(pp).Item1, x) && products(new N("b", [pp, r], n.T, ADD), pp, r) is { } lp2) return new N("b", [lp2, qq], n.T, ADD);
            }
        }
        if (n.i is ADD or SUB && l.op != "c" && r.op != "c") {
            var ((x, p), (y, q)) = (scaled(l), scaled(r));
            Int c = n.i == ADD ? p + q : p - q;
            // Mul2Shift 1004dc70 (12.1) takes apart only +-1, 3, 5, 9 times a power of two, never with an addition or subtraction of a shifted value: `x + x*2`, `x*4`, `x*8` in one lea and a doubling
            // are one product; any other sum of two multiples of one value was two leaves when the expression optimizer ran, which FactVar 100aec40 would have joined as one variable: the source read it
            // twice (a memory read, which SsaAliasedRewrite 10158960 joined later; row 08).  Option lk=0: every such sum folded as before.  Probe runs/low/claude/leafold/ss.cpp e1
            static bool sc(Int k) => k == 2 || k == 4 || k == 8;
            bool one = n.i == ADD && (alike(l, r) || (p == 1 && sc(q) && (l.op != "b" || l.i is not (MUL or SHL))) || (q == 1 && sc(p) && (r.op != "b" || r.i is not (MUL or SHL))));
            // two reads of a volatile place are two loads (review 23: `x + x` of a volatile local was one read times 2)
            if (alike(x, y) && c != 0 && !any(x.walk(), o => o.op is "call" or "in" or "vol" || o.op == "m" && o.mem.so is long vso && VOLC.Value!.Contains(vso)) && (one || LIKE0)) return product(x, c, z);
        } else if (n.i == SHL && r.op == "c" && scaled(n).Item2 > 1 || n.i == MUL && r.op == "c") {
            Int c = n.i == SHL ? shl(1, r.i) : (Int)r.x;
            var (x, p) = scaled(l);
            if (p != 1 || n.i == SHL) return product(x, sxi(p * c, z), z);
        }
        return null;
    }

    /// <summary>(first, last) address of the thread-local section, address of _tls_index</summary>
    // rclow.py:377
    public static Dict<string, long> tls() {
        if (!on(_TLS)) {
            var im = rcpe.image();
            var q = im.secs.Where(x => x.Item1.StartsWith(".tls")).Select(x => ((string, long, long, long, long)?)x).FirstOrDefault();
            long pe = im.b.U32(0x3c), d = im.b.U32(pe + 24 + 112 + 9 * 8), a = 0, e = 0, ix = 0;
            if (d != 0) { var b = im.read(im.@base + d, 24); (a, e, ix) = ((long)b.U64(0), (long)b.U64(8), (long)b.U64(16)); }
            _TLS.Update([("lo", q is var (_, s, _, _, _) ? im.@base + s : a), ("hi", q is var (_, t, n, _, _) ? im.@base + t + n : e), ("ix", ix)]);
        }
        return _TLS;
    }

    /// <summary>read-only float places that are objects of the source: the compiler names the storage of every literal `__real@..` /
    /// `__xmm@..`, these have a name of their own (data/flt_fvars.json, made by the script fvars from the game's symbols)</summary>
    // rclow.py:396
    public static Dict<long, Lst<Val>> fvars() {
        if (_FVARS is null) {
            string p = rcpath.in_project("data/flt_fvars.json");
            _FVARS = rcpe.EXT is null && File.Exists(p) ? new(Json.obj(p).Items.Select(x => (int64(x.k, 16), x.v.As<Lst<Val>>()!))) : new();
        }
        return _FVARS;
    }

    /// <summary>is va a slot of the import table?</summary>
    // rclow.py:407
    public static bool iat(long? va) {
        if (rcpe.EXT is { } own) return va is long a1 && own.slots.Has(a1 & ~7L);       // the slots need not stand together (undefined __imp_ symbols of a forced link)
        if (_IAT is null) {
            if (rcpe.EXT is not null) _IAT = rcpe.EXT.iat;
            else {
                var b = rcpe.image().b;
                long pe = b.U32(0x3c), at = pe + 24 + 112 + 8 * 12, a = b.U32(at), n = b.U32(at + 4);
                _IAT = (0x140000000 + a, 0x140000000 + a + n);
            }
        }
        return _IAT.Value.Item1 <= (va ?? 0) && (va ?? 0) < _IAT.Value.Item2;
    }

    /// <summary>base and index parts of an address put into the sum: [t] with t = x + c is [x + c]</summary>
    // rclow.py:422
    public static rclow.N address(rclow.N n) {
        var (s, d0, va, so) = n.mem; Int d = d0;
        var (b, i) = (n.a[0], n.a[1]);
        foreach (var _ in range(8)) {
            if (b is not null && b.op == "b" && b.i == ADD && b.a[1]!.op == "c") (d, b) = (d + (Int)b.a[1]!.x, b.a[0]);
            else if (b is not null && b.op == "ea" && (i is null || b.a[1] is null) && !(on(va) || so is not null)) {
                if (b.a[1] is not null) (s, i) = (b.mem.s, b.a[1]);
                (d, va, so, b) = (d + b.mem.d, b.mem.va, b.mem.so, b.a[0]);
            } else if (b is not null && b.op == "ga" && !on(va) && so is null) (va, b) = (b.i, null);
            else if (b is not null && b.op == "sa" && !on(va) && so is null) (so, b) = (b.i, null);
            else if (b is not null && b.op == "tlsarr" && i is not null && s == 3 && d == 0 && n.op == "m" && (i.op == "tlsidx" || i.op == "cv" && i.a[0]!.op == "tlsidx")) return new N("tlsblk", null, (0, 8));
            else if (b is not null && b.op == "tlsblk" && !on(va) && so is null) (va, b) = (tls()["lo"], null);
            else if (i is not null && i.op == "tlsblk" && s == 0) (b, i) = (i, b);
            else if (b is not null && b.op == "c") (d, b) = (d + (Int)b.x, null);
            else if (i is not null && i.op == "c") (d, i) = (d + shl((Int)i.x, s), null);
            else if (i is not null && i.op is "ga" or "sa" or "ea" && s == 0 && b is not null) (b, i) = (i, b);
            else if (i is not null && b is null && s == 0) (b, i) = (i, null);
            else break;
        }
        if (on(va) && d != 0) (va, d) = ((long)(va!.Value + d), 0);
        if (so is not null && d != 0) (so, d) = ((long)(so.Value + d), 0);
        if (n.op == "ea" && b is null && i is null) {
            if (on(va)) return new N("ga", null, n.T, va);
            if (so is not null) return new N("sa", null, n.T, so);
            return new N("c", null, n.T, d);
        }
        if (n.op == "ea" && i is null && !on(va) && so is null) return d == 0 ? b! : new N("b", [b, new N("c", null, n.T, d)], n.T, ADD);
        if (i is not null && i.op == "b" && scaled(i).Item2 > 1) {
            var (x, p) = scaled(i);
            (i, s) = (product(x, shl(p, s), 8), 0);
        }
        if (n.op == "ea" && i is not null && !on(va) && so is null) {
            var (x, p) = scaled(i);
            var (y, q) = b is not null ? scaled(b) : (x, 0);
            if (alike(x, y) && shl(p, s) > 1 && !any(x.walk(), o => o.op is "call" or "in")) {
                x = product(x, shl(p, s) + q, 8);             // a multiplication by 3, 5, 9 or a power of two
                return d == 0 ? x : new N("b", [x, new N("c", null, n.T, d)], n.T, ADD);
            }
        }
        return new N(n.op, [b, i], n.T, new Mem(s, (long)d, va, so));
    }

    // rclow.py:479
    public static rclow.N condition(string cc, rclow.N fl) {
        var (k, a) = (fl.x, fl.a);
        long n = fl.T.n;
        if (k == "res") {                                     // flags of a result: compared with 0
            var z = new N("c", null, (0, n), 0);
            // ja, jbe: an unsigned > / <= against 0 stays what the source wrote unless the compare became `test r, r` (UNSIGNED: switch for the rule)
            bool above = UNSIGNED && cc is "a" or "be"; long? r = above ? cc == "a" ? 4 : 5 : cc switch { "e" => 1, "ne" => 2, "s" => 3, "ns" => 6, "l" => 3, "ge" => 6, "le" => 5, "g" => 4, _ => null };
            var v = a[0]!;
            if ((r is 1 or 2 || above) && v.op == "b" && v.i == AND && v.a[1]!.op == "c" && (Int)v.a[1]!.x > 0 && v.a[0]!.op == "cv" &&
                    v.a[0]!.a[0]!.T.c != 5 && v.a[0]!.a[0]!.T.n > n) {                                       // a test of few bits is done on the low part
                var x = v.a[0]!.a[0]!;
                n = x.T.n;
                return new N("cmp", [B(AND, x, C((Int)v.a[1]!.x, n), n), C(0, n)], (above ? 2 : 0, n), r);
            }
            if (above) return new N("cmp", [a[0], z], (2, n), r);
            if (r is not null) return new N("cmp", [a[0], z], (r < 3 ? 0 : 1, n), r);
            if (cc is "a" or "be") return new N("cmp", [a[0], z], (2, n), cc == "a" ? 2 : 1);
        }
        if (k == "cmp") {
            if (cc is "e" or "ne" && a[0]!.op == "in" && a[0]!.s.StartsWith("_InterlockedExchangeAdd") &&
                    a[1]!.op == "c" && a[1]!.x == 1 && a[0]!.a[1]!.op == "c" && a[0]!.a[1]!.x == -1)
                return new N("cmp", [new N("in", a[0]!.a.Cut(null, 1), a[0]!.T, "_InterlockedDecrement" + a[0]!.s.Cut(23)), C(0, n)], (0, n), REL[cc].Item1);
            if (REL.Has(cc)) {
                var (r, c) = REL[cc];
                return new N("cmp", a, (c != 0 ? c : fl.T.c, n), r);
            }
            if (cc is "s" or "ns") {
                var z = new N("c", null, (0, n), 0);
                var v = a[1]!.op == "c" && a[1]!.x == 0 ? a[0]! : B(SUB, a[0]!, a[1]!, n);
                return new N("cmp", [v, z], (1, n), cc == "s" ? 3 : 6);
            }
        }
        if (k == "f" && cc is "a" or "ae" or "b" or "be" or "e" or "ne") return new N("cmp", a, fl.T, cc switch { "a" => 4, "ae" => 6, "b" => 3, "be" => 5, "e" => 1, _ => 2 });
        if (k == "vu" || k == "vc") return new N("cmp", [new N("in", a, (1, 4), $"_mm_{(k == "vu" ? "u" : "")}comi{cc switch { "a" => "gt", "ae" => "ge", "b" => "lt", "be" => "le", "e" => "eq", "ne" => "neq", _ => throw new rcfn.Unsupported("condition " + cc) }}_{(fl.T.c == 12 ? "ss" : "sd")}"), C(0, 4)], (0, 4), 2);       // Lift.fcmp
        if (k == "bt" && cc is "b" or "ae") return new N("cmp", [a[0], new N("c", null, (0, n), 0)], (0, n), cc == "b" ? 2 : 1);                 // carry = the bit
        throw new rcfn.Unsupported(F("condition %s on %s", cc, k));
    }

    /// <summary>d.get(k) of plain values: null when the key is missing</summary>
    public static V? Opt<K, V>(this Dict<K, V> d, K k) where V : struct => d.TryGet(k, out var v) ? v : null;

    // rclow.py:513
    public partial class Lift {
        public Obj opts = null!;  // rclow.py:516
        public Set<long> twob = null!;  // rclow.py:518
        public long va;  // rclow.py:520
        public string addr = null!;  // rclow.py:521
        public rcdec.Dec dec = null!;  // rclow.py:522
        public rcfn.Fn fn = null!;  // rclow.py:523
        public Lst<rcfn.Ins> ins = null!;  // rclow.py:529
        public Lst<string> notes = null!;  // rclow.py:530
        public Dict<long, rcfn.Block> B0 = null!;  // rclow.py:532
        public Dict<long, long> blk = null!;  // rclow.py:535
        public long promos;  // rclow.py:551
        public long parts;  // rclow.py:555
        public long sets;  // rclow.py:555
        public long plains;  // rclow.py:555
        public long priors;  // rclow.py:555
        public long volst;  // rclow.py:555
        public Set<long> left = null!;  // rclow.py:556
        public bool late;  // rclow.py:563
        public bool copies;  // rclow.py:569
        public long vains;  // rclow.py:571
        public long known;  // rclow.py:572
        public long zeros;  // rclow.py:577
        public long carries;  // rclow.py:580
        public long vecs;  // rclow.py:610
        public long vecs1;  // rclow.py:610
        public long fsubd;  // rclow.py:658
        public long earlies, and8s, copies16; public long ranged, rmwd, msks, armed, bitv, narrows; // ranges(), rmws(), unread(), twoarms(), i_bt(), rets()
        public Set<long> masked = null!;                      // masked values with a variable of their own (unread)
        public Dict<long, (long, long, long)> fld = null!;  // rclow.py:790
        public long fldc;  // rclow.py:823
        public Dict<long, Set<string>> had = null!;  // rclow.py:999
        public Lst<(Val, (long, long)?)> @params = null!;  // rclow.py:1046
        public Lst<long> added = null!;  // rclow.py:1053
        public (long, long)? ret;  // rclow.py:1089
        public bool retbytes;  // rclow.py:1093
        public Set<long> homed = null!;  // rclow.py:1286
        /// <summary>register parameters handed over by value as a struct (bycell): number of the parameter -> size</summary>
        public Dict<long, long> byst = new();
        /// <summary>bit 0: such a parameter while a callee-saved register is free, bit 1: one while none is</summary>
        public long bycells;
        public Set<long> pushed = null!;  // rclow.py:1291
        public Dict<long, long> objs = null!;  // rclow.py:1345
        public Dict<long, long> said = null!;  // rclow.py:1355
        public Dict<long, Set<long>> acc = null!;  // rclow.py:1378
        public Dict<long, long> odds = null!;  // rclow.py:1379
        /// <summary>objects of the local area whose place says that they were not declared like an ordinary local: their alignment (rcframe.fit)</summary>
        public Dict<long, long> algn = new();
        /// <summary>accesses of the instructions to the local area by block, offsets from its lowest byte (rcframe.cells)</summary>
        public Dict<long, Lst<Touch>> touch = new();
        public Set<long> slots = null!;  // rclow.py:1399
        public Set<long> saves = null!;  // rclow.py:1400
        public Lst<string> np = null!;  // rclow.py:1410
        public long fits;  // rclow.py:1428
        /// <summary>cells that hold the address of the thread's block: values the register allocator put on the stack, so they lie among the other elements (StackPack::StackPacking 10091a70) and do not end the local area</summary>
        public Set<long> threads = [];
        public long nid;  // rclow.py:1652
        public long sinks;  // rclow.py:1660
        /// <summary>start values that both arms set for themselves (sunk, twolives)</summary>
        Set<long> ownstart = [];
        /// <summary>instructions that stood in front of the function's first test (`infront`)</summary>
        public long fronts;
        /// <summary>a register that may hold a parameter first and its value behind the test</summary>
        public bool frontq;
        public long crossbacks;  // rclow.py:1723
        public Lst<rclow.St> S = null!;  // rclow.py:1856
        public (rclow.Blk, rclow.Blk, rclow.Blk, rclow.Blk?, string)? fork;  // rclow.py:1949
        public long edged;  // rclow.py:2799
        public Lst<rclow.Def> pdef = null!;  // rclow.py:2905
        public Dict<long, rclow.Def> D = null!;  // rclow.py:2969
        public Dict<long, Lst<rclow.Def>> W = null!;  // rclow.py:2986
        public Dict<long, long> webof = null!;  // rclow.py:2991
        public Lst<long> pweb = null!;  // rclow.py:2992
        /// <summary>three uses under one name, as in Python: after vectors() web -> class of its vector (Dict), in rcpoint web -> (webs of its vector, component) (Dict), after vtail() the webs it made (Set)</summary>
        [As(typeof(Dict<long, Val>), typeof(Set<long>))] public Val vweb;  // rclow.py:3000
        public Dict<long, Val> vwebs => vweb.As<Dict<long, Val>>()!;
        public Set<long> vmade => vweb.As<Set<long>>()!;
        public bool maybe;  // rclow.py:3234
        public bool sure;  // rclow.py:3234
        public bool fltret;  // rclow.py:3234
        public long pastrax;  // rclow.py:3290
        /// <summary>copies into rax that only the exits read, beside ways that hold another value (option rcopy)</summary>
        /// <summary>variables whose only definition an extension of them had widened (option sext)</summary>
        public long sexts;
        public long sx4s;
        public long bytes1;  // rclow.py:3608
        public long mixs;  // rclow.py:3608
        public Dict<long, (long, long)> kind = null!;  // rclow.py:3665
        public Dict<long, long> defs_of = null!;  // rclow.py:3801
        public bool rvsure;  // rclow.py:4087
        public long? rv;  // rclow.py:4090
        public bool rvout;  // rclow.py:4098
        public long clears;  // rclow.py:4374
        public long memcmps;  // rclow.py:4392
        public long squeezes;  // rclow.py:4441
        public long wides;  // rclow.py:4468
        public long wide4s;                                     // comparisons whose cleared register says that the result has 4 bytes (widened, ret4)
        public long held;  // rclow.py:4500
        public Dict<long, bool> _loop = null!;  // rclow.py:4553
        public long overs;  // rclow.py:4943
        public long wide8;  // rclow.py:4971
        public long lated;  // rclow.py:5144
        public Lst<long> order = null!;  // rclow.py:5956
        public bool placed;  // rclow.py:5999
        public Dict<long, rclow.Blk> B = null!;  // rclow.py:6005
        public Lst<rclow.St> flip = null!;  // rclow.py:6093
        public long agains;  // rclow.py:6452
        public Set<long> ends_own = null!;  // rclow.py:6885
        public long nret;  // rclow.py:6889
        public bool twice;  // rclow.py:6891
        public bool shared;  // rclow.py:6894
        public Set<long> ptr = null!;  // rclow.py:7233
        public bool tailed;  // rclow.py:517
        public long sides;  // rclow.py:517
        public Set<long> wonly = null!;  // rclow.py:517
        public long backs;  // rclow.py:517
        public Dict<long, long>? loops1;  // rclow.py:519
        public Set<long> u2c = null!;  // rclow.py:519
        public Set<long>? _vf;  // rclow.py:533
        public long ranks;  // rclow.py:533
        public long passon;  // rclow.py:533
        public long keeps;  // rclow.py:533
        public bool? _fast;  // rclow.py:534
        public long fturned;  // rclow.py:534
        public Set<long> flagged = null!;  // rclow.py:537
        public Set<long> taken = null!;  // rclow.py:537
        public Set<long> unf = null!;  // rclow.py:537
        public long? udt;  // rclow.py:538
        public Set<long> udtw = null!;  // rclow.py:538
        public Lst<string> udtax = null!;  // rclow.py:538
        public long vanish;  // rclow.py:538
        public long splits;  // rclow.py:732
        public long splits2;  // rclow.py:732
        public Dict<long, Dict<string, long>> fr = null!;  // rclow.py:961
        public Dict<long, Lst<(Val, (long, long))>> args = null!;  // rclow.py:1055
        public Set<long> loose = null!;  // rclow.py:1055
        /// <summary>calls of a function whose whole body was read for its parameters: it can still have one it never reads, which shows only in a register the caller fills for nobody else (option ign: "0" off)</summary>
        public Set<long> scanned = [];
        /// <summary>call -> the registers its target may hand on to a variadic callee (rcsig.live_in)</summary>
        readonly Dict<long, Set<string>> onwards = new();
        public Dict<long, rcdec.Sig?> sigs = null!;  // rclow.py:1055
        public long outs;  // rclow.py:1280
        public long under;  // rclow.py:1401
        public Dict<(long, string), long> bias = null!;  // rclow.py:1651
        public long deps;  // rclow.py:1651
        public long arms;  // rclow.py:1651
        /// <summary>the blocks that hold the assignment of a conditional move</summary>
        public Set<long> armb = [];
        /// <summary>values in front of a conditional move with their only reader behind it (option aft)</summary>
        public long afts;
        public Lst<(long, long, long, long, bool)> crossings = null!;  // rclow.py:1657
        public Dict<long, long> size = null!;  // rclow.py:2993
        public Dict<long, long> cls = null!;  // rclow.py:2993
        public Dict<long, long> xmm = null!;  // rclow.py:2993
        public Dict<long, (long, long)> extra = null!;  // rclow.py:3138
        public long need;  // rclow.py:3138
        public Dict<long, long> first_ = null!;  // rclow.py:3138
        public Set<((long, long, Val, long?), long)> vols = null!;  // rclow.py:3444
        public long vtest;  // rclow.py:3444
        public Dict<long, Lst<(long, long, rclow.St, rclow.N)>> use = null!;  // rclow.py:3814
        public Dict<long, Lst<(long, long, rclow.St)>> dfn = null!;  // rclow.py:3814
        public long vtails;  // rclow.py:5051
        public bool exr;  // rclow.py:7097
        public bool exn;  // rclow.py:6986
        public bool exo;  // rclow.py:7108
        public bool exm;  // rclow.py:7111
        public long rejoined;  // rclow.py:6711
        public bool exk;  // rclow.py:7094
        public static readonly Set<string> SETS = ["add", "sub", "and", "or", "xor", "shl", "shr", "sar", "rol", "ror", "imul", "mul", "div", "idiv", "inc", "dec",
            "neg", "cmp", "test", "bt", "bts", "btr", "btc", "xadd", "cmpxchg", "sbb", "adc", "call", "comiss", "comisd",
            "ucomiss", "ucomisd", "sal", "ptest"];
        public static readonly Set<string> HEADS = ["mov", "lea", "movzx", "movsx", "movsxd", "movabs", "xor", "add", "sub", "and", "or", "imul", "shl", "shr", "sar", "neg", "not", "inc", "dec",
            "movaps", "movapd", "movss", "movsd", "movd", "movq", "movups", "movupd", "xorps", "xorpd", "movdqa", "movdqu", "cvtss2sd", "cvtsd2ss", "cvtsi2ss",
            "cvtsi2sd", "cvttss2si", "cvtdq2ps", "addss", "subss", "mulss", "divss", "shufps", "unpcklps"];
        /// <summary>handlers made for several mnemonics: mnemonic -> what to do</summary>
        public static readonly Dict<string, Action<Lift, rcfn.Ins, long>> TABLE = table();
        public static Dict<long, long> RESULT = new();
        public static readonly Lst<string> PLAIN = ["c", "f", "ga", "fn", "sa", "tlsarr", "tlsidx", "tlsblk"];
        public static readonly Dict<long, string> REL = new() { [1] = "=", [2] = "<>", [3] = "<", [4] = ">", [5] = "<=", [6] = ">=" };
        public static readonly Set<string> CALLEE = ["rbx", "rbp", "rsi", "rdi", "r12", "r13", "r14", "r15", .. range(6, 16).Select(i => $"xmm{i}")];

        static Dict<string, Action<Lift, rcfn.Ins, long>> table() {
            var T = new Dict<string, Action<Lift, rcfn.Ins, long>>();
            foreach (var (m, o) in new[] { ("add", ADD), ("sub", SUB), ("mul", MUL), ("div", DIV) })
                foreach (var (s, z) in new[] { ("ss", 4L), ("sd", 8L) })
                    T[m + s] = (self, x, k) => self.fbin(x, k, o, z);
            foreach (var m in new[] { "comis", "ucomis" })
                foreach (var (s, z) in new[] { ("s", 4L), ("d", 8L) })
                    T[m + s] = (self, x, k) => self.fcmp(x, k, z);
            return T;
        }

        static readonly string FWD = env("RC_FWD") ?? "";
        // rclow.py:514
        public Lift(string addr, Obj? opts = null, rcdec.Dec? dec = null) => init(addr, opts, dec);
        void init(string addr, Obj? opts, rcdec.Dec? dec) {
            this.opts = new Obj(OFF.Select(k => (k, (Val)"0"))); if (opts is not null) this.opts.Update(opts);
            (tailed, sides, wonly, backs, late) = (false, 0, [], 0, false);
            twob = [];                                        // variables whose second reader went after SizeOpt
            bitv = earlies = and8s = 0;
            (loops1, u2c) = (null, []);                       // u2c: stores of a 2-byte constant the source has unsigned
            va = int64(addr, 16);
            this.addr = addr;
            if (dec is not null && dec.fn.unrolls != 0 && (dec.opt.Get("unr") == "0") != (this.opts.Get("unr") == "0")) dec = null;
            if (dec is not null && (dec.opt.Get("fwd") == "1") != (this.opts.Get("fwd", FWD) == "1")) dec = null;
            this.dec = dec ?? new rcdec.Dec(addr, new Obj { ["join"] = 1, ["fwd"] = this.opts.Get("fwd", FWD), ["xleft"] = this.opts.Get("xleft", ""), ["unr"] = this.opts.Get("unr", ""), ["xkeep"] = this.opts.Get("xkeep", env("RC_XKEEP") ?? "1"), ["slotv"] = this.opts.Get("slotv", env("RC_SLOTV") ?? "1") });
            fn = this.dec.fn;
            if (fn.eh is not null && !this.opts.Has("esc")) {                         // an object the cleanup code destroys has an address
                var A = set(rceh.cells(va).Item2.Where(o => o < 0));
                if (Py.on(A)) this.opts["esc"] = Val.Of(new Lst<Val>(sorted(A).Select(o => (Val)o)));
            }
            ins = fn.ins;
            notes = [];
            unordered();
            blockcopies();
            nears = 0; nearby();
            B0 = fn.blocks.ToDict(b => b.idx, b => b);
            (_vf, ranks, passon, keeps) = (null, 0, 0, 0);
            (_fast, fturned) = (null, 0);
            blk = new Dict<long, long>(fn.blocks.SelectMany(b => range(b.start, b.end).Select(k => (k, b.idx))));
            frames();
            (flagged, taken, unf) = (flagstore(), [], []);
            (udt, udtw, udtax, vanish) = (null, [], [], 0);
            ways();
            signature();
            bias = new();
            if (fn.eh is null && IXB) foreach (var b in fn.blocks) moved(range(b.start, b.end).ToLst());                    // build() does it again: the objects of the frame are divided by the places the accesses had
            stack();
            build();
            edges((string)this.opts.Get("edge", ""));
            uncopy();
            nullcopy();
            webs();
            if (need > @params.Count && !(unused is long u && need > u)) {                       // a later argument is set: the one before it is handed on
                init(addr, new Obj(this.opts.Items) { ["np"] = need }, this.dec);
                return;
            }
            unread(); loadedtwice(); volframe();
            pcopy();
            pfirst();
            asked();
            scan();
            homelocal();
            hidden();
            promos = promoted((string)this.opts.Get("rep", ""));
            placefirst();
            settle();
            if (this.opts.Get("sw") != "0") chains();
            parts = sets = plains = priors = volst = 0;
            left = [];
            if (this.opts.Get("part") != "0") partial();
            rounds();
            if (this.opts.Get("exb") is var xb && xb != "0" && xb != "ret" && this.opts.Get("exit") != "keep") jumpback(true);       // "ret": only blocks that hold nothing but the return
            if (this.opts.Get("tail", "1") == "1") tails();
            exits();
            late = true;
            rest();
            settle();
            starts();
            noprefetch();
            if (this.opts.Get("exit") == "tail") join("tail");
            var R = list(order.SelectMany(i => B[i].S).Where(s => s.kind == "ret" && s.e is not null));
            copies |= any(new Counter<(string, Set<string>)>(R.Select(s => leave(s))).Values, n => n > 1) || sole(R);
            divs();
            vains = vain((string)this.opts.Get("vain", ""));
            latefact();
            var thr = this.opts.Get("thr", "");
            known = unthread(thr == "1" ? true : thr == "0" ? false : (Val)"kept");
            copyjoin();
            if (this.opts.Get("set") != "0") bitsets();
            if (this.opts.Get("prior") != "0") prior();
            zeros = 0;
            if (this.opts.Get("zero") != "0") zerofirst();
            armcells();
            linked();
            onplace();
            ownptr();
            twins();
            waited();
            carries = 0;
            if (this.opts.Get("carry") != "0") carry();
            scan();
            reread();
            field();
            indvar();
            natural();
            lonely();
            filled();
            floatkin();
            zeropairs();
            overwritten();
            unmerge();
            szo();
            var E = set(order.SelectMany(i => B[i].S).SelectMany(s => s.nodes()).Where(n => n.op == "sa" && atobj(n.i) is null).Select(n => n.i));
            if (Py.on(E - nums(this.opts.Get("esc")))) {      // an address that lives on in a variable: an object after all
                init(addr, new Obj(this.opts.Items) { ["esc"] = Val.Of(new Lst<Val>(sorted(E | nums(this.opts.Get("esc"))).Select(o => (Val)o))) }, this.dec);
                return;
            }
            if (this.opts.Get("plain") != "0") {
                vanish = vanished();
                plain();
            }
            indexes();
            counts();
            stepped2();
            byvalue();
            hcopy();
            squeezed();
            widefields();
            types();
            hold();
            widened();
            cleared();
            compared();
            truth4();
            fcmps();
            fsubs();
            behindcmov();
            unsplit();
            structs();
            homesizes();
            selftest();
            vinit();
            bycopy();
            blockmoves();
            backread();
            ranges();
            rmws();
            rets();
            indexed();
            callto();
            vecs = vecs1 = 0;
            if (this.opts.Get("vec") != "0") vecs = rcpoint.choose(this, (string)this.opts.Get("vec", ""));
            casts();
            stepped();
            inlined();
            outward();
            between();
            lateaddress();
            joinstore();
            swapped();
            copylate();
            inside();
            setabove();
            slotarms();
            botharms();
            surviving();
            viamember();
            readagain();
            apart();
            ranked();
            quiet();
            spent();
            freshstart();
            composed();
            numbers();
        }

        /// <summary>is the function built with /fp:fast?  The command line of its object file (rcbench.fpmode)</summary>
        // rclow.py:616
        public bool fast {
            get {
                if (_fast is null) {
                    var m = rcbench.fpmode(va);
                    _fast = m is "fast" or "precise" ? m == "fast" : any(rcread.L0_flags(addr)[0], f => f.Contains("fp:fast"));
                }
                return _fast.Value;
            }
        }

        /// <summary>read through a pointer (leaf kind 6)</summary>
        static bool far(N n) => n.op == "m" && (n.a[0] is not null || n.a[1] is not null);
        /// <summary>LoCmp 101860b0 exchanges the operands a, b of a float compare: a is read through a pointer, or a is a literal and b is not
        /// read through a pointer.  For every reader of the flags except sbb / adc, and under /fp:fast only.  (Not for `[p] op 0.0` with one such
        /// literal in a function with loops and the flag 0x8000 at +0xe4: only profile-guided builds set it, OtlScanTuplist 101df620, PtInlProcessInstr 1017e860)</summary>
        bool turns(N a, N b) => fast && (far(a) || a.op == "f" && !far(b));
        /// <summary>do `comiss x,y` and the relation i in front of a setcc or cmov come from a condition that was not inverted?  QuesTrySetCCPattern
        /// 10045940 and QuesTryCMovPattern 100468b0 put the greater side first, in both float modes; the smaller one only when the condition
        /// was inverted, by `!` or by arms that are turned round (LoCorrectRelativeCCForNanCompare 10186360).  After that comes the exchange of LoCmp</summary>
        public bool upright(long i, N x, N y) => i is 4 or 6 ? !turns(x, y) : turns(y, x);
        /// <summary>a branch the lifter made out of a cmov</summary>
        public bool bycmov(St s) => s.k >= 0 && s.k < ins.Count && ins[s.k].mn.StartsWith("cmov");

        /// <summary>float compares are written in the order they had in front of LoCmp 101860b0.  A jump under /fp:fast: of two operands read through
        /// pointers the RIGHT one is loaded first, `movss r,[X]; comiss r,[Y]` is `Y op' X`.  A value (setcc): a relation that cannot stand
        /// as it is (`upright`) gets the inverse relation and the arms the other way round.  Jumps under /fp:precise and the branches made out
        /// of a cmov get the bit of the inversion where the rows are written (rclow.d.cs): LoCmp exchanges until the test is ja / jae for a jump
        /// that an unordered result does not take and jbe / jb for one it takes: the jumps ja / jae are `!(X > Y)`, `!(X >= Y)`</summary>
        // rclow.py:625
        public void fcmps() {
            if (opts.Get("fcmp") == "0") return;
            foreach (var i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "cmp" && n.T.c == 5 && ReferenceEquals(n, s.e) && s.kind == "br") {
                            if (fast && far(n.a[0]!) && far(n.a[1]!) && !(n.i > 2 && bycmov(s))) {
                                (n.a[0], n.a[1]) = (n.a[1], n.a[0]);
                                n.x = n.i switch { 1 => 1, 2 => 2, 3 => 4, 4 => 3, 5 => 6, 6 => 5, _ => throw new KeyError(repr(n.x)) };
                                fturned += 1;
                            }
                        } else if (n.op is "bool" or "sel" && n.a[0]!.op == "cmp" && n.a[0]!.T.c == 5) {
                            var c = n.a[0]!;
                            if (fast && c.i is 1 or 2 && far(c.a[0]!) && far(c.a[1]!)) {
                                (c.a[0], c.a[1]) = (c.a[1], c.a[0]);
                                fturned += 1;
                            } else if (c.i > 2 && !upright(c.i, c.a[0]!, c.a[1]!) && !(fast && n.T.c == 5)) {       // a float choice is an abs: no flags are read there
                                Lst<N?> v = n.op == "sel" ? n.a.Cut(1) : [C(1, n.T.n), C(0, n.T.n)];
                                n.set(new N("sel", [new N("cmp", c.a, c.T, INV[c.i]), v[1], v[0]], n.T));
                                fturned += 1;
                            }
                        }
        }
        /// <summary>opeq_tuple 1004de80 turns `v = v - K` into `v = v + (0 - K)` when the difference goes back into the variable the old
        /// value is read from, and /fp:fast folds the constant to -K (`addss v,[-K]`; a variable instead of K becomes `v -= a`
        /// again in opeq_optimize 1004cfb0).  `subss v,[K]` on one register there: the difference is a variable of its own that got
        /// the register of the old value through the copy on the way that keeps it</summary>
        // rclow.py:653
        public void fsubs() {
            fsubd = 0;
            if (opts.Get("fsub") == "0" || !fast) return;
            foreach (var i in list(order))
                foreach (var s in list(B[i].S)) {
                    if (s.kind != "def" || s.e!.op != "b" || s.e.i != SUB || s.e.T.c != 5 || s.e.a[1]!.op != "f" || Lift.var(s.e.a[0]!) != s.dw) continue;
                    scan();
                    long v = s.dw; var P_ = list(order.Where(q => goes(q).Contains(i)));
                    if (P_.Count != 1 || !Py.on(B[P_[0]].S) || B[P_[0]].S[-1].kind != "br" || goes(i).Count != 1) continue;
                    var kill = set(dfn[v].Where(t => !ReferenceEquals(t.Item3, s)).Select(t => new Id(t.Item3)));
                    var R = reached(v, s, kill);
                    var U = list(use.Get(v, []).Where(t => R.Has((t.Item1, t.Item2))).Select(t => (t.Item1, t.Item2, t.Item4)));
                    var S = B[P_[0]].S;
                    var c = new St("def", @new(s.e.T), new N("r", null, s.e.T, v), S[-1].k);
                    S.Insert(S.Count - 1, c);
                    var ok = holds([new Id(c), new Id(s)], kill);
                    (long, long) sh(long a, long b) => (a, b + (a == P_[0] && b >= S.Count - 2 ? 1 : 0));
                    if (!Py.on(U) || !all(U, t => ok.Has(sh(t.Item1, t.Item2)))) {
                        S.Remove(c);
                        continue;
                    }
                    s.d = c.d;
                    foreach (var (_, _, n) in U) n.x = c.d;
                    fsubd += 1;
                }
            scan();
        }
        /// <summary>GoptRangeCmpFold 10155b40: two order compares of ONE leaf with constants, whose branches go to one label, become `leaf - low` compared
        /// unsigned with `high - low`.  The leaf stays the variable of the source, so BuildAddr 10062950 makes the difference as an address:
        /// `lea r,[v-low]`, and where v ends there `add r,-low`.  A difference written in the source (or a place read twice) is a temporary: `sub r,low`.
        /// `add r,-low; cmp r,high-low; jbe / ja / setbe ..` is `v >= low &amp;&amp; v &lt;= high`.  low 1 (`dec`), 128 (`sub` is made `add -128`) and
        /// negative ones show nothing, 1- and 2-byte values are `sub` both ways; `lea` is made from both forms.
        /// The branch that is left always asks "above" and leads OUT of the range.  A jump INTO it (`jbe`) comes from equality tests with neighbouring
        /// constants, which BtCodeGen 10043d60 joins behind the sweeps to a range of the same variable: `v == low || v == low + 1 ..`.  Where
        /// FgCrossJumpRemove 100b58e0 put the first arm in front of the branch it inverted the jump: there it is the other way round.  (An `if`
        /// without `else`, setcc and cmov of constants give one code for both forms.)  Not where a neighbouring block compares the same variable
        /// with a constant: BtIdentifyGroup 10102c20 would join the written compares to one bit mask; left apart in the bytes they are the cases
        /// of a switch.  Nor for a jump into a range of more than six values with an arm of its own: no source form is known for it.  A variable
        /// that has other readers stays one in any case: there `v - low` written out is made `add` too, and the mark shows nothing.
        /// The compare gets the operands (variable, low, high), a fourth one for the equality tests</summary>
        public void ranges() {
            ranged = 0;
            if (opts.Get("range") == "0") return;
            Set<(Int, Int, long)> P = [];                     // (low, high - low, bytes) as the bytes show them
            foreach (var b in fn.blocks)
                foreach (long k in range(b.start, b.end)) {
                    var x = ins[k];
                    if (x.mn != "cmp" || x.ops[0].k != "r" || x.ops[1].k != "i" || x.ops[0].w < 32) continue;
                    long j = k - 1;
                    while (j >= b.start && !written(ins[j]).Contains(x.ops[0].reg!)) j -= 1;
                    if (j < b.start || ins[j].mn != "add" || ins[j].ops[1].k != "i" || ins[j].ops[0].w != x.ops[0].w) continue;
                    long im = ins[j].ops[1].val; if (x.ops[0].w == 32 && opts.Get("rgax") != "0") im = unchecked((int)im);          // the short form `add eax, imm32` comes out of the disassembler without its sign
                    if (im < -1 && im != -128 && x.ops[1].val > 0) P.Add((-(Int)im, x.ops[1].val, fdiv(x.ops[0].w, 8)));
                }
            if (P.Count == 0) return;
            foreach (var i in order)
                foreach (var s in list(B[i].S)) {
                    var n = s.e;                              // the compare is the first thing the statement works out
                    while (n is not null && (n.op is "cv" or "bool" or "sel" || n.op == "b" && n.a[1]!.op == "c")) n = n.a[0];
                    if (n is null || n.op != "cmp" || n.i is not (4 or 5) || n.T.c != 2 || n.a[1]!.op != "c" || s.kind == "store" && effect(s.dn)) continue;
                    var d = n.a[0]!;
                    if (d.op != "b" || d.i != ADD || d.a[1]!.op != "c" || d.a[0]!.op == "c") continue;
                    Int low = -(Int)d.a[1]!.x, high = low + (Int)n.a[1]!.x;
                    if (!P.Has((low, (Int)n.a[1]!.x, n.T.n)) || bitlen(high) > 8 * n.T.n - 1) continue;
                    var v = d.a[0]!;
                    if (v.op == "r" && (pweb.Contains(v.i) || useof(v.i).Count > 1)) continue;
                    if (v.op == "r" && s.kind == "br" && any(order.Where(q => q != i && (goes(q).Contains(i) || goes(i).Contains(q))),
                        q => B[q].S.Count > 0 && B[q].S[-1] is { kind: "br" } u && u.e!.op == "cmp" && Lift.var(u.e.a[0]!) == Lift.var(v) && u.e.a[1]!.op == "c")) continue;
                    bool each = s.kind == "br" && ins[s.k].mn is "ja" or "jbe" && (ins[s.k].mn == "jbe") != any(crossings, c => c.Item1 == blk[s.k] && c.Item5);
                    if (each && high - low >= 6) {
                        if (B0[blk[s.k]].succ is not { Count: 2 } T_ || B0[T_[0]].pred.Count < 2) continue;
                        each = false;                         // the target is where both ways meet: an `if` without `else`
                    }
                    if (v.op != "r") {
                        long w = @new((klass(v) == 2 ? 2 : 1, n.T.n));
                        B[i].S.Insert(B[i].S.Index(s), new St("def", w, v, s.k));
                        v = new N("r", null, (cls[w], n.T.n), w);
                    }
                    Lst<N?> a = [v, C(low, n.T.n), C(high, n.T.n)];
                    if (each) a.Add(C(1, 4));
                    n.set(new N("cmp", a, (klass(v) == 2 ? 2 : 1, n.T.n), n.x));
                    ranged += 1;
                }
            if (ranged != 0) scan();
        }
        /// <summary>OpeqBitAssigns 1009a970 / OpeqTryBitAssignRewrite 101a45b0 (once, behind the global optimizer): a store through a pointer whose
        /// value is `(place &amp; constant) | value`, the OR standing directly in front of it, is cut in two: `and [m],K; or [m],v`, unless a source
        /// that may be the same place stands in the way (cut).
        /// The source that sets bits first and clears others after it is `(place | C) &amp; K` at that point: its last operation is the AND, it
        /// is not cut, and OptTdCanonTree 1004c1f0 turns it round only afterwards: one load, `and`, `or`, one store.  So where `m = (m &amp; K) | C`
        /// would have been cut, a single read-modify-write with the constants of both, C a part of K, is `m |= C; m &amp;= K` (or two bit fields, the
        /// second one set to 0).  Elsewhere the plain assignment gives one load by itself, and C is a part of K there too: the constant a field is
        /// set to is OR-ed into the mask (OptPushCstMask 1016fa40), so that is no sign</summary>
        public void rmws() {
            rmwd = 0;
            if (opts.Get("rmwk") == "0") return;
            foreach (var i in order)
                foreach (var s in list(B[i].S)) {
                    if (s.kind != "store" || s.x == "vol" || s.dn.op != "m" || s.dn.T.c == 5 || s.dn.mem.so is not null || s.dn.a[0] is null && s.dn.a[1] is null) continue;
                    var (e, n) = (s.e!, s.dn.T.n);
                    while (e.op == "cv" && e.a[0]!.T.n == n && e.a[0]!.T.c != 5) e = e.a[0]!;
                    if (e.op != "b" || e.i != OR || e.T.n != n || e.a[1]!.op != "c" || e.a[0]!.op != "b" || e.a[0]!.i != AND || e.a[0]!.a[1]!.op != "c") continue;
                    var (m, top) = (e.a[0]!.a[0]!, Py.mask(8 * n));
                    Int K = (Int)e.a[0]!.a[1]!.x & top, c = (Int)e.a[1]!.x & top;
                    if (c == 0 || (c & K) != c || m.op != "m" || m.T.n != n || m.mem != s.dn.mem || repr(m.a) != repr(s.dn.a) || effect(m)) continue;
                    if (!own(s.k) || !cut(i, s, m)) continue;
                    B[i].S.Insert(B[i].S.Index(s), new St("store", Val.Of(s.dn.copy()), B(OR, m.copy(), C(c, n), n, e.T.c), s.k));
                    s.e = B(AND, m, C(K, n), n, e.T.c);
                    rmwd += 1;
                }
            if (rmwd != 0) scan();
        }
        /// <summary>was the value that `mov [m],r` at instruction k stores loaded for this statement alone: `mov r,[m]`, and/or on r, nothing else reads r?  A load that a test
        /// in front reads too is one value with two readers: the AND has a register there, OpeqSearchForAndOfOpr 101a4720 finds no memory operand and nothing is cut</summary>
        bool own(long k) {
            if (ins[k].mn != "mov" || ins[k].ops[1].k != "r") return false;
            string r = ins[k].ops[1].reg!;
            for (long j = k - 1; j >= B0[blk[k]].start; j--) {
                var x = ins[j];
                if (written(x).Contains(r)) {
                    if (x.mn is "mov" or "movzx") return x.ops[1].k == "m";
                    if (x.mn is not ("and" or "or") || x.ops[1].k == "m") return false;
                } else if (reads(x).Contains(r)) return false;
            }
            return false;
        }
        /// <summary>the last test of OpeqTryBitAssignRewrite 101a45b0 for a plain `m = (m &amp; K) | v` in statement s of block i.  It asks every instruction from
        /// the one SduTreeTop 1005fd90 hands back to the store whether a source may be the same place (ItfPartialInterf 100ddb70), and SduTreeTop
        /// steps back once more behind the last operand of the tree: the instruction directly IN FRONT of the expression counts too.
        /// The sum of an address with displacement or index that is worked out here for the first time stands there: harmless, unless its pointer
        /// is read in the same expression.  Else it is the statement in front: a plain read `v = [x]`, a copy `[y] = [x]` and a call whose result
        /// nobody takes keep the store whole; a value that was worked out (its result is a temporary), a call's result and a label do not</summary>
        bool cut(long i, St s, N m) {
            if (any(m.a, x => x is not null && x.walk().Any(y => y.op == "m"))) return false;
            long p = B[i].S.Index(s);
            bool here(N q) => q.op == "m" && q.mem == m.mem && repr(q.a) == repr(m.a);
            if ((m.mem.d != 0 || m.a[1] is not null) && !any(B[i].S.Cut(0, p), t => t.nodes().Any(here) || t.kind == "store" && here(t.dn))) return true;
            if (p == 0) return true;
            var u = B[i].S[p - 1]; var e = u.e;
            if (u.kind == "eff") return false;
            while (e is { op: "cv" } && e.a[0]!.T.n == e.T.n && e.a[0]!.T.c != 5 && e.T.c != 5) e = e.a[0];
            return e is not { op: "m" } || !alias(e, m);
        }
        /// <summary>SmdResizeWorthIt 10142330: an AND of 4 bytes gets 1 byte wide for a compare only, one of 2 or of 8 bytes always when its reader takes 1 byte.  What a
        /// `return` hands back is no conversion in the tree but a narrower read of the temporary, so OptPushShortConvert 1004c6a0 does not meet it:
        /// `return (u1)(x &amp; 1)` is `and eax,1`.  `and al,1` in front of the `ret` was done in the 1 or 2 bytes of a bit field's unit, came through a variable
        /// of 1 byte (two arms, an inlined accessor), or had 8 bytes.  Written with 8 bytes it gives the code of all of them.
        /// Only where no way to a `ret` sets rax last by an `and` of another width: there the tree does not say which return is meant</summary>
        public void rets() {
            narrows = 0;
            if (opts.Get("nar") == "0") return;
            Lst<St> R = [];
            foreach (var s in sts()) {
                if (s.kind != "ret" || s.e is null || s.e.T.n != 1) continue;
                var e = s.e;
                while (e.op == "cv" && e.a[0]!.T.n == 1 && e.a[0]!.T.c != 5) e = e.a[0]!;
                if (e.op == "b" && e.i == AND && e.T.n == 1) R.Add(s);
            }
            if (R.Count == 0) return;
            Set<long> W = [];
            foreach (var d in raxes()) if (ins[d].mn == "and") W.Add(ins[d].ops[0].w);
            if (W.Count != 1 || !W.Has(8)) return;
            foreach (var s in R) {
                var e = s.e!;
                while (e.op == "cv" && e.a[0]!.T.n == 1) e = e.a[0]!;
                N wide(N x) => x.op == "c" ? C((Int)x.x & 255, 8) : new N("cv", [x], (2, 8));
                s.e = new N("cv", [B(AND, wide(e.a[0]!), wide(e.a[1]!), 8, 2)], (e.T.c == 1 ? 1 : 2, 1));
                narrows += 1;
            }
            scan();
        }
        /// <summary>the instructions that set rax last on some way to a `ret`</summary>
        Set<long> raxes() {
            Set<long> D = [], seen = []; Lst<(long b, long k)> todo = [];
            foreach (var (k, x) in enumerate(ins)) if (x.mn == "ret" && blk.Has(k)) todo.Add((blk[k], k));
            while (todo.Count > 0) {
                var (b, k) = todo.Pop();
                if (lastwrite("rax", k, B0[b].start) is long d) D.Add(d);
                else foreach (var p in B0[b].pred) if (!seen.Has(p)) { seen.Add(p); todo.Add((p, B0[p].end)); }
            }
            return D;
        }
        /// <summary>could GoptSingleUseCopyPropLegal 1009b880 put the value of statement d (block i, position p) into its only reader u
        /// (block j, position q)?  Nothing on the ways between them may change what the value is made from; no loop is entered</summary>
        // rclow.py:686
        public bool stays_put(rclow.St d, long i, long p, rclow.St u, long j, long q) {
            var rd = set(d.e!.walk().Where(n => n.op == "r").Select(n => n.x));
            var ms = list(d.e.walk().Where(n => n.op == "m"));
            bool stops(St s) => s.kind == "def" && rd.Has(s.d) || s.kind == "store" && any(ms, m => alias(s.dn, m)) ||
                Py.on(ms) && s.e is not null && effect(s.e);
            if (i == j) return p < q && !any(B[i].S.Cut(p + 1, q), stops);
            var go = order.ToDict(a => a, a => list(goes(a).Where(b => b != i)));
            Set<long> ahead = []; var todo = list(go[i]);
            while (Py.on(todo)) {
                long a = todo.Pop();
                if (!ahead.Has(a)) {
                    ahead.Add(a);
                    if (a != j) todo.Extend(go[a]);
                }
            }
            Set<long> back = [j]; todo = [j];
            var pred = new Dict<long, Lst<long>>();
            foreach (var a in order)
                foreach (var b in go[a]) pred.SetDefault(b, () => []).Add(a);
            while (Py.on(todo))
                foreach (var a in pred.Get(todo.Pop(), []))
                    if (ahead.Has(a) && !back.Has(a)) {
                        back.Add(a);
                        todo.Add(a);
                    }
            foreach (var a in back) {                         // a way round that does not pass d: a loop between them
                Set<long> seen = []; todo = list(go[a]);
                while (Py.on(todo)) {
                    long b = todo.Pop();
                    if (b == a) return false;
                    if (!seen.Has(b)) {
                        seen.Add(b);
                        todo.Extend(go[b]);
                    }
                }
            }
            return ahead.Has(j) && !any(B[i].S.Cut(p + 1), stops) && !any(B[j].S.Cut(null, q), stops) &&
                !any(back.Where(a => a != j).SelectMany(a => B[a].S), stops);
        }
        /// <summary>a branch that became a conditional move (SsaSearchCmovs) left one machine block, and the scheduler mixed what stood in
        /// front of the branch with what stood behind it: the block is cut at the cmov, so a value may have its first operations on
        /// one side and the last ones on the other.  With several readers it is a statement of its own, and the side is open:
        /// behind the branch (as cut) or in front of it ("1").  A value in front with its only reader behind is computed there, or
        /// it is a part of the reader's expression ("2")</summary>
        // rclow.py:726
        public void unsplit() {
            splits = 0; splits2 = 0; string how = (string)opts.Get("split", "");
            if (arms == 0 || how == "0") return;
            scan();
            foreach (var j in list(order))
                foreach (var s in list(B[j].S)) {
                    if (!(s.kind is "def" or "store") || s.e is null || effect(s.e) || s.e.op is "r" or "c" or "f" ||
                            s.kind == "def" && use.Get(s.dw, []).Count < 2) continue;
                    long q = B[j].S.Index(s); long? mb = blk.Opt(s.k), H = null;
                    foreach (var n in s.nodes()) {
                        var D = n.op == "r" ? dfn.Get(n.i, []) : [];
                        if (D.Count == 1 && D[0].Item1 != j && blk.Opt(D[0].Item3.k) == mb && use.Get(n.i, []).Count == 1 &&
                                D[0].Item3.e is not null && !(D[0].Item3.e!.op is "r" or "c" or "f"))
                            H = H is null || order.Index(D[0].Item1) > order.Index(H.Value) ? D[0].Item1 : H;
                    }
                    if (H is null || !Py.on(B[H.Value].S) || B[H.Value].S[-1].kind != "br") continue;
                    var rd = set(s.nodes().Where(n => n.op == "r").Select(n => n.x)); var ms = list(s.nodes().Where(n => n.op == "m")); if (s.kind == "store") ms.Add(s.dn);
                    Set<Val> own = s.kind == "def" ? [s.d] : [];
                    Set<long> seen = []; var todo = goes(H.Value); bool ok = true;
                    while (Py.on(todo) && ok) {                 // the blocks between: the arms, and the pieces of the same machine block
                        long a = todo.Pop();
                        if (!seen.Has(a) && a != j) {
                            seen.Add(a);
                            ok = a != H && all(B[a].S, x => blk.Opt(x.k) == mb);
                            todo.Extend(goes(a));
                        }
                    }
                    var T = seen.SelectMany(a => B[a].S).ToLst() + B[j].S.Cut(null, q) + B[H.Value].S.Cut(-1);
                    if (ok)
                        foreach (var x in T)
                            if (x.kind == "def" && (rd.Has(x.d) || own.Has(x.d)) || any(x.nodes(), n => n.op == "r" && own.Has(n.x)) ||
                                    Py.on(ms) && (x.e is not null && effect(x.e) || x.kind == "store" && any(ms, m => alias(x.dn, m))) ||
                                    s.kind == "store" && any(x.nodes(), n => n.op == "m" && alias(n, s.dn))) {
                                ok = false;
                                break;
                            }
                    if (!ok) continue;
                    splits += 1;
                    if (how == "1") {
                        B[j].S.Pop(q);
                        B[H.Value].S.Insert(B[H.Value].S.Count - 1, s);
                        scan();
                    }
                }
            foreach (var v in list(dfn)) {                    // one reader: the value belongs into it (GoptSingleUseCopyProp)
                var (D, U) = (dfn.Get(v, []), use.Get(v, []));
                if (D.Count != 1 || U.Count != 1 || cls.Opt(v) != 5 || D[0].Item3.kind != "def") continue;
                var ((i, p, d), (j, q, u, n)) = (D[0], U[0]);
                if (i != j && blk.Opt(d.k) is not null && blk.Opt(d.k) == blk.Opt(u.k) && n.T == d.e!.T &&
                        !effect(d.e) && stays_put(d, i, p, u, j, q)) {
                    splits2 += 1;
                    if (how == "2") {
                        n.set(d.e);
                        B[i].S.Pop(p);
                        scan();
                    }
                }
            }
        }
        /// <summary>GoptSingleUseCopyProp 1010c770 puts the value of a variable with one definition and one reader into the reader, also
        /// across blocks, and counts both at the BASE symbol: two members of one local struct are never single.  A float value that
        /// is computed ahead of the block of its only reader although nothing stands in the way was such a member (NiPoint2 /
        /// NiPoint3 locals).  The members of one struct: the values computed next to each other</summary>
        // rclow.py:785
        public void structs() {
            fld = new();
            string how = (string)opts.Get("fld", "");
            if (how == "0") return;
            scan();
            var at = enumerate(order).ToDict(t => t.x, t => t.i); Lst<(long, long, long)> F = []; Set<long> C_ = [];
            foreach (var (v, D) in dfn.Items) {
                var U = use.Get(v, []);
                if (pweb.Contains(v) || cls.Opt(v) != 5 || !(size.Opt(v) is 4 or 8) || any(D, t => t.Item3.kind != "def") ||
                        any(U, t => t.Item4.T != (5, size[v])) || !Py.on(U)) continue;
                F.Add((at[D[0].Item1], D[0].Item2, v));
                if (D.Count != 1 || U.Count != 1 || D[0].Item3.e!.op is "r" or "c" or "f" || effect(D[0].Item3.e!)) continue;
                var ((i, p, d), (j, q, u, _)) = (D[0], U[0]);
                if (i != j && blk.Opt(d.k) == blk.Opt(u.k) && how != "all") continue;                         // only a conditional move between them: the scheduler mixed the two sides
                if ((i != j || how == "all") && stays_put(d, i, p, u, j, q)) C_.Add(v);
            }
            F.Sort();
            long g = 0;
            foreach (var (k, (a, _, v)) in enumerate(F)) {
                if (!C_.Has(v) || fld.Has(v)) continue;
                var M = list(F.Cut(k).Where(t => t.Item1 == a && size[t.Item3] == size[v]).Select(t => t.Item3));
                M = M.Cut(null, next(enumerate(M).Where(t => !C_.Has(t.x)).Select(t => t.i), M.Count));
                if (M.Count < 2) {                            // one alone: the value in front of it or behind it is a member too
                    var N_ = list(reversed(F.Cut(null, k)).Where(t => t.Item1 == a && !fld.Has(t.Item3) && size[t.Item3] == size[v]).Select(t => t.Item3)).Cut(null, 1);
                    if (!Py.on(N_)) N_ = list(F.Cut(k + 1).Where(t => t.Item1 == a && size[t.Item3] == size[v]).Select(t => t.Item3)).Cut(null, 1);
                    M = Py.on(N_) ? N_ + M : [];
                }
                foreach (var (x, w) in enumerate(M)) fld[w] = (g, x * size[v], M.Count * size[v]);
                if (Py.on(M)) g += 1;
            }
            fldc = C_.Count;
        }
        /// <summary>is a home cell in front of the saved registers skipped?  True / False, None when no register is saved there.  A
        /// local in the first cell that can be had (small ones come first in ColorStackElements): nothing lies in front of it</summary>
        // rclow.py:826
        public bool? lone() {
            Set<long> S = [], U = [];
            foreach (var (k, x) in enumerate(ins))
                foreach (var (i, o) in enumerate(x.ops))
                    if (o.k == "m" && o.@base == "rsp" && fn.rsp.Get(k) is not null) {
                        long e = fn.rsp[k]!.Value + o.disp;
                        if (0 < e && e < 40) {
                            U.Add(fdiv(e, 8) * 8);
                            if (i == 0 && x.mn == "mov" && k < 40 && x.ops[1].k == "r" && KEPT.Has(x.ops[1].reg!) && x.ops[1].w == 64) S.Add(e);
                        }
                    }
            if (!Py.on(S)) {
                var V = list((set(objs) | slots).Where(o => 8 <= o && o < 0x28 && !homed.Has(o) && !saves.Has(o)));
                return Py.on(V) && fdiv(min(V), 8) <= @params.Count + 1 && opts.Get("lone") != "0" ? false : null;
            }
            return any(new long[] { 8, 16, 24, 32 }, c => c < max(S) && !U.Has(c));
        }
        /// <summary>is this the home cell of a parameter of at most 4 bytes?  ColorStackElements 100e1b40 (l. 57-58, 92) offers a local as many bytes as the parameter has, rounded up to 4:
        /// what lies there has at most 4 (option homew)</summary>
        public bool narrow(long e) {
            long i = fdiv(e - 8, 8);
            return opts.Get("homew") != "0" && 0 <= i && i < min(4, pweb.Count) && size.Get(pweb[i], 8) <= 4;
        }
        /// <summary>is the function built for speed?  The bit MscProcessPragstat 10189b30 takes from the function's options (/Ot, /Os)</summary>
        // rclow.py:844  (types not seen at run time)
        public bool speed => !any(rcbench.flag_sets_of(addr, []), q => any(q, f => f is "/O1" or "/Os"));
        /// <summary>a call directly in front of the epilogue that is no jump although nothing in sight forbids it.  LoCheckCallRetToJmp
        /// 1016cfe0 leaves the call when the callee could reach an object of this function, and a small struct passed to this
        /// function by value counts as one, whether it is used or not.  Returns the number of the parameter that is one (behind
        /// the last: one more, which nobody reads), None when there is no such call</summary>
        /// <summary>does the function end in a call that became a jump (LoFinalTryCallRetToJmp 1016cba0)?  Then LoCheckCallRetToJmp 1016cfe0 found no local,
        /// temporary or parameter of this frame in the call's memory sets (ch20 20.45 step 3)</summary>
        public bool tailcall() => any(enumerate(ins), t => t.x.mn == "jmp" && args.Has(t.i));
        // rclow.py:849
        public long? stays() {
            if (Py.on(objs) || fn.eh is not null || opts.Get("byval") == "0" || piece(addr) || any(enumerate(ins), t => t.x.mn == "jmp" && args.Has(t.i))) return null;
            bool hit = false; var goal = set(ins.Where(x => x.mn[0] == 'j' && Py.on(x.ops) && x.ops[0].k == "i").Select(x => x.ops[0].val));
            foreach (var (k, x) in enumerate(ins)) {
                if (x.mn != "ret") continue;
                long j = k - 1; bool late = goal.Has(x.addr), shared = false;
                while (j >= 0 && (ins[j].mn == "pop" || ins[j].mn == "add" && ins[j].ops[0].k == "r" &&
                                  ins[j].ops[0].reg == "rsp" || ins[j].mn is "mov" or "movaps" or "lea" &&
                                  ins[j].ops[0].k == "r" && EPI.Has(ins[j].ops[0].reg!) && ins[j].ops[1].k == "m" &&
                                  ins[j].ops[1].@base is "rsp" or "r11")) {
                    if (goal.Has(ins[j].addr)) {
                        if (ins[j].mn == "pop") late = true;
                        else shared = true;
                    }
                    j -= 1;
                }
                if (late || j < 0 || ins[j].mn != "call" || !args.Has(j)) continue;                           // a way that joins behind the marker of the epilogue: never a jump
                long n;
                if (shared || goal.Has(ins[j + 1].addr)) {    // LoFinalTryCallRetToJmp 1016cba0 copies an exit that several ways
                    var T = ins.Cut(j + 1, k + 1);            // share when it is shorter than 8 bytes (/Os: never)
                    n = sum(T, y => y.size);
                    if (!any(T, y => y.mn == "pop") && T[0].mn == "add" && T[0].ops[1].val == (max(0x20, 8 * len(args[j])) + 15 & ~15) + 8)
                        n -= 4;                               // the frame is the argument area alone: it goes away
                    if (n >= 8 || !speed) continue;
                }
                n = args[j].Count;
                if (n > 4) {                                  // the same places of the caller's own area are no obstacle
                    var c = order.SelectMany(i => B[i].S).SelectMany(t => t.nodes()).FirstOrDefault(q => q.op == "call" && q.call.k == j);
                    var A = c is not null && c.a.Count >= n ? c.a.Cut(c.a.Count - n) : [];
                    if (pweb.Count < n || !Py.on(A) || any(range(4, n), i => strip(A[i]!) != pweb[i] || dfn.Has(pweb[i]))) return null;
                }
                hit = true;
            }
            if (!hit) return null;
            if (((string)opts.Get("byval", "")).Cut(null, 1) == "p") return int64(((string)opts["byval"]).Cut(1));
            var G = list(enumerate(@params.Cut(null, 4)).Where(t => t.x.Item1.IsStr && rcfn.ARG_G.Contains((string)t.x.Item1)).Select(t => t.i));
            Set<long?> back = [];
            foreach (var (k, x) in enumerate(ins))
                foreach (var (i, o) in enumerate(x.ops))
                    if (o.k == "m" && i != 0 && fr.Get(k) is not null) back.Add(soff(o, k));
            foreach (var i in G)
                if (homed.Has(8 + 8 * i) && back.Has(8 + 8 * i)) return i;
            var used = set(order.SelectMany(i => B[i].S).SelectMany(t => t.nodes()).Where(q => q.op == "r").Select(q => q.x));
            foreach (var i in G)
                if (i < pweb.Count && !used.Has(pweb[i])) return i;
            return @params.Count;
        }
        // rclow.py:904
        public static long? strip(rclow.N n) {
            while (n.op == "cv") n = n.a[0]!;
            return n.op == "r" ? n.i : null;
        }
        /// <summary>`mov dword [cell], 0` in front of the first call, the cell never touched again: the last argument of a call, or
        /// the flag the front end keeps for an object the function returns by value (its cleanup when the function is left by
        /// an exception)</summary>
        // rclow.py:909
        public Set<long> flagstore() {
            var seen = new Dict<long, Lst<long>>(); Lst<long> @out = [];
            foreach (var (k, x) in enumerate(ins))
                foreach (var o in x.ops)
                    if (o.k == "m" && fr.Get(k) is not null) {
                        var e = soff(o, k);
                        if (e is not null) seen.SetDefault(e.Value, () => []).Add(k);
                    }
            Set<string> zero = [];                            // registers that hold 0
            foreach (var (k, x) in enumerate(ins)) {
                if (x.mn == "call" || x.mn[0] == 'j') break;
                bool z = x.mn == "xor" && x.ops[0].k == "r" && x.ops[1].k == "r" && x.ops[0].reg == x.ops[1].reg && x.ops[0].w >= 32;
                if (Py.on(x.ops) && x.ops[0].k == "r" && !z) foreach (var q in written(x)) zero.Discard(q);
                if (z) zero.Add(x.ops[0].reg!);
                if (x.mn == "mov" && x.ops[0].k == "m" && x.ops[0].w == 32 && (x.ops[1].k == "i" && x.ops[1].val == 0 || x.ops[1].k == "r" && opts.Get("area16") != "0" && zero.Contains(x.ops[1].reg!))) {
                    var e = soff(x.ops[0], k);
                    if (e is not null && e < 0 && seen[e.Value] == new Lst<long> { k }) @out.Add(k);
                }
            }
            return set(@out);
        }
        /// <summary>offset of a memory operand from the entry stack pointer, None when it is no frame address</summary>
        // rclow.py:929
        public long? soff(rcfn.Op o, long k) {
            long step = bias is not null && o.index is not null && IXB ? o.scale * bias.Get((k, o.index), 0) : 0;      // the index was stepped between here and the place the access stood at (SchmdBreakDep 100e5fa0)
            if (o.@base == "rsp") return fn.rsp.Get(k) is not null ? fn.rsp[k] + o.disp + step : null;
            if (!fr.Has(k)) return null;                          // in a loop that was read as one block operation
            var f = fr[k].Opt(o.@base!);
            return f is not null ? f + o.disp + step : null;
        }
        static readonly bool IXB = env("RC_IXB") != "0";
        // rclow.py:936
        public Lst<string> written(rcfn.Ins x) {
            string mn = x.rep ? x.mn.Words()[-1] : x.mn;
            if (mn is "cmp" or "test" or "push" or "jmp" or "ret" or "bt" || mn.StartsWith("comis", "ucomis") ||
                    mn[0] == 'j' && rcfn.CC.Has(mn.Cut(1))) return [];
            if (mn == "call") return rcfn.kept(ins, ins.IndexOf(x), x.ops.Count == 1 && x.ops[0].k == "i" ? x.ops[0].val : null) is { } KP ? new Lst<string>(rcfn.VOLATILE.Where(r => !KP.Contains(r))) : rcfn.VOLATILE;      // LoAddCallScratchRegs 100be5f0
            Lst<string> @out = Py.on(x.ops) && x.ops[0].k == "r" ? [x.ops[0].reg!] : [];
            if (mn is "cdq" or "cqo") @out = ["rdx"];
            else if (mn is "cdqe" or "cwde") @out = ["rax"];
            else if (mn is "mul" or "div" or "idiv" || mn == "imul" && x.ops.Count == 1) @out = ["rax", "rdx"];
            else if (mn is "xchg" or "xadd" && x.ops[1].k == "r") @out.Add(x.ops[1].reg!);
            else if (mn == "cmpxchg") @out.Add("rax");
            else if (mn == "rdtsc") @out = ["rax", "rdx"];
            else if (mn == "cpuid") @out = ["rax", "rbx", "rcx", "rdx"];
            else if (x.rep) @out = ["rcx", "rdi", "rsi", "rax"];
            return @out;
        }
        /// <summary>registers that hold a stack address (offset from the entry stack pointer) before each instruction</summary>
        // rclow.py:958
        public void frames() {
            long first = fn.blocks[0].idx;
            var IN = new Dict<long, Dict<string, long>> { [first] = new() }; Lst<long> work = [first]; fr = new();
            // blocks without a way from the entry (the body behind `__except`, reached from the exception dispatch): roots with nothing known of the frame registers
            foreach (var rb in fn.blocks) if (rb.idx != first && rb.pred.Count == 0 && !IN.Has(rb.idx)) { IN[rb.idx] = new(); work.Add(rb.idx); }
            while (Py.on(work)) {
                long i = work.Pop();
                var st = IN[i].Copy();
                var b = B0[i];
                foreach (var k in range(b.start, b.end)) {
                    fr[k] = st.Copy();
                    var (x, o) = (ins[k], ins[k].ops);
                    long? @new = null;
                    if (x.mn == "mov" && o[0].k == o[1].k && o[1].k == "r" && o[0].w == 64) @new = o[1].reg == "rsp" ? fn.rsp.Get(k) : st.Opt(o[1].reg!);
                    else if (x.mn == "lea" && o[0].w == 64 && !Py.on(o[1].index) && !(o[1].@base is null or "rip")) @new = soff(o[1], k);
                    else if (x.mn is "add" or "sub" && o[0].k == "r" && o[1].k == "i" && st.Has(o[0].reg!)) @new = st[o[0].reg!] + (x.mn == "add" ? o[1].val : -o[1].val);
                    foreach (var r in written(x)) st.Pop(r, 0);
                    if (@new is not null && o[0].reg != "rsp") st[o[0].reg!] = @new.Value;
                }
                foreach (var s in b.succ) {
                    var m = !IN.Has(s) ? st.Copy() : new Dict<string, long>(IN[s].Items.Where(t => st.Opt(t.k) == t.v));
                    if (m != IN.Get(s)) {
                        IN[s] = m;
                        work.Add(s);
                    }
                }
            }
        }
        /// <summary>registers written on some way before a block</summary>
        // rclow.py:986
        public void ways() {
            var made = fn.blocks.ToDict(b => b.idx, b => set(range(b.start, b.end).SelectMany(k => written(ins[k]))));
            var had = fn.blocks.ToDict(b => b.idx, b => new Set<string>());
            bool ch = true;
            while (ch) {
                ch = false;
                foreach (var b in fn.blocks) {
                    var v = set(b.pred.Where(p => had.Has(p)).SelectMany(p => had[p] | made[p]));
                    if (Py.on(v - had[b.idx])) {
                        had[b.idx].Update(v);
                        ch = true;
                    }
                }
            }
            this.had = had;
        }
        /// <summary>how many parameters there can be.  A local shares the home cell of a parameter only when that one is read as a
        /// plain operand on every way (MdmFlagUnsafeForStackPackParams): a local in the home cell of a register that the
        /// function's own code never reads shows that there is no such parameter.
        /// A saved register takes any home cell nothing names (MdmUsesOneParamHomeLocation 1008fc00), which says nothing as a rule.  In a function with a cookie GSShadowPtrParams 100967f0 works with copies of the
        /// parameters, and the mark it leaves (0x577) names every parameter that has a copy, and one that is handed on has as a rule: a saved register in home cell i shows that parameter i is not handed on, a cell passed
        /// over that it may be (rc_passes 102.42; RC_SAVEHOME=0)</summary>
        // rclow.py:1001
        /// <summary>the first parameter that a saved register shows is not handed on (`most`); the first text has no more parameters than that</summary>
        public long? unused;
        static readonly bool SAVEHOME = env("RC_SAVEHOME") != "0";
        public long? most() {
            Set<string> own = []; Set<long> cells = [], saves = [];
            foreach (var (k, x) in enumerate(ins)) {
                string mn = x.mn;
                bool zero = x.ops.Count > 1 && x.ops[0].k == "r" && (
                    mn is "xor" or "sub" or "sbb" or "xorps" or "xorpd" or "pxor" && x.ops[1].k == "r" && x.ops[0].reg == x.ops[1].reg
                    || mn == "or" && x.ops[1].k == "i" && x.ops[1].val == -1);
                foreach (var (i, o) in enumerate(x.ops)) {
                    Lst<string?> R;
                    if (o.k == "m") {
                        R = [o.@base, o.index];
                        long? e = fr.Get(k) is not null ? soff(o, k) : null;
                        if (e is not null && 8 <= e && e < 40) {
                            cells.Add(fdiv(e.Value, 8) - 1);
                            var q = x.ops.Count == 2 ? x.ops[1 - i] : null;
                            if (mn == "mov" && i == 0 && q!.k == "r" && rcfn.SAVED.Contains(q.reg!) && fresh(k, q.reg!)) saves.Add(fdiv(e.Value, 8) - 1);
                        }
                    } else if (o.k == "r" && !zero && !(i == 0 && mn is "mov" or "lea" or "pop" or "movzx" or "movsx" or "movsxd" or "movss" or
                                                        "movsd" or "movaps" or "movups" or "movd" or "movq" || mn.StartsWith("set"))) R = [o.reg];
                    else R = [];
                    own.Update(list(R.Where(r => (rcfn.ARG_G.Contains(r!) || rcfn.ARG_X.Contains(r!)) && fresh(k, r!)).Select(r => r!)));
                }
            }
            if (fn.eh is not null) {                          // what only the cleanup code reads
                var (rd, wr) = rceh.cells(va);
                foreach (var q in new[] { rd, wr }) cells.Update(q.Where(e => 8 <= e && e < 40).Select(e => fdiv(e, 8) - 1));
            }
            var n = list(range(4).Where(i => own.Has(rcfn.ARG_G[i]) || own.Has(rcfn.ARG_X[i])));
            var free = list(sorted(cells - saves).Where(i => !n.Contains(i)));
            long? top = Py.on(free) && !(Py.on(n) && n[-1] > min(free)) ? min(free) : null; unused = null;
            if (SAVEHOME && fn.cookiecell is not null && saves.Count > 0) {
                // the free cells are taken in their order, so one that was passed over below the last save belongs to a parameter that is used
                // What the code shows to be read on some way (in a loop that writes the register later: 0x14245f970), here or by a callee, counts before the cell: a handed-on parameter can go without a copy (0x14245f5f0)
                var live = rcsig.live_in(va).Item1;
                long used = max(n.Concat(range(0, 4).Where(i => live.Has(rcfn.ARG_G[i]) || live.Has(rcfn.ARG_X[i]))).Concat(range(0, max(saves)).Where(i => !saves.Contains(i))).Append(-1));
                if (saves.Where(i => i > used).ToLst() is { Count: > 0 } behind) { unused = min(behind); top = min(top ?? 4, unused.Value); }
            }
            return top;
        }
        /// <summary>locations and types of the parameters and of every call's arguments</summary>
        // rclow.py:1033
        public void signature() {
            static (long, long)? T(Val pt, rcsem.V? val = null) {
                if (Py.on(pt) && pt[0] == "i" && Py.on(pt[1])) return (Py.on(pt[2]) ? 1 : 2, fdiv((long)pt[1], 8));
                if (Py.on(pt) && pt[0] == "p") return (1, 8);
                if (Py.on(pt) && pt[0] == "f") return (5, fdiv((long)pt[1], 8));
                if (val is null) return null;
                return (val.t == "f" ? 5 : val.t == "v" ? 12 : 0, fdiv(val.w, 8));
            }

            @params = [];                                     // (location, type or None)
            foreach (var (i, q) in enumerate(dec.@params)) {
                var (kind, pt) = (q[0], q[1]);
                Val loc = i >= 4 ? new Tup("s", 0x28 + 8 * (i - 4)) : (Val)(kind == "x" ? rcfn.ARG_X[i] : rcfn.ARG_G[i]);
                @params.Add((loc, T(pt)));
            }
            var top = most();
            if (top is not null && !dec.sk.Has("params")) @params = @params.Cut(null, top);
            var np = opts.Get("np");
            added = list(range(@params.Count, min(np.IsStr ? Py.on(np) ? int64((string)np) : 0 : Py.on(np) ? (long)np : 0, 4)));
            @params.Extend(list(added.Select(i => ((Val)rcfn.ARG_G[i], ((long, long)?)(1, 8)))));
            (args, loose, sigs, scanned) = (new(), [], new(), []);
            foreach (var c in dec.calls) {
                Lst<(Val, (long, long))> L = [];
                var (x, k) = (c.call, c.ins!.Value);
                if (cutoff.Has(k)) continue;
                sigs[k] = x.sig; if (x.target is long to && rcsig.live_in(to) is var (few, _, _) && rcsig.live_in(to, 0, true).Item1 - few is { Count: > 0 } more) onwards[k] = more;
                if (x.sig is null || x.sig.src == "live-") loose.Add(k);
                else if (x.sig.src == "live" && opts.Get("ign") != "0") scanned.Add(k);
                var rsp = x.rsp;
                var G = list(x.args!);
                while (top is not null && G.Count > top && G.Count <= 4 && G[-1][0].As<rcsem.V>()!.op == "init" &&
                        G[-1][0].As<rcsem.V>()!.x is var w0 && (w0 == rcfn.ARG_G[G.Count - 1] || w0 == rcfn.ARG_X[G.Count - 1])) G.Pop();                       // nothing of the caller's is there
                foreach (var (i, q) in enumerate(G)) {
                    var (val, kind, pt) = (q[0].As<rcsem.V>()!, q[1], q[2]);
                    var t = T(pt, val)!.Value;
                    if (i >= 4) {
                        if (rsp is null) throw new rcfn.Unsupported("stack argument of a tail call");
                        var w = x.sw!.Opt(i);
                        L.Add((new Tup("s", rsp + (x.tail ? 0x28 : 0x20) + 8 * (i - 4)), Py.on(w) ? (t.Item1, fdiv(w.Value, 8)) : t));      // a tail jump's: the caller's own parameter slots
                    } else {
                        if (kind == "x" && t.Item1 != 5) t = (5, 4);      // vectors are handed over by address: a register holds a float
                        if (kind != "x" && T(pt) is null && t != (0, 8) && (opts.Get("arg8") != "0" && moved8(k, rcfn.ARG_G[i]) || lastwrite(rcfn.ARG_G[i], k, B0[blk[k]].start) is long mx && umax(mx))) t = (0, 8);                    // the value went through memory in a narrower type (a union)
                        else if (kind != "x" && t.Item1 != 5 && t.Item2 < 8 && opts.Get("arg8") != "0" && env("RC_ARG8") != "0" && moved8(k, rcfn.ARG_G[i])) t = (0, 8);      // whatever the signature says: LoLoadArgIntoReg 10147ae0 moves as many bytes as the parameter has
                        L.Add((kind == "x" ? rcfn.ARG_X[i] : rcfn.ARG_G[i], t));
                    }
                }
                foreach (var i in range(x.nsig ?? 0, min(L.Count, 4)))
                    if (L[i].Item1 == rcfn.ARG_G[i] && tlsleft(k, rcfn.ARG_G[i])) {
                        L.DelCut(i);
                        break;
                    }
                while (on("swaps") && (x.nsig ?? 0) < L.Count && L.Count <= 4 && L[-1].Item1 == rcfn.ARG_G[L.Count - 1] && swapped(k, L.Count - 1)) L.Pop();
                args[k] = L;
            }
            if (opts.Get("out") != "0") outgoing();
            var rt = dec.ret_ty;
            ret = rt is null ? null : rt[0] == "f" ? (5, fdiv((long)rt[1], 8)) : rt[0] == "v" ? (12, 16) :
                rt[0] == "p" ? (1, 8) : (rt[2].IsNone ? 0 : Py.on(rt[2]) ? 1 : 2, fdiv((long)rt[1], 8));
            if (dec.ret_zeroed && opts.Get("wide") != "0") ret = (0, 4);                                      // a byte set in a register zeroed for it: the result is wider
            retbytes = ret is (0, 0) or (0, 4) or (1, 4) or (2, 4) && retbyte();
            if (retbytes && opts.Get("rb") != "0") ret = (2, 1);
            if (ret is not null && ret.Value.Item1 is 0 or 1 or 2 && ret.Value.Item2 != 1 && on("ret1") && retlow()) ret = (2, 1);
            if (ret is (0, 4) or (1, 4) or (2, 4) && any(
                    enumerate(ins), t => t.x.text == "mov eax, eax" && ins[last(t.i)].mn == "ret"))
                ret = (2, 8);                                 // a 4-byte value extended for its reader: the result has 8 bytes
            if (mcpy.Count > 0 && any(raxes(), mcpy.Has)) ret = null;      // the way through the loop left its counter in rax: nothing is handed back
        }
        /// <summary>was register r last set for the address of a thread-local variable (`mov ecx,[_tls_index]; mov rax,gs:[58h]; mov edx,offset;
        /// mov rax,[rax+rcx*8]; .. [rdx+rax]`)?  The compiler made that value for itself: it is no argument of the call k</summary>
        // rclow.py:1102
        public bool tlsleft(long k, string r) {
            long lo = B0[blk[k]].start;
            var d = lastwrite(r, k, lo);
            var x = d is not null ? ins[d.Value] : null;
            if (x is null || x.mn != "mov" || x.ops[0].k != "r") return false;

            var o = x.ops[1];
            if (o.k == "m") return Py.on(o.seg) || o.@base == "rip" && o.target == tls()["ix"];
            if (o.k != "i" || x.ops[0].w != 32 || !(0 < o.val && o.val < tls()["hi"] - tls()["lo"])) return false;
            foreach (var (q, y, blocks) in tlsregs(lo, k))
                if (q > d && any(y.ops, o => o.k == "m" && (o.@base is not null && blocks.Has(o.@base) || o.index is not null && blocks.Has(o.index)) && (r == o.@base || r == o.index)) ||
                        q > d && y.mn == "add" && y.ops[1].k == "r" && y.ops[1].reg == r && y.ops[0].k == "r" && blocks.Has(y.ops[0].reg!)) return true;
            return false;
        }
        /// <summary>(instruction, its number, registers that hold the thread's own block in front of it) of a stretch of one block</summary>
        // rclow.py:1122
        public IEnumerable<(long, rcfn.Ins, Set<string>)> tlsregs(long lo, long hi) {
            Set<string> blocks = [], arrays = [];
            foreach (var q in range(lo, hi)) {
                var y = ins[q];
                yield return (q, y, blocks);
                var o = y.mn == "mov" && y.ops.Count > 1 && y.ops[0].k == "r" ? y.ops[1] : null;
                bool @new = o is not null && o.k == "m" && Py.on(o.index) && o.scale == 8 && o.disp == 0 && o.@base is not null && arrays.Has(o.@base);
                var gone = set(written(y));
                (blocks, arrays) = (blocks - gone, arrays - gone);
                if (@new) blocks.Add(y.ops[0].reg!);
                else if (o is not null && o.k == "m" && Py.on(o.seg)) arrays.Add(y.ops[0].reg!);
            }
        }
        /// <summary>is the argument register r of the call k filled by an 8-byte move?  LoLoadArgIntoReg 10147ae0 (read) moves an argument into
        /// as much of its register as the argument has bytes, so the parameter has 8 whatever was stored in the place before</summary>
        // rclow.py:1137
        public bool moved8(long k, string r) {
            var d = lastwrite(r, k, B0[blk[k]].start);
            var x = d is not null ? ins[d.Value] : null;
            return x is not null && x.mn == "mov" && x.ops[0].k == "r" && x.ops[0].w == 64 && x.ops[1].k is "m" or "r";
        }
        /// <summary>every return hands over `movzx eax, r8`.  LoReturn 1018d940 moves the value into the part of rax that the type of the
        /// result has, and a byte copy between registers is written as movzx: `return v` of a byte variable.  A result of 4 bytes
        /// would be a conversion of the variable, the same instruction.  A constant on one of the ways to the return decides for the
        /// 4 bytes: FgEarlyTailDup 1016b3f0 copies the short return of a byte to that way, where the constant is written instead</summary>
        // rclow.py:1144
        public bool retbyte() {
            long n = 0;
            foreach (var b in fn.blocks) {
                if (b.end <= b.start || ins[b.end - 1].mn != "ret") continue;
                Lst<(rcfn.Block, long)> todo = [(b, b.end - 1)]; Set<long> seen = [];
                while (Py.on(todo)) {
                    var (q, e) = todo.Pop();
                    var k = next(range(e - 1, q.start - 1, -1).Where(k => written(ins[k]).Contains("rax")).Select(k => (long?)k), null);
                    if (k is null) {
                        if (!Py.on(q.pred)) return false;
                        foreach (var i in q.pred)
                            if (!seen.Has(i)) {
                                seen.Add(i);
                                todo.Add((B0[i], B0[i].end));
                            }
                        continue;
                    }
                    var x = ins[k.Value];
                    if (x.mn != "movzx" || x.ops[1].k != "r" || x.ops[1].w != 8 || x.ops[0].w != 32 || x.ops[1].reg == "rax") return false;
                    string r = x.ops[1].reg!;
                    if (!any(range(q.start, k.Value), j => written(ins[j]).Contains(r)) &&
                            any(q.pred, i => byteway(i, q.idx, r, []) is not null)) return false;
                    n += 1;
                }
            }
            return n > 0;
        }
        /// <summary>the constant that the low byte of register r holds on the way from block p to block q (None: not known; set in
        /// front of the way, or tested by the branch)</summary>
        // rclow.py:1175
        public long? byteway(long p, long q, string r, Set<(long, long)> seen) {
            if (seen.Has((p, q))) return null;
            seen.Add((p, q));
            var b = B0[p];
            var E = ins.Cut(b.start, b.end);
            if (b.term == "jcc" && E.Count > 1 && b.succ[0] != b.succ[-1] && E[-1].mn switch { "je" => b.succ[0], "jne" => b.succ[-1], _ => (long?)null } == q) {
                var t = E[-2];
                if (t.mn is "test" or "cmp" && t.ops[0].k == "r" && t.ops[0].reg == r && t.ops[0].w == 8) {
                    if (t.mn == "test" && t.ops[1].k == "r" && t.ops[1].reg == r) return 0;
                    if (t.mn == "cmp" && t.ops[1].k == "i") return t.ops[1].val & 255;
                }
            }
            foreach (var x in reversed(E))
                if (written(x).Contains(r)) {
                    if (x.mn == "xor" && x.ops[1].k == "r" && x.ops[1].reg == x.ops[0].reg) return 0;
                    return x.mn == "mov" && x.ops[1].k == "i" ? x.ops[1].val & 255 : null;
                }
            Set<long?> V = [];
            foreach (var i in b.pred)
                if (!seen.Has((i, p))) V.Add(byteway(i, p, r, seen));
            return V.Count == 1 ? V.Pop() : null;
        }
        /// <summary>the instruction behind k and the parts of the epilogue that follow it</summary>
        // rclow.py:1198  (types not seen at run time)
        public long last(long k) {
            k += 1;
            while (k < ins.Count - 1 && (ins[k].mn is "pop" or "add" || ins[k].mn.StartsWith("mov") && ins[k].ops[0].k == "r" &&
                                         EPI.Has(ins[k].ops[0].reg!) && ins[k].ops[1].k == "m" && ins[k].ops[1].@base is "rsp" or "r11")) k += 1;
            return k;
        }
        /// <summary>the lowest place of the frame that is read, whose address is taken, or that holds the state word (outgoing)</summary>
        public long lowest;
        /// <summary>may the place off be an argument of a call whose stack pointer is r: the area for arguments is a multiple of 16 bytes (MdmEstimateFrameInfo 1006b900), so a place
        /// between its end and the lowest local is none of them</summary>
        public bool inarea(long off, long r) => off + 8 <= (opts.Get("area16") == "0" ? lowest : r + fdiv(lowest - r, 16) * 16);
        /// <summary>fifth and later arguments a callee's own code does not show: the area for them lies below every other object of
        /// the frame, and optimized code stores nothing in vain.  So a store below all places that are read or whose address is
        /// taken, made on every way to a call behind the last call before it, is an argument of that call; the registers in
        /// front of it are arguments as well.  In a function with exception states nothing is scheduled (Schedule 100bf7e0): there the
        /// arguments are set right in front of the call, and a store with another store behind it is the flag of a built result</summary>
        // rclow.py:1206
        /// <summary>a local written in a `__try` body is treated as address-taken (ProcessEhAliasing 1018acd0, 05.4.6): each write of it goes to the frame, also where nothing in the
        /// function reads it again (the __finally piece or the filter reads it through the frame).  A store to a cell above the callees' home area inside the body, the block behind
        /// `__except` or the copy of the __finally body is such a local, not an argument of the next call.  RC_SEH; probe runs/low/claude/leafold/sj.cpp</summary>
        /// <summary>does block b read rax (eax) before anything in it writes rax?</summary>
        bool axfirst(rcfn.Block b) {
            static bool ax(string? r) => r is not null && rcfn.full(r) == "rax";
            foreach (var k in range(b.start, b.end)) {
                var x = ins[k]; if (x.mn == "nop") continue;
                int from = x.mn is "cmp" or "test" or "push" || x.ops.Count > 0 && x.ops[0].k == "m" ? 0 : 1;
                if (x.ops.Skip(from).Any(o => o.k == "r" && ax(o.reg)) || x.ops.Any(o => o.k == "m" && (ax(o.@base) || ax(o.index)))) return true;
                if (written(x).Contains("rax")) return false;
            }
            return false;
        }
        public Set<long> seh = [];
        public Set<long> sehcells() {
            var S = new Set<long>();
            if (!rcfn.Fn.SEHON || fn.scopes.Count == 0) return S;
            var R = new Lst<(long, long)>();
            foreach (var sc in fn.scopes) if ((sc.target != 0 && fn.sehbr.Count > 0 || fn.sehmark.Count > 0) && fn.at.TryGet(sc.begin, out long qb) && fn.at.TryGet(sc.end, out long qe)) R.Add((qb, qe));
            foreach (var i in fn.sehmark.Keys.ToList()) if (fn.sehmark[i].Any(q => q >= 0x20)) R.Add((i, fn.sehmark.Keys.Where(q => fn.sehmark[q].Contains(3) && q > i).DefaultIfEmpty(i).Min()));
            foreach (var h in fn.sehbr.Values) if (fn.blocks.FirstOrDefault(q => q.idx == h) is { } hb) R.Add((hb.start, hb.end));
            foreach (var (lo, hi) in R)
                foreach (var k in range(lo, hi)) {
                    var x = ins[k];
                    if (x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == "m" && x.ops[0].index is null && x.ops[0].@base == "rsp" && x.ops[0].disp >= 0x20 && soff(x.ops[0], k) is long so) S.Add(so);
                }
            return S;
        }
        public void outgoing() {
            lowest = 0;
            long top = 0; var W = new Dict<long, (long, (long, long))>();             // lowest place read or pointed to; instruction -> (place, type)
            foreach (var b in fn.blocks)
                foreach (var k in range(b.start, b.end)) {
                    var x = ins[k];
                    foreach (var (i, o) in enumerate(x.ops)) {
                        if (o.k != "m") continue;
                        var off = soff(o, k);
                        if (off is null || off >= 0) continue;
                        if (i != 0 || Py.on(o.index) || x.@lock || x.mn == "lea" || !x.mn.StartsWith("mov")) top = min(top, off.Value);
                        else if (!(fn.eh is not null && x.ops[1].k == "i" && x.ops[1].val == -2)) W[k] = (off.Value, (x.mn is "movss" or "movsd" ? 5 : 0, fdiv(o.w, 8)));
                    }
                }

            if (fn.eh is not null && fn.eh.frame_reg == 0) top = min(top, fn.eh.help - rceh.depth(fn.va));         // the state word is a local too
            seh = sehcells(); foreach (var c in seh) top = min(top, c);                                              // locals written in a `__try` body
            lowest = top;
            // what the last instructions `hit` accepts are on the ways to k, back to the call before; None: a way without one
            Lst<H>? last<H>(long k, Func<long, H?> hit) where H : struct {
                if (!blk.Has(k)) return null;                     // in a loop that was read as one block operation
                Lst<H> @out = []; Lst<(long, long)> todo = [(blk[k], k - 1)]; Set<long> seen = [];
                while (Py.on(todo)) {
                    var (bi, j) = todo.Pop();
                    var b = B0[bi];
                    bool found = false;
                    while (j >= b.start) {
                        if (ins[j].mn == "call") return null;
                        var h = hit(j);
                        if (h is not null) {
                            @out.Add(h.Value);
                            found = true;
                            break;
                        }
                        if (fn.eh is not null && !W.Has(j) && ins[j].mn.StartsWith("mov") && ins[j].ops[0].k == "m") return null;
                        j -= 1;
                    }
                    if (!found) {
                        if (!Py.on(b.pred)) return null;
                        foreach (var q in b.pred)
                            if (!seen.Has(q)) {
                                seen.Add(q);
                                todo.Add((q, B0[q].end - 1));
                            }
                    }
                }
                return @out;
            }
            foreach (var (k, L) in args.Items) {
                var r = fn.rsp.Get(k);
                if (r is null || ins[k].mn != "call" || !Py.on(W)) continue;
                Lst<(Val, (long, long))> C_ = [];
                while (true) {
                    long off = r.Value + 0x20 + 8 * C_.Count;
                    var h = inarea(off, r.Value) ? last<(long, long)>(k, j => W.Has(j) && W[j].Item1 == off ? W[j].Item2 : null) : null;
                    if (!Py.on(h)) break;
                    C_.Add((new Tup("s", off), max(h, t => t.Item2)));
                }
                if (C_.Count <= max(0, L.Count - 4)) continue;
                foreach (var i in range(L.Count, 4)) {
                    (Val, (long, long))? made(long j) {
                        var w = written(ins[j]);
                        if (w.Contains(rcfn.ARG_X[i]) && !w.Contains(rcfn.ARG_G[i])) return (rcfn.ARG_X[i], (5, ins[j].mn.Cut(-2) == "sd" ? 8 : 4));
                        if (w.Contains(rcfn.ARG_G[i])) {
                            var o = ins[j].ops[0];
                            return (rcfn.ARG_G[i], (0, o.k != "r" || o.w == 64 ? 8 : 4));
                        }
                        return null;
                    }
                    var h = last<(Val, (long, long))>(k, made);
                    if (h is null && fresh(k, rcfn.ARG_G[i]))
                        while (@params.Count <= i) @params.Add((rcfn.ARG_G[@params.Count], (1, 8)));          // a parameter that is only handed on
                    L.Add(Py.on(h) && set(h.Select(q => q.Item1)).Count == 1 ? h[0] : (rcfn.ARG_G[i], (0, 8)));
                }
                L.DelCut(4);
                L.Extend(C_);
                outs += 1;
            }
            if (opts.Get("outj") != "0") foreach (var (k, L) in args.Items) jumped(k, L);
        }
        /// <summary>the fifth and later arguments of a last call that became a jump (option outj).  LoCheckCallRetToJmp 1016cfe0 allows that for a call with stack arguments when the own parameter area is as large, each of them is
        /// moved into its place between the last call or branch and the call (or the callee is known not to use it), and the own parameter of that number is not read behind that move.  LoFinalTryCallRetToJmp 1016cba0 then
        /// makes the cell of that own parameter the target of the move, or takes the move out when it only puts the own parameter back in the same width (ArgumentIsSameSlotParameter 1016dad0).  So in front of the jump a
        /// store into such a cell that nothing reads any more is an argument, the cells below it without a store hold own parameters handed on, and the function has as many parameters itself.  Probe tj1.cpp</summary>
        void jumped(long k, Lst<(Val, (long, long))> L) {
            if (ins[k].mn != "jmp" || L.Count > 4 || cutoff.Has(k)) return;
            var S = new Dict<long, (long, long)>(); var seen = new Set<long>();
            for (long j = k - 1; j >= B0[blk[k]].start && ins[j].mn != "call"; j--) {
                var x = ins[j];
                foreach (var (i, o) in enumerate(x.ops)) {
                    if (o.k != "m" || soff(o, j) is not long at || at < 0x28) continue;
                    bool st = i == 0 && x.mn.StartsWith("mov") && !Py.on(o.index) && !x.@lock && o.w <= 64;
                    if (st && !seen.Has(at) && mod(at, 8) == 0) S[at] = (x.mn is "movss" or "movsd" ? 5 : 0, fdiv(o.w, 8));
                    seen.Add(at);
                }
            }
            if (S.Count == 0 || S.Keys.Any(at => any(enumerate(ins), t => t.x.mn == "lea" && t.x.ops[1].k == "m" && soff(t.x.ops[1], t.i) == at))) return;
            long n = fdiv(max(S.Keys) - 8, 8) + 1;
            while (@params.Count < n) @params.Add(@params.Count < 4 ? (rcfn.ARG_G[@params.Count], (1, 8)) : (new Tup("s", 8 + 8 * @params.Count), null));
            for (long i = L.Count; i < 4; i++) {
                var d = lastwrite(rcfn.ARG_G[i], k, B0[blk[k]].start); var f = lastwrite(rcfn.ARG_X[i], k, B0[blk[k]].start);
                if (f is not null && (d is null || d < f)) L.Add((rcfn.ARG_X[i], (5, ins[f.Value].mn.EndsWith("sd") ? 8 : 4)));
                else if (d is null && @params[i].Item1.IsStr && ((string)@params[i].Item1).StartsWith("xmm")) L.Add((@params[i].Item1, @params[i].Item2 ?? (5, 4)));
                else L.Add((rcfn.ARG_G[i], (0, d is not null && ins[d.Value].ops[0] is { k: "r", w: < 64 } ? 4 : 8)));
            }
            for (long i = 4; i < n; i++) L.Add((new Tup("s", 8 + 8 * i), S.Get(8 + 8 * i, @params[i].Item2 ?? (0, 8))));
            outs += 1;
        }
        /// <summary>end of the area for outgoing arguments a jump with stack arguments asks for: it was a call when the frame was laid out</summary>
        public Lst<long> jumpargs() => fn.frame == 0 ? [] : list(args.Items.Where(q => q.v.Count > 4 && ins[q.k].mn == "jmp").Select(q => -fn.frame + 8 * q.v.Count));
        /// <summary>the option esc: offsets of the frame whose address is taken</summary>
        static Set<long> nums(Val v) => v.IsNone ? [] : set(v.As<Lst<Val>>()!.Select(x => (long)x));

        /// <summary>a struct handed over by value in a register. ComputeAddressTaken 1010be60 marks every parameter of the entry's list whose type class is 6 or 7 (struct, class, union; 1, 2, 4 or 8 bytes) as address taken, whatever is
        /// done with it: it is no register candidate, lives in its home cell, is read from there again behind every call, and the function has no tail call. A scalar kept in its home cell is a spill of the allocator (NColor), which takes
        /// a callee-saved register as long as one is free. So: stored in front of the prologue, address not taken by the code, read from the cell, a callee-saved register left over. Option bycell: "0" off, "1" also when none is left; the other sign of such a parameter, a tail call that is missing: stays()</summary>
        /// <summary>does the function call itself?  Lower 10144c70 marks it (function +0xe8 bit 0x1000) when a call left after lowering names it, and NColMdPerFuncInit 100925b0 then takes r12 .. r15 out of the usable registers</summary>
        public bool selfcall() => ins.Any(x => x.mn == "call" && x.ops.Count > 0 && x.ops[0].k != "r" && (x.ops[0].target ?? x.ops[0].val) == fn.va);
        void bycell(Set<long> esc, Dict<long, long> hwid, Set<string> kept, Dict<long, (Set<long>, Set<long>)> wide) {
            (byst, bycells) = (new(), 0);
            foreach (var i in range(min(4, @params.Count))) {
                long o = 8 + 8 * i;
                if (!hwid.TryGet(o, out long n) || n is not (1 or 2 or 4 or 8) || !@params[(int)i].Item1.IsStr || ((string)@params[(int)i].Item1).StartsWith("xmm")) continue;
                if (any(esc, e => o <= e && e < o + 8) || !any(wide.Items, q => o <= q.k && q.k < o + 8 && Py.on(q.v.Item2)) || any(wide.Items, q => o + n <= q.k && q.k < o + 8)) continue;
                bool free = kept.Count < (selfcall() ? 4 : 8);
                bycells |= free ? 1L : 2L;
                if (opts.Get("bycell") == "0" || !free && opts.Get("bycell") != "1") continue;
                esc.Add(o); byst[i] = n;
            }
        }

        /// <summary>frame memory: objects whose address is taken, and slots (spilled values, saved registers)</summary>
        // rclow.py:1282
        public void stack() {
            var esc = nums(opts.Get("esc")); var acc = new Dict<long, Set<long>>(); Set<long> saves = []; Set<string> dirty; var points = new Dict<long, Lst<(long, bool)>>(); Set<long> got = [];
            var wide = new Dict<long, (Set<long>, Set<long>)>();                      // frame offset -> (widths written, widths read)
            homed = set(range(4, @params.Count).Select(i => 8 + 8 * i));
            Dict<long, long> hwid = new();                    // home cell filled in front of the prologue -> width of the store
            Set<string> kept = [];                            // the general callee-saved registers the function uses
            foreach (var b in fn.blocks)                      // the address of the thread's block put away: a cell of the compiler
                foreach (var (k, x, T) in tlsregs(b.start, b.end))
                    if (x.mn == "mov" && x.ops[0].k == "m" && x.ops[1].k == "r" && T.Has(x.ops[1].reg!) && soff(x.ops[0], k) is not null)
                        { fn.wall.Add(soff(x.ops[0], k)!.Value); threads.Add(soff(x.ops[0], k)!.Value); }
            pushed = [];
            // volatile locals: a frame cell loaded again while the register its value was stored from (or loaded into) still holds it, with no call and no store to memory between.  Store
            // forwarding would have taken the known value (GoptOptimizeInstr 1005a7a0, 10.50.1); a volatile access keeps its own load (Volatilize 10099400, MscConvertVolatileOps 100974a0: 12.4, 12.8).
            // The cell stays in memory as an object, its accesses volatile (volframe).  Option vlo: "0" off.  Probe runs/low/claude/leafold/vq.cpp q1 to q3
            volcells = []; var rmw = new Set<long>();
            // not next to setjmp: its frame object keeps the locals already (review 23, vj.cpp j4: a flagged cell there lost the object and forwarded values from before the setjmp)
            bool sjmp = rcpe.setjmps() is { Count: > 0 } SJ && ins.Any(y => y.mn == "call" && y.ops.Count == 1 && (y.ops[0].k == "i" ? SJ.Has(y.ops[0].val) : y.ops[0].target is long yt && SJ.Has(yt)));
            // a `__try` body begins a block of its own (rcfn: the mark's way to the handler); what its block in front held goes on into it (RC_SEH=0: off)
            var sehstarts = new Set<long>(fn.scopes.Select(q => fn.at.TryGet(q.begin, out long qb) ? qb : -1L));
            var carry = new Dictionary<(long, long), string>(); long carryend = -1;
            if (opts.Get("vlo") != "0" && !sjmp)
                foreach (var b in fn.blocks.OrderBy(q => q.start)) {
                    var held = b.start == carryend && sehstarts.Contains(b.start) ? carry : new Dictionary<(long, long), string>();
                    (carry, carryend) = (held, b.end);
                    foreach (var k in range(b.start, b.end)) {
                        var x = ins[k];
                        // plain `mov` loads into another register only: the same register, movsx/movzx/movss/movsd counted as well gave 11 further of 22 changed big functions (review 23's widening, withdrawn)
                        if (x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == "r" && x.ops[1].k == "m" && x.ops[1].index is null && soff(x.ops[1], k) is long lo) {
                            var key = (lo, x.ops[1].w); if (held.TryGetValue(key, out var hr) && hr != x.ops[0].reg) volcells.Add(lo);
                            foreach (var q in held.Where(q => q.Value == x.ops[0].reg).Select(q => q.Key).ToList()) held.Remove(q);
                            held[key] = x.ops[0].reg!; continue;
                        }
                        if (x.mn == "mov" && x.ops.Count == 2 && x.ops[0].k == "m" && x.ops[0].index is null && x.ops[1].k == "r" && soff(x.ops[0], k) is long so) {
                            foreach (var q in held.Keys.Where(q => q.Item1 < so + x.ops[0].w / 8 && so < q.Item1 + q.Item2 / 8).ToList()) held.Remove(q);
                            held[(so, x.ops[0].w)] = x.ops[1].reg!; continue;
                        }
                        // an update in place of a cell (Opeq 1004dde0, 12.2, only for a variable in memory; a local whose address is not taken is a register candidate, GrgIdentifyCandidates, 12.10 step 9)
                        if (x.mn is "inc" or "dec" or "add" or "sub" or "and" or "or" or "xor" or "neg" or "not" or "shl" or "sar" or "shr" && x.ops.Count >= 1 && x.ops[0].k == "m" && x.ops[0].index is null && soff(x.ops[0], k) is long uo && !x.@lock) rmw.Add(uo);
                        if (x.mn is "call" or "jmp" || x.@lock || x.rep || x.ops.Count > 0 && x.ops[0].k == "m" && x.mn is not ("cmp" or "test" or "bt")) { held.Clear(); continue; }
                        foreach (var r in written(x)) foreach (var q in held.Where(q => q.Value == r).Select(q => q.Key).ToList()) held.Remove(q);
                    }
                }
            // an update in place counts only for a cell whose address goes nowhere (no lea of it, no index, no call argument: those are objects kept in memory anyway)
            // only where no frame address is taken at all: a member of an object whose start escapes is updated in place as well (measured: 15 of 27 changed big functions further when any
            // cell not escaping itself counted)
            bool anyaddr = esc.Count > 0 || ins.Any(y => y.mn == "lea" && y.ops.Count == 2 && y.ops[1].k == "m" && y.ops[1].@base is "rsp" or "rbp");
            // off by default: the allocator's spill code updates spill slots in place as well (probes runs/low/claude/leafold/h2.cpp gp 4 -> 47, r1.cpp spill1 41 -> 57 rows); RC_VLORMW=1 on
            if (Environment.GetEnvironmentVariable("RC_VLORMW") == "1" && !anyaddr)
                foreach (var c in rmw) volcells.Add(c);
            if (Environment.GetEnvironmentVariable("RC_VLOHELD") == "0") volcells = volcells.Where(c => rmw.Has(c)).ToSet();
            foreach (var c in volcells) esc.Add(c);
            // a local wanted behind a setjmp counts as address-taken (GetFuncSetjmpInterf 101a59b0, 05.4.9 step 5): the setjmp writes it and every call it can reach reads it, so each
            // write before such a call is stored and each read behind the setjmp loads it.  A frame cell above the callees' home area that the function loads is such a local (with the
            // setjmp's frame argument dropped, RC_SJMP=1; option sjloc "0" off).  Spill slots look the same: not told apart.  Probe runs/low/claude/leafold/sj.cpp sj3
            if (sjmp && Environment.GetEnvironmentVariable("RC_SJMP") == "1" && opts.Get("sjloc") != "0")
                foreach (var k in range(ins.Count)) {
                    var x = ins[(int)k];
                    if (x.mn == "mov" && x.ops.Count == 2 && x.ops[1].k == "m" && x.ops[1].index is null && x.ops[1].@base == "rsp" && x.ops[1].disp >= 0x20 && blk.Has(k) && soff(x.ops[1], k) is long lo && lo < 0 && !pushed.Contains(lo)) esc.Add(lo);     // locals only, not the homes of parameters
                }
            VOLC.Value = volcells;
            // the body behind `__except` is entered from every call of the `__try` body, but later passes of the lifter see only the way in front of the body (the printed if/else): a local
            // stored in the body and loaded in the handler is read from memory there (an object of the frame), so no value from in front of the body is taken for it (RC_SEH;
            // runs/low/review23/vj.cpp t3, vv.cpp t1 returned the value from in front of the body)
            if (rcfn.Fn.SEHON && fn.sehbr.Count > 0) {
                var bys = fn.blocks.ToDict(q => q.idx, q => q);
                Set<long> reach(long from, long stop) { var S = new Set<long>(); var W = new Lst<long> { from }; while (W.Count > 0) { long i = W.Pop(); if (i == stop || S.Has(i) || !bys.Has(i)) continue; S.Add(i); foreach (long t in bys[i].succ) W.Add(t); } return S; }
                foreach (var (p, tb) in fn.sehbr.Items) {
                    if (!fn.sehsi.TryGet(p, out long si) || si >= fn.scopes.Count || !fn.at.TryGet(fn.scopes[(int)si].begin, out long qb) || !fn.at.TryGet(fn.scopes[(int)si].end, out long qe)) continue;
                    long bb = bys[p].succ.FirstOrDefault(t => t != tb, -1); if (bb < 0) continue;
                    var hand = reach(tb, -1) - reach(bb, tb);
                    var inbody = new Set<long>();
                    foreach (var k in range(qb, qe)) if (ins[(int)k] is { mn: "mov" or "inc" or "dec" or "add" or "sub" } x && x.ops.Count >= 1 && x.ops[0].k == "m" && x.ops[0].index is null && x.ops[0].@base == "rsp" && x.ops[0].disp >= 0x20 && soff(x.ops[0], k) is long so) inbody.Add(so);
                    foreach (long hi in hand) foreach (var k in range(bys[hi].start, bys[hi].end))
                        if (ins[(int)k] is { } x && x.ops.Count == 2 && x.ops[1].k == "m" && x.ops[1].index is null && x.mn != "lea" && soff(x.ops[1], k) is long lo && inbody.Contains(lo)) esc.Add(lo);
                }
            }
            var stacked = new Dict<long, Set<(long, long)?>>(@params.Where(q => q.Item1.IsTup && q.Item2 is null).Select(q => ((long)q.Item1[1], new Set<(long, long)?>())));
            foreach (var b in fn.blocks) {
                dirty = had[b.idx].Copy();
                foreach (var k in range(b.start, b.end)) {
                    var (x, fr) = (ins[k], this.fr[k]);
                    string mn = x.mn;
                    foreach (var (i, o) in enumerate(x.ops))
                        if (o.k == "m") {
                            var off = soff(o, k);
                            if (off is not null && stacked.Has(off.Value) && mn != "lea") {
                                (long, long)? t = i == 0 ? null : mn.Cut(-2) switch { "ss" => (5, 4), "sd" => (5, 8), _ => null };
                                stacked[off.Value].Add(t);
                            }
                            if (off is not null && mn != "lea") {
                                if (Py.on(o.index) || x.@lock || mn is "xadd" or "cmpxchg" or "xchg") esc.Add(off.Value);
                                else {
                                    acc.SetDefault(off.Value, () => []).Add(fdiv(o.w, 8));
                                    bool r = i > 0 || !mn.StartsWith("mov", "set");
                                    var w = wide.SetDefault(off.Value, () => ([], []));
                                    (r ? w.Item2 : w.Item1).Add(fdiv(o.w, 8));
                                    if (r) got.Add(off.Value);
                                }
                            } else if (off is not null && Py.on(o.index)) esc.Add(off.Value);
                            if (o.index is not null && fr.Has(o.index)) esc.Add(fr[o.index]);
                        } else if (o.k == "r" && fr.Has(o.reg!) && !(i == 0 && mn is "mov" or "lea" or "pop" or "movzx" or "movsxd")) {
                            if (mn is "add" or "sub" && x.ops[1].k == "i" || mn == "mov" && x.ops[0].k == "r") continue;
                            esc.Add(fr[o.reg!]);
                        }
                    if (mn is "call" or "jmp" && args.Has(k)) {
                        var pt = sigs.Get(k)?.pt ?? [];
                        foreach (var (n, (loc, _)) in enumerate(args[k]))
                            if (loc.IsStr && fr.Has((string)loc)) {
                                esc.Add(fr[(string)loc]);
                                if (n < pt.Count && pt[n] is not null) points.SetDefault(fr[(string)loc], () => []).Add(pt[n]!.Value);
                            }
                    }
                    if (mn is "push" or "mov" or "movaps" or "movups") {              // entry values of callee-saved registers
                        var r = x.ops[-1];
                        if (r.k == "r" && rcfn.SAVED.Contains(r.reg!) && !dirty.Has(r.reg!)) {
                            long? o = mn == "push" ? fn.rsp[k]!.Value - 8 : x.ops[0].k == "m" ? soff(x.ops[0], k) : null;
                            if (o is not null) {
                                saves.Add(o.Value);
                                if (!r.reg!.StartsWith("xmm")) kept.Add(r.reg!);
                                if (mn == "push") pushed.Add(o.Value);
                            }
                        }
                    }
                    if (b.idx == fn.blocks[0].idx && mn.StartsWith("mov") && x.ops[0].k == "m" && x.ops[1].k == "r") {
                        var o = soff(x.ops[0], k);
                        if (fn.rsp[k] == 0 && any(enumerate(@params), t => t.x.Item1 == x.ops[1].reg && !dirty.Has((string)t.x.Item1) && o == 8 + 8 * t.i))
                            // in front of the prologue; a store behind it belongs to a local that shares the cell
                            { homed.Add(o!.Value); hwid[o!.Value] = fdiv(x.ops[0].w, 8); }
                    }
                    dirty.Update(written(x));
                }
            }
            bycell(esc, hwid, kept, wide);
            deadcells(esc, acc, saves);
            walked(saves); walks = walks.Where(w => !saves.Any(q => w.lo <= q && q < w.hi) && !fn.wall.Any(q => w.lo <= q && q < w.hi) && (esc.Has(w.lo) || acc.Has(w.lo))).ToLst();
            foreach (var (lo, hi) in walks) { esc.Drop(esc.Where(q => lo < q && q < hi).ToLst()); esc.Add(lo); }
            foreach (var i in range(@params.Count)) {         // a parameter on the stack only float instructions read
                var (loc, t) = @params[i];
                if (loc.IsTup && t is null && stacked[(long)loc[1]].Count == 1 && !stacked[(long)loc[1]].Has(null)) @params[i] = (loc, next(stacked[(long)loc[1]]));
            }
            objs = new();                                     // frame offset -> size
            var E = sorted(esc);
            long low = min(list(pushed) + new Lst<long> { 0 });                       // the local area is a multiple of 16 bytes, padding above it
            low -= mod(low + 8, 16);
            foreach (var (n, e) in enumerate(E)) {
                if (e >= 8) {
                    // a home slot (8 bytes at rsp+8n+8) holds a local from its start (MdmInitParamShadowUsage 1008f910, 18.3; the smallest locals first): an address that escapes from the middle of a slot
                    // whose front part is read or written as well is a member of one object over the slot.  The whole object leaves the function with it (ProcessOprGoingGlobal 100d0ba0 marks the base,
                    // 05.7.12), so its other members are stored in front of a call and loaded behind it (probe runs/low/claude/leafold/ag.cpp ag5).  The start at the slot: not verified in the code
                    long b = e & ~7L;
                    if (b != e && opts.Get("slotobj") != "0" && acc.Any(a => b <= a && a < e) && !homed.Has(b) && !saves.Has(b)) { objs[b] = 8; continue; }
                    objs[e] = 8;
                    continue;
                }
                long top = min(E.Cut(n + 1, n + 2) + list((saves | fn.wall).Where(s => s > e)) + new Lst<long> { e < low ? low : 0 });
                objs[e] = top - e;
            }
            said = new();
            if (!opts.Has("types"))                           // what the callees' prototypes say about them
                foreach (var (e, P) in points.Items) {
                    if (!objs.Has(e)) continue;                     // an element of an array a loop runs over (walked)
                    var ((z, cls), w) = (max(P), objs[e]);
                    z = max(new Lst<long> { z } + list(acc.Where(a => e + z <= a && a < e + w && !got.Has(a)).Select(a => a + max(acc[a]) - e)));
                    if (z < w && (cls || w <= 8 || !any(acc, a => e + z <= a && a < e + w)))
                        objs[e] = said[e] = z;                // what is written behind it and never read is part of it
                }
            foreach (var e in objs)                           // only its address is used and a cell of the compiler follows, which
                if (!said.Has(e) && objs[e] <= 8 && !any(acc, a => e <= a && a < e + objs[e]) &&
                        (e >= 8 ? Py.on(fn.copies) : fn.wall.Has(e + objs[e])))
                    objs[e] = 1;                              // is no smaller: StackPack gives out the area by ascending size,
            //                                                   and the home cells of parameters too
            if (opts.Get("asc") != "0") {                     // the same without such a cell: ColorStackElements gives the home cells
                var known = objs.Where(a => a >= 8 && any(acc, x => a <= x && x < a + 8))                     // out in the order of size, so
                    .ToDict(a => a, a => max(acc.Where(x => a <= x && x < a + 8).Select(x => x + max(acc[x]) - a)));                          // an object below a small one
                foreach (var e in objs)                                                                       // is no larger than that
                    if (e >= 8 && !said.Has(e) && objs[e] == 8 && !any(acc, a => e <= a && a < e + 8) &&
                            any(known.Items, t => t.k > e && t.v < 8))
                        objs[e] = 1;
            }
            var size = opts.Get("objsize").As<Obj>() ?? new Obj();
            foreach (var (e, n) in size.Items)
                if (objs.Has(int64(e))) objs[int64(e)] = (long)n;
            foreach (var (lo, hi) in walks) if (objs.Has(lo)) objs[lo] = said[lo] = max(objs[lo], hi - lo);
            this.acc = acc;
            odds = new(walks.Select(w => (w.lo, w.hi - w.lo)));
            var odd = sorted(wide.Items.Where(q => !saves.Has(q.k) && (q.k < 0 || Py.on(q.v.Item1) && q.k < 0x28) && Py.on(q.v.Item2) &&
                (!Py.on(q.v.Item1) || q.v.Item1.Count > 1 || max(q.v.Item2) > min(q.v.Item1)) && inobj(q.k) is null).Select(q => q.k));
            while (Py.on(odd)) {                              // set in parts and read whole: a struct that is copied
                long o = odd.Pop(0), e = o;
                e += max(acc[o]);
                while (Py.on(odd) && odd[0] <= -fdiv(-e, 8) * 8) {
                    long a = odd[0];
                    e = max(e, a + max(acc[odd.Pop(0)]));
                }
                objs[o] = e - o;
                odds[o] = e - o;
            }
            var L = sorted(acc.Where(o => inobj(o) is null).Select(o => (o, max(acc[o]))));
            while (Py.on(L)) {                                // overlapping accesses: one object
                var (a, n) = L.Pop(0);
                long e = a + n;
                long m = 1;
                while (Py.on(L) && L[0].Item1 < e) {
                    var (a1, n1) = L.Pop(0);
                    e = max(e, a1 + n1);
                    m += 1;
                }
                if (m > 1) objs[a] = a < 0 ? e - a : 8;
            }
            slots = set(acc.Where(o => inobj(o) is null));
            this.saves = saves;
            (fits, under) = (0, 0); algn.Clear(); byv.Clear(); split.Clear();
            // exception states: the objects come from the cleanup code; a cut of the whole area is tried only as an open choice ("0" the cheapest one, not the default)
            if (fn.eh is not null && !Py.on(opts.Get("fit"))) { members(@params.Count); if (!piece(addr)) { var (fl, ar, C) = rcframe.cells(this); if (C.Count > 1) fits = cuts(fl, ar, C, false).Count; } }
            else if (opts.Get("fit") == "old" || !partition(Py.on(opts.Get("fit")) ? (string)opts["fit"] : "0")) members(@params.Count);
            // with exception states the objects come from the cleanup code; one that lies off the alignment of the size table (getsym 10123ee0 asks MdmSizeBasedAlignment 10197f60) was a nameless object
            // (`throw X(..)`, do_allotemp 10116630: the type's own alignment): the declaration says so
            if (fn.eh is not null && opts.Get("decal") != "0" && env("RC_EHAL") != "0")
                foreach (var (e, z) in objs.Items) {
                    long by = rcil2c.Printer.bysize(z), al = by; while (al > 1 && mod(e + 8, al) != 0) al /= 2;
                    if (e < 0 && al < by) algn[e] = al;
                }
            laid(acc);
            // a local gets the home cell of a parameter only when that one is read as a plain operand on every way
            // (MdmFlagUnsafeForStackPackParams 10072750), else the first cell behind the homes of all parameters: a local
            // further up shows parameters nobody reads
            // (or something small lay in front of it that lives in a register now)
            long np_ = @params.Count;
            var free = list((set(objs) | slots).Where(o => 8 + 8 * np_ <= o && o < 0x28 && !saves.Has(o) && !homed.Has(o)).Select(o => fdiv(o, 8) - 1));
            np = Py.on(free) && min(free) > np_ ? ["", str(min(free))] : [];
            if (Py.on(np) && opts.Get("npf") != "0" && !any(ins, x => x.@lock && x.mn != "inc" || x.mn == "xchg"))
                np.Reverse();                                 // nothing else in sight that could lie in front of it
        }
        /// <summary>the ways to cut the local area, cheapest first: the first 5, or up to 60 (StackPack::StackPacking 10091a70 backwards; the bytes of the compiled text tell which one it was)</summary>
        Lst<(double, Lst<(long, long, long, long, long)>)> cuts(long floor, long area, Lst<rcframe.Cell> C, bool many) {
            var most = this.most(C);
            var key = new Tup(va, floor, area, new Tup([.. C.Select(c => (Val)new Tup(c.off, c.w, c.n, c.at, c.esc, c.rd, c.wr, c.mix, c.hold))]),
                new Tup([.. sorted(said.Items.Where(q => q.k < 0).Select(q => (q.k - floor, q.v))).Select(q => (Val)new Tup(q.Item1, q.v))]), opts.StrOr("altab", "")!, opts.StrOr("almore", "")!, opts.StrOr("shared", "")!, opts.StrOr("mult8", "")!, many ? 60 : 5, string.Join(" ", opts.Items.Where(q => q.k.StartsWith("c@") && q.v.IsStr && (string)q.v != "").Select(q => q.k + q.v)));
            if (!FITS.Has(key)) FITS[key] = rcframe.fit(area, C, new Dict<long, long>(said.Items.Where(q => q.k < 0).Select(q => (q.k - floor, q.v))), best: many ? 60 : 5, table: opts.StrOr("altab", "") is { Length: > 0 } tb ? double.Parse(tb, System.Globalization.CultureInfo.InvariantCulture) : 4.0,
                more: opts.Get("almore") == "0" ? 0 : 4.0, most: opts.Get("shared") == "0" ? null : most, whole8: opts.Get("mult8") != "0", border: opts.Items.Any(q => q.k.StartsWith("c@")) ? dict(opts.Items.Where(q => q.k.StartsWith("c@") && q.v.IsStr && (string)q.v != "").Select(q => (int64(q.k[2..]) - floor, (string)q.v == "1"))) : null);
            return FITS[key];
        }
        /// <summary>how many ways there are to cut the local area, at most `top`; 0 where it was not cut that way</summary>
        public long layouts(long top) {
            if (fits < 5) return fits; var (floor, area, C) = rcframe.cells(this); if (opts.Get("nospill") == "0") foreach (var c in C) c.hold = false; return C.Count < 2 ? fits : min(top, max(fits, cuts(floor, area, C, true).Count));
        }
        /// <summary>every border between two cells of the local area as a choice of its own (option c@PLACE: "1" an object begins there, "0" none does), each with the other answer than the cheapest layout has; for frames with more layouts than can be listed.  Those first about which the first 60 layouts disagree</summary>
        public Lst<(string, string)> borders(long top) {
            if (fits == 0) return []; var (floor, area, C) = rcframe.cells(this); if (opts.Get("nospill") == "0") foreach (var c in C) c.hold = false; if (C.Count < 3) return []; var F = cuts(floor, area, C, true); if (F.Count < LISTED) return [];
            var has = F.Select(f => f.Item2.Select(o => C[o.Item1].off).ToHashSet()).ToList(); return C.Skip(1).Select(c => c.off).Select(o => (o, has[0].Contains(o))).OrderByDescending(q => has.Count(h => h.Contains(q.o) != q.Item2)).Take((int)top).Select(q => ("c@" + (floor + q.o), q.Item2 ? "0" : "1")).ToLst();
        }
        /// <summary>with fewer layouts than this the list has them all and the borders need no choice of their own</summary>
        const int LISTED = 25;
        /// <summary>the local area cut into objects StackPack lays out the way they lie in the game (rcframe): the order of the offsets
        /// is an order of sizes and reference counts, and no object leaves a hole behind it</summary>
        // rclow.py:1414
        public bool partition(string how) {
            var (floor, area, C) = rcframe.cells(this);
            if (opts.Get("nospill") == "0") foreach (var c in C) c.hold = false;
            // 16 bytes that go through memory although an xmm register a call leaves alone is free: a struct aligned to 16.  LoIsXmmMbMove 100464e0 answers "one xmm move" for 16 bytes only when both sides are known to
            // be aligned to 16, and with one such side the block copy still goes through xmm (CgiGcpuMemcpyBlkMovAlignedXMMUnrollWorthIt 10153860: the larger alignment of the two decides); at 8 it is cut into moves
            // of 8 bytes, which end up in registers.  Such an object was handed by value to an expanded function (MdmTransformArgs 100dfda0 makes a temporary of that alignment) or declared so: the same code
            if (opts.Get("x16") != "0")
                foreach (var c in C)
                    if (c.w == 16 && (c.esc ? opts.Get("x16") != "own" : c.hold && c.rd != 0) && c.mix == 0 && c.wr != 0 && mod(floor + c.off + 8, 16) == 0 && whole16(floor + c.off, c.esc)) {
                        byv.Add(floor + c.off);
                        c.hold = false;                       // it may stand alone; a member of a larger object it is when the partition says so
                    }
            void aside() {
                foreach (long e in byv) (objs[e], algn[e]) = (16, 16);
                slots = set(acc.Where(o => inobj(o) is null));
            }
            if (byv.Count > 0 && C.Count < 2) { aside(); return true; }
            if (C.Count < 2) return false;
            var most = this.most(C);
            var F = cuts(floor, area, C, int64(how) >= 5);
            if (!Py.on(F)) { if (opts.Items.Any(q => q.k.StartsWith("c@") && q.v.IsStr && (string)q.v != "")) throw new rcfn.Unsupported("no layout with this border"); return false; }
            fits = F.Count;
            foreach (var e in list(objs.Where(e => floor <= e && e < 0))) {
                objs.Del(e);
                said.Pop(e, 0);
            }
            long end = 0;
            var O = F[min(int64(how), F.Count - 1)].Item2; split.Clear();
            if (opts.Get("shared") != "0") foreach (int x in rcframe.apart(C, O, most)) split.Add(floor + O[x].Item3);
            foreach (var (i, n, s, z, a) in O) {
                long by = rcil2c.Printer.bysize(z); bool hole = a > by && -fdiv(-end, by) * by != s;
                end = s + z;
                if (n > 1 || C[i].esc || C[i].mix != 0 || z != C[i].w || s != C[i].off) {
                    objs[floor + s] = z;
                    // more than the size table gives is written only where the place proves it, a hole the smaller alignment would not leave: a struct handed over by value (MdmTransformArgs 100dfda0: at least
                    // 16), one of 16 bytes copied from object to object (LoIsXmmMbMove 100464e0 makes both 16), one declared so
                    if ((a < by || hole && opts.Get("decup") != "0") && opts.Get("decal") != "0") algn[floor + s] = a;
                    foreach (long e in byv.ToLst()) if (floor + s <= e && e < floor + s + z && (n > 1 || floor + s != e || z != 16)) byv.Remove(e);
                }
            }
            slots = set(acc.Where(o => inobj(o) is null));
            if (byv.Count > 0) aside();
            return true;
        }
        /// <summary>own structs of 16 bytes aligned to 16 that are only copied as a whole (option x16)</summary>
        public Set<long> byv = [];
        /// <summary>is the cell at the frame offset e only moved, 16 bytes at a time, from and to memory</summary>
        bool whole16(long e, bool esc = false) {
            for (int k = 0; k < ins.Count; k++) {
                var x = ins[k];
                foreach (var (i, o) in enumerate(x.ops)) {
                    if (o.k != "m" || soff(o, k) is not long at || at >= e + 16 || at + max(fdiv(o.w, 8), 1) <= e) continue;
                    if (x.mn == "lea" && at == e) continue;                     // its address is handed on
                    if (at != e || !x.mn.StartsWith("mova", "movu", "movdq") || x.ops[1 - i] is not { k: "r" } r || !r.reg!.StartsWith("xmm")) return false;
                    int step = i == 0 ? -1 : 1; bool ok = false;                 // the other half of the copy: the next instruction with this register
                    for (int j = k + step; 0 <= j && j < ins.Count && !ok; j += step) {
                        var y = ins[j];
                        if (y.mn is "call" or "ret" || !y.ops.Any(p => p.k == "r" && p.reg == r.reg)) { if (y.mn is "call" or "ret") break; continue; }
                        if (!y.mn.StartsWith("mova", "movu", "movdq") || y.ops[i == 0 ? 1 : 0].k != "m") return false;
                        // movaps on both sides is a vector value or a constant (RdrConstantVectorInitToIntrin 1004f200) in a variable: only a block copy reads with movups and stores with movaps
                        if (esc && !(x.mn is "movaps" && y.mn is "movups")) return false;
                        ok = true;
                    }
                    if (!ok) return false;
                }
            }
            return true;
        }
        /// <summary>a struct stays in memory when the address of one member is taken: the cells in front of an object may be
        /// members of it.  A cell of 8 bytes gets one of the four home cells while one is free (ColorStackElements), so a
        /// small object in the local area is the end of a larger one</summary>
        // rclow.py:1438
        public void members(long n) {
            var call = list(args.Where(k => ins[k].mn == "call" && fn.rsp.Get(k) is not null).Select(k => fn.rsp[k]!.Value + 0x20));
            long floor = max(call + list(args.Values.SelectMany(L => L).Where(q => q.Item1.IsTup && (long)q.Item1[1] < 0).Select(q => (long)q.Item1[1] + 8)) + jumpargs() + new Lst<long> { -fn.frame });
            under = 0; string how = (string)opts.Get("under", "");
            var S = set(slots.Where(o => floor <= o && o < 0 && !saves.Has(o)));
            long home = count(set(objs) | slots, o => 8 <= o && o < 0x28 && !homed.Has(o) && !saves.Has(o));
            foreach (var e in sorted(objs)) {
                if (e >= 0) continue;
                long[] to = [e, e];                           // cells side by side; with gaps
                foreach (long g in new long[] { 0, 1 })
                    while (true) {
                        var c = maxOr(S.Where(o => o < to[g] && (g != 0 || to[g] <= o + 8)).Select(o => (long?)o), null);
                        if (c is null || any(objs, x => c < x && x < to[g])) break;
                        to[g] = c.Value;
                    }
                under = max(under, to[1] != to[0] ? 2 : to[0] != e ? 1 : 0);
                var (at, sure) = (to[how == "2" ? 1 : 0], false);
                if (1 <= at - floor && at - floor < 65 && e + objs[e] - at <= 8 && home < 4 - n &&
                        !any(set(acc) | set(objs), x => floor <= x && x < at)) {
                    (at, sure) = (floor, opts.Get("small") != "0");
                    under = max(under, 1);
                }
                if (at != e && (Py.on(how) || sure)) {
                    objs[at] = objs.Pop(e) + e - at;
                    said.Pop(e, 0);
                    slots.Drop(slots.Where(o => at <= o && o < e));
                    S.Drop(S.Where(o => at <= o && o < e));
                }
            }
        }
        // rclow.py:1469
        public long? inobj(long off) {
            foreach (var (e, n) in objs.Items)
                if (e <= off && off < e + n) return e;
            look?.Invoke(this, off);
            return null;
        }
        /// <summary>called for every offset that lies in no object (script outside)</summary>
        public static Action<Lift, long>? look;
        /// <summary>the object an address belongs to: the end of an array (a loop's bound) is no place of its own when a saved register or
        /// the return address lies there</summary>
        // rclow.py:1472
        public long? atobj(long off) {
            if (off >= BEHIND / 2) return inobj(walks[(int)((off + BEHIND / 2) / BEHIND - 1)].lo);
            var e = inobj(off);
            if (e is null && off <= 0 && (off == 0 || saves.Has(off) || fn.wall.Has(off)))
                e = next(objs.Items.Where(q => q.k < off && off == q.k + q.v).Select(q => (long?)q.k), null);
            return e;
        }
        // rclow.py:1481
        public rclow.N rd(Val loc, long n, long cls = 0) => new("r", null, (cls, n), loc);
        // rclow.py:1484
        public rclow.N mem(rcfn.Op o, Ty T, long k) {
            if (Py.on(o.seg)) {
                if (Py.on(o.@base) || Py.on(o.index) || o.disp != 0x58) throw new rcfn.Unsupported("segment access");
                return new N("tlsarr", null, (0, 8));
            }
            if (o.@base == "rip") {
                if (o.target == tls()["ix"]) return new N("tlsidx", null, (0, 4));
                return new N("m", [null, null], T, new Mem(0, 0, o.target, null));
            }
            var ix = Py.on(o.index) ? rd(o.index, 8) : null;
            var off = soff(o, k);
            if (off is not null) {
                if (ix is null && slots.Has(off.Value)) return new N("r", null, T, new Tup("s", off));
                return new N("m", [null, ix], T, new Mem(LOG[o.scale], 0, null, off));
            }
            long d = o.disp + bias.Get((k, o.@base!), 0) + (Py.on(o.index) ? o.scale * bias.Get((k, o.index!), 0) : 0);
            return new N("m", [Py.on(o.@base) ? rd(o.@base, 8) : null, ix], T, new Mem(LOG[o.scale], d, null, null));
        }
        // rclow.py:1502
        public rclow.N val(rcfn.Op o, long k, Ty? T = null) {
            long n = T is not null ? T.Value.n : fdiv(o.w, 8);
            if (o.k == "i") return C(o.val, n);
            if (o.k == "r") {
                if (o.hi) return new N("cv", [rclow.B(SHR, rd(o.reg, 4), C(8, 4), 4, 2)], (2, 1));
                return rd(o.reg, n, T is not null ? T.Value.c : 0);
            }
            return mem(o, T ?? (0, n), k);
        }
        // rclow.py:1512
        public rclow.St wr(Val loc, long n, rclow.N e, long k) {
            var s = new St("def", default, e, k);
            s.d = Val.Of(new Def(loc, n, s));
            S.Add(s);
            return s;
        }
        // rclow.py:1518
        public rclow.N addrof(rcfn.Op o, long k) {
            var m = mem(o, (0, 8), k);
            if (m.op != "m") throw new rcfn.Unsupported("address of a slot");
            return address(new N("ea", m.a, (0, 8), m.x));
        }
        // rclow.py:1524
        public rclow.St? put(rcfn.Op o, long n, rclow.N e, long k, Ty? T = null) {
            if (o.k == "r") {
                if (o.hi) throw new rcfn.Unsupported("write of a high byte register");
                return wr(o.reg, n, e, k);
            }
            var m = mem(o, T ?? (0, n), k);
            if (m.op == "r") return wr(m.x, n, e, k);
            S.Add(new St("store", Val.Of(m), e, k));
            return null;
        }
        /// <summary>`adc d, s` behind a compare: d + s + the carry, the unsigned `<` of the compare as 0 or 1.  MscAddWithCarry 101a2330 (ch13 13.9) makes it of `(a < b) + x + y` (a compare of unsigned values into 1 / 0, or `>=` into 0 / 1,
        /// whose result an addition reads); `adc d, 0` when no second addition was there.  Probe runs/low/claude/leafold/k1.cpp (ac1, ac2, ac3).  Flags of the adc itself read later: not read</summary>
        void carried(rcfn.Ins x, long k) {
            if (x.ops.Count != 2) throw new rcfn.Unsupported("adc"); var d = x.ops[0]; long n = fdiv(d.w, 8); if (readers(k).Count > 0) throw new rcfn.Unsupported("flags of adc");
            var c = cv((2, n), new N("bool", [cond("b")], (2, 1))); var a = val(d, k); var s = val(x.ops[1], k, (0, n));
            var e = s.op == "c" && s.x == 0 ? B(ADD, a, c, n) : B(ADD, B(ADD, c, a, n), s, n); put(d, n, e, k);
        }
        // rclow.py:1538
        public string? cc(rcfn.Ins x) {
            string mn = x.mn;
            if (mn is "sbb" or "adc") return "b";
            foreach (var p in new[] { "cmov", "set", "j" })
                if (mn.StartsWith(p) && rcfn.CC.Has(mn.Cut(p.Length))) return rcfn.CC[mn.Cut(p.Length)];
            return null;
        }
        /// <summary>conditions that read the flags instruction k leaves</summary>
        // rclow.py:1547
        public Set<string> readers(long k) {
            Set<string> @out = []; Lst<(long, long)> todo = [(blk[k], k + 1)]; Set<long> seen = [];
            while (Py.on(todo)) {
                var (bi, j) = todo.Pop();
                var b = B0[bi];
                bool set_ = false;
                while (j < b.end) {
                    var c = cc(ins[j]);
                    if (Py.on(c)) @out.Add(c);
                    if (SETS.Has(ins[j].mn)) {
                        set_ = true;
                        break;
                    }
                    j += 1;
                }
                if (!set_)
                    foreach (var s in b.succ)
                        if (!seen.Has(s)) {
                            seen.Add(s);
                            todo.Add((s, B0[s].start));
                        }
            }
            return @out;
        }
        // rclow.py:1567
        public void flags(string kind, Lst<rclow.N> a, Ty T, long k) => wr("fl", 1, new N("fl", a, T, kind), k);
        // rclow.py:1570
        public rclow.N cond(string cc) => new("cc", [rd("fl", 1)], (9, 0), cc);
        /// <summary>number of instructions at the head of a block that read flags set by different instructions on the ways to it</summary>
        // rclow.py:1573
        public long fromtwo(rcfn.Block b) {
            long n = 0;
            if (b.pred.Count > 1)
                foreach (var k in range(b.start, b.end)) {
                    if (Py.on(cc(ins[k]))) n = k + 1 - b.start;
                    if (SETS.Has(ins[k].mn)) break;
                }
            Set<long> R = [], seen = []; var todo = n != 0 ? list(b.pred) : [];
            while (Py.on(todo)) {
                long i = todo.Pop();
                if (!seen.Has(i)) {
                    seen.Add(i);
                    var q = B0[i];
                    var k = next(range(q.end - 1, q.start - 1, -1).Where(k => SETS.Has(ins[k].mn)).Select(k => (long?)k), null);
                    if (k is null) todo.Extend(q.pred);
                    else R.Add(k.Value);
                }
            }
            return R.Count > 1 ? n : 0;
        }
        /// <summary>equal ends of several ways that became one piece of code (FgTryCommonTailMerge): what stands behind the
        /// comparisons goes back to each of them</summary>
        // rclow.py:1594
        public void spread(Dict<long, Lst<long>> lead) {
            foreach (var (i, K) in lead.Items) {
                var (b, b0) = (B[i], B0[i]);
                bool whole = K.Count == b0.end - b0.start;
                foreach (var p in list(b.pred)) {
                    var P = B[p];
                    if (P.succ.Count > 1) {                   // the way gets a block of its own
                        var Q = new Blk(nid);
                        nid += 1;
                        (Q.succ, Q.pred, Q.term, Q.next) = ([i], [p], "jmp", i);
                        B[Q.id] = Q;
                        order.Insert(order.Index(p) + 1, Q.id);
                        P.succ = list(P.succ.Select(x => x == i ? Q.id : x));
                        var s = P.S[-1];
                        if (s.kind == "br" && s.x == i) s.x = Q.id;
                        else if (s.kind == "sw") s.x = new Tup(Val.Of(new Lst<Val>(s.x[0].As<Lst<Val>>()!.Select(x => x == i ? Q.id : x))), s.x[1] == i ? Q.id : s.x[1]);
                        if (P.next == i) P.next = Q.id;
                        b.pred = list(b.pred.Select(x => x == p ? Q.id : x));
                        P = Q;
                    }
                    S = P.S;
                    foreach (var k in K) step(ins[k], k, b0);
                    if (whole) {
                        (P.succ, P.term, P.next) = (list(b.succ), b.term, b.next);
                        foreach (var s in set(b.succ)) B[s].pred.Add(P.id);
                    }
                }
                if (whole) {
                    foreach (var s in set(b.succ)) B[s].pred = list(B[s].pred.Where(x => x != i));
                    B.Del(i);
                    order.Remove(i);
                }
            }
        }
        /// <summary>`ucomiss; jp X; jne X` and `ucomiss; jp F; je Y; F:` are one test for equality (an unordered pair is unequal): the block takes over
        /// the second jump, the first one is left out</summary>
        // rclow.py:1631
        public void unordered() {
            var by = fn.blocks.ToDict(b => b.idx, b => b);
            foreach (var b in list(fn.blocks)) {
                if (b.end == b.start || b.term != "jcc" || b.succ.Count != 2 || ins[b.end - 1].mn != "jp") continue;
                var q = by.Get(b.succ[1]);
                if (q is null || q.end - q.start != 1 || q.pred != new Lst<long> { b.idx } || q.start != b.end || q.succ.Count != 2 ||
                        !(ins[q.start].mn == "jne" && b.succ[0] == q.succ[0] || ins[q.start].mn == "je" && b.succ[0] == q.succ[1])) continue;
                fn.sw_ins.Add(b.end - 1);
                (b.end, b.succ) = (q.end, list(q.succ));
                foreach (var t in set(q.succ)) by[t].pred = once(by[t].pred.Select(i => i == q.idx ? b.idx : i));
                fn.blocks.Remove(q);
            }
        }
        /// <summary>`jne L; lea r,[h+d]` where the jump makes h known: MscClean 1013fa90 (20.30 of the reading notes, steps 11 and 12) knows behind a jump on "not equal" that `cmp h,c` leaves c in h, and that `test h,h`, `add`, `sub`,
        /// `inc`, `dec`, `and`, `or`, `xor` leave 0, and writes `mov r,K` as `lea r,[h + (K - known value)]` when the difference fits in a signed byte.  A label empties what it knows.  The source has the constant K:
        /// the last case of a small switch (a chain of differences) would otherwise read a value of the chain</summary>
        // probe: runs/low/claude/pr/B_sw2.cpp t1, t2 (cmp), t5 (dec); t3, t4: no register is known, `mov`
        void nearby() {
            if (opts.Get("near") == "0") return;
            bool own = false;
            foreach (var (P, Q) in fn.blocks.Zip(fn.blocks.Skip(1)).ToList()) {
                if (P.end - P.start < 2 || Q.start != P.end || Q.pred.Count != 1 || Q.pred[0] != P.idx || ins[P.end - 1].mn != "jne") continue;
                var x = ins[P.end - 2];
                if (x.ops.Count == 0 || x.ops[0] is not { k: "r" } h || h.w is not (32 or 64) || x.rep) continue;
                long c;
                if (x.mn == "cmp" && x.ops[1].k == "i") c = x.ops[1].val;
                else if (x.mn == "test" && x.ops[1].k == "r" && x.ops[1].reg == h.reg || x.mn is "add" or "inc" or "dec" or "and" or "or" or "sub" or "xor") c = 0;
                else continue;
                for (long k = Q.start; k < Q.end; k++) {
                    var y = ins[k];
                    if (y.mn == "lea" && y.ops[0].w is 32 or 64 && y.ops[1] is { } m && m.@base == h.reg && !Py.on(m.index) && m.disp is >= -128 and < 128 && m.disp != 0) {
                        if (!own) { ins = list(ins); own = true; }           // a list of our own: the function itself stays whole
                        long v = c + m.disp;
                        ins[k] = new rcfn.Ins { idx = k, addr = y.addr, size = y.size, mn = "mov", ops = [y.ops[0], new rcfn.Op("i") { val = v, w = y.ops[0].w }], raw = y.raw, text = $"mov {y.text.Split(' ', ',')[1]}, {v}" };
                        nears += 1;
                    }
                    if (written(y).Contains(h.reg!)) break;
                }
            }
        }
        /// <summary>how many constants were read back out of `lea r,[known register + d]` (`nearby`)</summary>
        public long nears;
        /// <summary>the calls of memcpy whose way through the loop of 16-byte moves is cut off (blockcopies): instruction numbers</summary>
        readonly Set<long> mcpy = [];
        /// <summary>the instructions of the ways taken out (blockcopies)</summary>
        readonly Set<long> cutoff = [];
        /// <summary>`or rX,rY; and eX,0xf; jne C; loop of eight aligned 16-byte moves; the rest of the size in moves of 16, 8, 4, 2, 1; jmp E; C: call memcpy; E:` is ONE copy with a constant size above 0x80
        /// (memcpy, or a struct assignment): CgiMemcpy 10152e80 asks CgiBestBlockIntrinExpansionMethod 101533f0; its method 6 (size class 1 to 4, when optimizing for speed) is CgiXmmLoopForBlockIntrin
        /// 10154110: both addresses are tested at run time, the loop moves 0x80 bytes a turn, other addresses go to the library.  The way through the loop is taken out, the call stays and is written as
        /// the intrinsic (cleared); without that the test looks like a masked variable of the source (hold)</summary>
        void blockcopies() {
            copies16 = mcpy.Count;
            if (opts.Get("mcpy") == "0") return;
            var by = fn.blocks.ToDict(b => b.idx, b => b);
            foreach (var b in list(fn.blocks)) {
                if (!by.Has(b.idx) || b.term != "jcc" || b.succ.Count != 2 || b.end - b.start < 3 || ins[b.end - 1].mn != "jne" || b.succ[0] == b.succ[1]) continue;
                long a = -1, o = -1;
                for (long j = b.end - 2; j >= b.start && a < 0; j--) if (SETS.Contains(ins[j].mn)) a = j;
                if (a < 0 || ins[a] is not { mn: "and" } m || m.ops[0] is not { k: "r" } r || m.ops[1].k != "i" || m.ops[1].val != 15) continue;
                for (long j = a - 1; j >= b.start && o < 0; j--) if (written(ins[j]).Contains(r.reg!)) o = j;
                if (o < 0 || ins[o] is not { mn: "or" } q || q.ops[0].w != 64 || q.ops[1] is not { k: "r", w: 64 }) continue;
                if (by.Get(b.succ[0]) is not { } C || by.Get(b.succ[1]) is not { } F || !turn(F, by)) continue;
                long call = next(range(C.start, C.end).Where(j => ins[j].mn == "call" || j == C.end - 1 && C.term == "tail"), -1);
                if (call < 0) continue;
                fn.sw_ins.Add(b.end - 1);
                var old = reach(b.idx, by);
                (b.succ, b.term) = ([C.idx], "jmp");
                var now = reach(fn.blocks[0].idx, by);
                foreach (var x in list(fn.blocks)) if (old.Has(x.idx) && !now.Has(x.idx)) { fn.blocks.Remove(x); by.Del(x.idx); cutoff.Update(range(x.start, x.end)); }
                foreach (var x in fn.blocks) x.pred = list(x.pred.Where(i => by.Has(i) && by[i].succ.Contains(x.idx)));
                mcpy.Add(call);
                copies16 += 1;
            }
            if (cutoff.Count == 0) return;
            ins = list(ins);                                  // a list of our own: the function itself stays whole
            foreach (var k in cutoff) ins[k] = new rcfn.Ins { idx = k, addr = ins[k].addr, size = ins[k].size, mn = "nop", ops = [], raw = ins[k].raw, text = "nop" };
        }
        /// <summary>the blocks that can be reached from i</summary>
        static Set<long> reach(long i, Dict<long, rcfn.Block> by) {
            Set<long> seen = [i]; Lst<long> todo = [i];
            while (todo.Count > 0) foreach (var j in by[todo.Pop()].succ) if (by.Has(j) && !seen.Has(j)) { seen.Add(j); todo.Add(j); }
            return seen;
        }
        /// <summary>does F lead into the loop of CgiXmmLoopForBlockIntrin: nothing but moves of 16 bytes (eight loads and eight stores; none where the copy is never read and the stores went as dead), both
        /// addresses go on by 0x80, `dec; jne`</summary>
        bool turn(rcfn.Block F, Dict<long, rcfn.Block> by) {
            var L = F.succ.Contains(F.idx) ? F : F.succ.Count == 1 ? by.Get(F.succ[0]) : null;
            if (L is null || !L.succ.Contains(L.idx)) return false;
            long on = 0, dec = 0;
            for (long j = L.end - 1; j >= L.start; j--) {
                var x = ins[j];
                if (x.mn is "jne" or "nop" || x.mn == "movaps") continue;
                if (x.mn == "dec") dec += 1;
                else if (x.mn == "lea" && x.ops[1].disp is 0x80 && x.ops[1].index is null && x.ops[1].@base == x.ops[0].reg || x.mn == "add" && x.ops[1].val is 0x80 || x.mn == "sub" && x.ops[1].val is -0x80) on += 1;

                else return false;
            }
            return on == 2 && dec == 1;
        }
        // rclow.py:1648
        public void build() {
            (B, order) = (new(), []);
            var lead = new Dict<long, Lst<long>>();
            (bias, deps, arms, fork, armb) = (new(), 0, 0, null, []);
            nid = max(fn.blocks.Select(b => b.idx)) + 1;
            var end = new Dict<long, long>();
            var guards = set(fn.switches.Values.Where(f => f.guard is not null).Select(f => f.guard!.Value));
            var marks = fn.eh is not null ? states() : new();
            bool rceh_flag = env("RCOBJ_result") != "0";      // FUN_e801: the object returned by value is complete (rcobj)
            var cross = crossed(); crossings = [];
            var sunk = this.sunk(cross);
            var front = new Dict<long, Lst<long>>();
            foreach (var (K, a, t) in sunk.Values) (front[a], front[t]) = (K, K);
            sinks = sum(sunk.Values, q => q.Item1.Count);
            var early = infront(); fronts = early.Count;
            var cells = this.cells();
            var pads = this.pads();
            foreach (var b in fn.blocks) {
                var q = new Blk(b.idx);
                (q.succ, q.pred, q.term) = (list(b.succ), list(b.pred), b.term);
                B[b.idx] = q;
                order.Add(b.idx);
                S = q.S;
                long n = fromtwo(b);
                if (n != 0) lead[b.idx] = list(range(b.start, b.start + n));
                var K = list(range(b.start + n, b.end).Where(k => !fn.sw_ins.Has(k) &&
                    !fn.chkstk.Has(k) && !guards.Has(k)));
                var heads = front.Get(b.idx, []);                                     // what both arms had at their head
                // an expanded function: the address of its object comes first, then the start values of its variables.  FgTryHeadMerge 100b4540 takes them out in any order the dependences allow, so the bytes do not show it;
                // NColPrioritizeCandidates 10184d70 does: an argument register is reserved for 15 instructions behind its copy, the start value stands behind that
                if (heads.Count > 0 && heads.All(ownstart.Has) && opts.Get("sink2") != "front") {
                    long m = 0; var W = heads.SelectMany(k => written(ins[k])).ToSet();
                    while (m < K.Count && ins[K[m]] is { mn: "lea" } x && x.ops[1].@base is { } bs && bs != "rip" && !W.Has(bs) && !heads.Any(k => touches(ins[k], x.ops[0].reg!)) && !W.Has(x.ops[0].reg!) &&
                        !folded.Contains(K[m]) && !marks.Has(K[m]) && fn.eh?.pin?.Has(K[m]) != true && fn.eh?.flag?.Has(K[m]) != true) m++;
                    foreach (var k in K.Cut(null, m)) step(ins[k], k, b);
                    K = K.Cut(m, null);
                }
                foreach (var k in heads) step(ins[k], k, b);
                if (b.idx == fn.blocks[0].idx) foreach (var k in early) { blk[k] = b.idx; step(ins[k], k, b); }
                else if (early.Count > 0) K = list(K.Where(k => !early.Contains(k)));
                if (sunk.Has(b.idx)) K = list(K.Where(k => !sunk[b.idx].Item1.Contains(k)));
                (long, bool)? over = cross.Opt(b.idx);
                if (over is not null && K.Contains(over.Value.Item1) && K[-1] == b.end - 1) K.Remove(over.Value.Item1);
                else over = null;
                // `__try { } __finally { }` (RC_SEH=0: off): marks FUN_ed01 (body), FUN_ed02 (copy of the __finally body), FUN_ed03 (behind it); rcread.sehfin writes the construct
                if ((b.start == b.end ? fn.emark.Get(b.idx) : fn.sehmark.Get(b.start)) is { } sms) foreach (long sm in sms) S.Add(new St("eff", default, new N("call", null, (0, 8), new Call(0xed00 + sm, -1, [], 0)), b.start));
                // the body behind `__except` gets the exception's code in eax from the dispatcher: a read of it before any write there is `_exception_code()` (GetExceptionCode; review 24, sa4)
                if (rcfn.Fn.SEHON && fn.sehbr.Values.Contains(b.idx) && axfirst(b)) wr("rax", 4, new N("in", [], (2, 4), "_exception_code"), b.start);
                foreach (var k in fn.eh is null ? moved(K) : K) {
                    if (folded.Contains(k)) continue;
                    if (marks.Has(k)) S.Add(new St("eff", default, new N("call", null, (0, 8), new Call(0xe001 + marks[k], -1, [], 0)), k));
                    if (cells.TryGet(k, out long cp)) S.Add(new St("eff", default, new N("call", [rd(ins[k].ops[1].reg!, 8)], (0, 8), new Call(0xeb00 + cp, -1, [(1, 8)], 0)), k));      // FUN_eb0i(v): parameter i := v (rcread.celled)
                    if (fn.eh?.pin is not null && fn.eh.pin.Has(k)) {                 // FUN_eaXX(p): the address of an object for the cleanup code
                        var (m, reg) = fn.eh.pin[k];
                        S.Add(new St("eff", default, new N("call", [rd(reg, 8)], (0, 8), new Call(0xea00 + m, -1, [(1, 8)], 0)), k));
                    }
                    if (fn.eh?.flag is not null && fn.eh.flag.Has(k) && rceh_flag)
                        S.Add(new St("eff", default, new N("call", null, (0, 8), new Call(0xe801, -1, [], 0)), k));
                    if (ins[k].mn.StartsWith("cmov") && ins[k].mn != "cmovo" && !(ins[k].mn == "cmovb" && cookie(k, true))) {
                        arms += 1;
                        if (opts.Get("cond") != "sel" && !oftwo(k) && !nested(k) && !share(k) && !asked(k) && !bytearm(k)) {
                            q = arm(q, k);
                            S = q.S;
                            continue;
                        }
                    }
                    if (over is not null && k == b.end - 1) {
                        uncross(q, k, over.Value.Item1, over.Value.Item2, b);
                        continue;
                    }
                    step(ins[k], k, b);
                }
                if (pads.Has(b.idx) && over is null) S.Add(new St("eff", default, new N("call", null, (0, 8), new Call(0xec00, -1, [], 0)), b.end - 1));
                // `__try` (RC_SEH=0: off): the way to the body behind `__except`, taken on the marker FUN_ed1N() (N: the scope's number) (the text step makes it __try / __except)
                if (fn.sehbr.TryGet(b.idx, out long sehh)) S.Add(new St("br", default, new N("cmp", [new N("call", null, (1, 4), new Call(0xed10 + fn.sehsi[b.idx], -1, [], 0)), C(0, 4)], (1, 4), 2), b.end - 1, sehh));      // FUN_ec00(): a loop that never runs (rcread.deadloop)
                end[b.idx] = q.id;
                if (over is not null) { }
                else if (b.term is "fall" or "jcc" && Py.on(b.succ)) q.next = b.succ[-1];
                else if (b.term == "jmp") q.next = b.succ[0];
            }
            foreach (var (i, m, J, F, first) in crossings) {
                B[J].pred = list(B[J].pred.Select(p => p == i ? m : p));
                order.Insert(order.Index(F) + (first ? 0 : 1), m);
                if (!first) B[F].term = "jmp";
            }
            if (arms != 0)                                    // a block cut at its conditional moves ends as its last part
                foreach (var i in set(end)) {
                    var b = B[i];
                    b.pred = list(b.pred.Select(p => end.Get(p, p)));
                }
            spread(lead);
        }
        /// <summary>registers that the operands read: those of O that are registers themselves, base and index of the memory operands of M</summary>
        static Set<string> reads(Lst<rcfn.Op> O, Lst<rcfn.Op> M) =>
            set(O.Where(o => o.k == "r").Select(o => o.reg!)) | set(M.Where(o => o.k == "m").SelectMany(o => new[] { o.@base, o.index }).Where(v => Py.on(v)).Select(v => v!));

        /// <summary>{block: (index of the assignment in front of the jump, it is the first arm)}: FgCrossJumpRemove 100b58e0 turns
        /// `jcc L1; r = X; jmp L2; L1: r = Y; L2:` into `r = X; jncc L2; r = Y; L2:`.  The first arm goes in front of the
        /// branch when it neither reads memory nor writes the flags; else the second one does under the same conditions, when
        /// only one of the two touches memory.  Neither may write what the other reads; floats and vectors are left alone</summary>
        // rclow.py:1717
        public Dict<long, (long, bool)> crossed() {
            var (how, @out) = ((string)opts.Get("cross", ""), new Dict<long, (long, bool)>());
            crossbacks = 0;
            if (how == "0") return @out;
            foreach (var b in fn.blocks) {
                if (b.term != "jcc" || b.succ.Count != 2 || b.succ[0] == b.succ[-1]) continue;
                var (j, J, q) = (b.end - 1, b.succ[0], B0.Get(b.succ[-1]));
                if (q is null || q.succ != new Lst<long> { J } || q.end - q.start != 1 || ins[j].mn is "jp" or "jnp" || b.idx == J || b.idx == q.idx) continue;
                var y = ins[q.start];
                if (!Py.on(y.ops) || y.ops[0].k != "r" || y.ops.Count < 2 || y.@lock || y.rep || written(y) != new Lst<string> { y.ops[0].reg! }) continue;
                var (r, w) = (y.ops[0].reg!, y.ops[0].w);
                if (r.StartsWith("xmm") || r == "rsp" || touches(y, r)) continue;
                var h = next(range(j - 1, b.start - 1, -1).Where(k => written(ins[k]).Contains(r)).Select(k => (long?)k), null);
                var f = next(range(j - 1, b.start - 1, -1).Where(k => SETS.Has(ins[k].mn)).Select(k => (long?)k), null);
                if (h is null || f is null) continue;
                var x = ins[h.Value];
                if (!(x.mn is "mov" or "lea" or "movzx" or "movsx" or "movsxd" or "movabs") || x.ops[0].k != "r" || x.ops[0].w != w && !zeroed(h.Value, q.start)) continue;
                var R = reads(x.ops.Cut(1), x.ops.Cut(1));
                var Z = ins.Cut(h + 1, j);
                if (any(Z, z => touches(z, r) || Py.on(R & set(written(z))) || z.mn == "call")) continue;
                bool mem = x.ops[1].k == "m" && x.mn != "lea";
                if (mem && any(Z, z => Py.on(z.ops) && z.ops[0].k == "m" && !(z.mn is "cmp" or "test"))) continue;
                bool first = !mem;
                if (mem && (!SETS.Has(y.mn) || any(y.ops, o => o.k == "m") && y.mn != "lea" || q.pred != new Lst<long> { b.idx })) continue;
                if (h < f) {                                  // `r = X; if (C) r = Y;` leaves X here too, and never behind it
                    if (how == "back") continue;
                    crossbacks += 1;
                }
                if (fn.eh is not null && h != j - 1) continue;                        // never scheduled: it stands right in front of the jump
                @out[b.idx] = (h.Value, first);
            }
            return @out;
        }
        /// <summary>crossw: the two arms have 8 and 4 bytes, the one of 4 puts a constant into the register (`mov r32,C`, or a move from a register that
        /// holds one).  FgCrossJumpRemove 100b58e0 asks for the same target leaf (Tuple::AreSameFinalLeaf 100b55e0: same register, compatible type); the
        /// 4-byte form of an 8-byte constant is only how the instruction is written.  `xor r,r` is never a side: it reads the register
        /// it sets (probe cw4: a2 against a9; none in 8,000 functions).  A value widened from 4 bytes on one side: both sources give the same bytes (cw3).
        /// `p ? p + 16 : 0`, the cast to a second base class, is of this kind; as `v = p + 16; if (!p) v = 0;` it would be a conditional move (MscQuestionCanBuild 1004e420 takes one
        /// assignment over the target itself, QuesNoJumpsNeeded 10045050 l.27-31 turns an arm that is computed away)</summary>
        bool zeroed(long h, long y) {
            bool konst(long k) {
                var x = ins[k];
                return x.ops[1].k == "i" && x.mn == "mov" && x.ops[1].val >= 0 || x.ops[1].k == "r" && x.mn == "mov" && setto(x.ops[1].reg!, blk[k], k - 1);
            }
            return opts.Get("crossw") != "0" && (ins[h].ops[0].w == 64 && ins[y].ops[0].w == 32 && konst(y) || ins[h].ops[0].w == 32 && ins[y].ops[0].w == 64 && konst(h));
        }
        /// <summary>{block: ([instruction ..], arm, arm)}: FgTryHeadMerge 100b4540 moves what both arms of a branch begin with (equal
        /// instructions, FgMdInstrsMatch 100b53a0, in any order the dependences allow) in front of the compare, or between compare
        /// and jump when they interfere with the compare (FgTupInterferesWithCCSetter 1016c070) and leave the flags alone.  The
        /// target has one way in and nothing falls into it (FgOnePathToLabel).  Here: values the block computes and does not use,
        /// that nothing behind them in the block touches, and that both arms need.  By default only the certain case (it stands behind
        /// the compare and overwrites what that reads); in front of the compare `v = E; if (C)` gives the same code: 3,000 functions,
        /// 87 texts change, exact with the value left in front 17, moved into the arms 13 (axis 1)</summary>
        // rclow.py:1768
        public Dict<long, (Lst<long>, long, long)> sunk(Dict<long, (long, bool)> cross) {
            var (how, @out) = ((string)opts.Get("sink", ""), new Dict<long, (Lst<long>, long, long)>()); ownstart = [];
            if (how == "0" || fn.eh is not null && how != "1") return @out;
            foreach (var b in fn.blocks) {
                if (b.term != "jcc" || b.succ.Count != 2 || b.succ[0] == b.succ[-1] || cross.Has(b.idx)) continue;
                var (A, T) = (B0.Get(b.succ[-1]), B0.Get(b.succ[0]));
                if (A is null || T is null || A.pred != new Lst<long> { b.idx } || T.pred != new Lst<long> { b.idx }) continue;
                long j = b.end - 1; Lst<long> take = []; Lst<rcfn.Ins> Z = [ins[b.end - 1]]; bool store = false;
                var f = next(range(j - 1, b.start - 1, -1).Where(k => SETS.Has(ins[k].mn) || ins[k].mn is "cmp" or "test" or "bt" ||
                    ins[k].mn.Contains("comis")).Select(k => (long?)k), null);
                if (f is null) continue;
                foreach (var k in range(j - 1, b.start - 1, -1)) {
                    var x = ins[k];
                    if (x.mn == "call" || x.@lock || x.rep) break;
                    var W = written(x);
                    var r = W.Count == 1 ? W[0] : null;
                    bool copy = x.mn is "mov" or "movaps" && x.ops.Count == 2 && x.ops[1].k == "r";              // the allocator's own, or an argument: written out anyway
                    bool two = k != f && r is not null && x.ops.Count == 2 && x.ops[0].k == "r" && x.ops[0].w >= 32 && opts.Get("sink2") != "0" &&
                        (x.mn == "xor" && x.ops[1].k == "r" && x.ops[1].reg == r || ones(x) || x.mn == "mov" && (x.ops[1].k == "i" || copy && setto(x.ops[1].reg!, b.idx, k - 1))) && twolives(A.idx, T.idx, r);
                    bool ok = k != f && (!copy || two) && r is not null && !(r is "rsp" or "rbp") && HEADS.Has(x.mn) && x.ops[0].k == "r" && x.ops[0].w >= 32;
                    if (ok) {
                        var R = reads(x.ops.Cut(1), x.ops);
                        if (touches(x, r!) && !ones(x)) R.Add(r!);
                        bool load = any(x.ops.Cut(1), o => o.k == "m") && x.mn != "lea";
                        ok = !(load && store) && !R.Has("rsp") &&
                            !any(Z, z => touches(z, r!) || written(z).Contains(r!) || Py.on(R & set(written(z)))) &&
                            needs(A.idx, r!) && needs(T.idx, r!);
                    }
                    if (ok) {                                 // certain: it overwrites what the compare in front of it reads
                        bool sure = k > f && touches(ins[f.Value], r!);
                        ok = sure || how == "1" || two;
                    }
                    if (ok) { take.Add(k); if (two) ownstart.Add(k); }
                    else {
                        Z.Add(x);
                        store = store || Py.on(x.ops) && x.ops[0].k == "m" && !(x.mn is "cmp" or "test" or "bt" or "push") && !x.mn.Contains("comis");
                    }
                }
                if (Py.on(take)) @out[b.idx] = (list(reversed(take)), A.idx, T.idx);
            }
            return @out;
        }
        /// <summary>`or r,-1`: the constant -1, nothing is read</summary>
        static bool ones(rcfn.Ins x) => x.mn == "or" && x.ops[1].k == "i" && x.ops[1].val is -1 or 0xffffffff;
        /// <summary>two variables, one start value: the constant in register r goes into both arms, is changed again in each (`r = r op ..`: a counter), and the two lives never meet.  One variable set once
        /// above gives the same instructions, but two loops with a start value of their own are what a source holds; the register allocator sees two short lives instead of one over the branch (option sink2)</summary>
        public bool twolives(long i, long t, string r) {
            (Set<long>, bool) life(long n) {
                Set<long> seen = [], all = []; bool again = false; Lst<long> W = [n];
                while (W.Count > 0) {
                    long q = W[-1L]; W.RemoveAt(W.Count - 1); if (!B0.Has(q) || !seen.Add(q)) continue;
                    bool ends = false; var b = B0[q];
                    foreach (var k in range(b.start, b.end)) {
                        var x = ins[k]; bool t = touches(x, r) && !ones(x), w = written(x).Contains(r);
                        if (t) { all.Add(q); if (w && x.ops.Count > 0 && x.ops[0].k == "r" && x.ops[0].reg == r) again = true; }
                        else if (w || x.mn is "call" or "ret") { ends = true; break; }
                    }
                    if (!ends) W.AddRange(b.succ);
                    else if (!all.Has(q)) all.Add(-1 - q);
                }
                return (all, again);
            }
            var ((a, x1), (c, x2)) = (life(i), life(t));
            return x1 && x2 && !a.Any(q => q >= 0 && c.Has(q));
        }
        /// <summary>the value in register r is read behind the beginning of block i before it is written; a call reads its argument registers</summary>
        // rclow.py:1818
        public bool needs(long i, string r, Set<long>? seen = null) {
            seen = seen is null ? [] : seen;
            if (seen.Has(i)) return false;
            seen.Add(i);
            var b = B0[i];
            foreach (var k in range(b.start, b.end)) {
                var x = ins[k];
                if (touches(x, r)) return true;
                if (x.mn == "call" || x.mn == "jmp" && !Py.on(b.succ)) return r is "rcx" or "rdx" or "r8" or "r9" or "xmm0" or "xmm1" or "xmm2" or "xmm3";
                if (written(x).Contains(r)) return false;
                if (x.mn == "ret") return r is "rax" or "xmm0" && ret is not null;
            }
            return any(b.succ, n => B0.Has(n) && needs(n, r, seen));
        }
        /// <summary>instruction x reads register r (or a part of it)</summary>
        // rclow.py:1837
        public bool touches(rcfn.Ins x, string r) {
            foreach (var (i, o) in enumerate(x.ops)) {
                if (o.k == "m" && (r == o.@base || r == o.index)) return true;
                if (o.k == "r" && o.reg == r && (i != 0 || !(x.mn is "mov" or "lea" or "movzx" or "movsx" or "movsxd" or "movabs" or "pop")) &&
                        !(x.mn == "xor" && x.ops[1].k == "r" && x.ops[0].reg == x.ops[1].reg)) return true;
            }
            return x.mn is "mul" or "div" or "idiv" or "cdq" or "cqo" or "cdqe" or "cwde" && r is "rax" or "rdx" || x.rep && r is "rax" or "rcx" or "rsi" or "rdi";
        }
        /// <summary>What stood in front of the function's first test (instructions of the block behind it).  MdmEarlyExits 10252c60: a test of incoming registers nobody has written, or of constants,
        /// that leads straight to the epilogue goes to the very top; the prologue and all that stood between it and the test (at most 8 tuples with the test, no call, no store through a pointer or into a
        /// global) follow behind its jump.  The order of the bytes says nothing then, the saves do: MscShrinkWrap 10085330 saves a callee-saved register at the first block that names it, so a register
        /// the prologue itself saves (pushed, or put into its home cell in front of the stack allocation) was given its value in front of the test.  A parameter that lives in such a register is no
        /// statement of the source.  With the value go the instructions it needs and those that must stay in front of them</summary>
        Lst<long> infront() {
            string how = (string)opts.Get("front", ""); frontq = false;
            if (how == "0" || fn.eh is not null || fn.blocks.Count < 3) return [];
            var b = fn.blocks[0];
            if (b.term != "jcc" || b.end - b.start != 2 || b.succ.Count != 2 || !(ins[b.start].mn is "cmp" or "test" || ins[b.start].mn.Contains("comis"))) return [];
            if (B0.Get(b.succ[0]) is not { } X || B0.Get(b.succ[-1]) is not { } F || ins[X.start].mn != "ret" || F.pred.Count != 1) return [];
            var lead = range(F.start, F.end).Where(k => ins[k].mn == "push" || ins[k].mn == "sub" && ins[k].ops[0].reg == "rsp").ToLst();
            if (lead.Count == 0) return [];
            var regs = new Lst<string>(); var made = new Set<string>(); Set<long> own = new(lead);
            for (long k = F.start; k <= lead[-1]; k++) {
                var x = ins[k]; var r = x.ops[-1];
                if (r.k == "r" && rcfn.SAVED.Contains(r.reg!) && !made.Has(r.reg!) && (x.mn == "push" || x.mn == "mov" && x.ops[0].k == "m" && x.ops[0].@base == "rsp")) { regs.Add(r.reg!); own.Add(k); }
                foreach (var w in written(x)) made.Add(w);
            }
            var K = new Set<long>();
            foreach (string r in regs) {
                if (range(F.start, F.end).Where(k => !own.Has(k) && (written(ins[k]).Contains(r) || touches(ins[k], r))).Select(k => (long?)k).FirstOrDefault() is not long k0 || !written(ins[k0]).Contains(r)) continue;
                Lst<long> chain = [k0];                              // `mov ebx,edx; shl rbx,5; add rbx,[rcx+8]`: one value
                for (long k = k0 + 1; k < F.end; k++) {
                    if (written(ins[k]).Contains(r) && touches(ins[k], r)) chain.Add(k);
                    else if (written(ins[k]).Contains(r) || touches(ins[k], r)) break;
                }
                var x0 = ins[k0];
                // a parameter that lives in the register, whatever is done with it behind the test; not when a 4-byte move is read with 8 bytes: that is the extension of a value
                if (x0.mn is "mov" or "movaps" && x0.ops[1].k == "r" && !range(F.start, k0).Any(k => written(ins[k]).Contains(x0.ops[1].reg!)) &&
                    (chain.Count == 1 || how != "1" && (x0.ops[0].w == 64 || ins[chain[1]].ops.All(o => o.k != "r" || o.reg != r || o.w <= 32)))) { frontq |= chain.Count > 1; continue; }
                var P = new Set<long>(chain);
                for (bool more = true; more;) {
                    more = false;
                    for (long s = F.start; s < P.Max(); s++) {
                        if (P.Has(s) || own.Has(s)) continue;
                        if (!P.Any(k => k > s && (written(ins[s]).Any(w => touches(ins[k], w) || written(ins[k]).Contains(w)) || written(ins[k]).Any(w => touches(ins[s], w))))) continue;
                        P.Add(s); more = true;
                    }
                }
                if (P.Count + K.Count > 7 || P.Any(k => !HEADS.Has(ins[k].mn) || ins[k].ops[0].k != "r" || written(ins[k]).Any(w => w == "rsp" || touches(ins[b.start], w)))) continue;
                bool load = P.Any(k => ins[k].mn != "lea" && ins[k].ops.Cut(1).Any(o => o.k == "m"));
                if (load && range(F.start, P.Max()).Any(k => !P.Has(k) && (ins[k].mn == "call" || Py.on(ins[k].ops) && ins[k].ops[0].k == "m" && ins[k].ops[0].@base != "rsp" && !(ins[k].mn is "cmp" or "test" or "push")))) continue;
                if (P.Any(flagged1)) continue;
                K.Update(P);
            }
            return sorted(K);
            // does something behind read the flags the instruction leaves?
            bool flagged1(long k) {
                if (!SETS.Has(ins[k].mn)) return false;
                for (long m = k + 1; m < F.end; m++) {
                    if (ins[m].mn is "adc" or "sbb" || ins[m].mn.StartsWith("cmov", "set") || ins[m].mn[0] == 'j' && ins[m].mn != "jmp") return true;
                    if (SETS.Has(ins[m].mn) || ins[m].mn == "call") return false;
                }
                return false;
            }
        }
        /// <summary>the jump j at the end of block q over one assignment, the other assignment h in front of it: if / else again</summary>
        // rclow.py:1847
        public void uncross(rclow.Blk q, long j, long h, bool first, rcfn.Block b) {
            var (c, J, F) = (cc(ins[j])!, b.succ[0], b.succ[-1]);
            var M = new Blk(nid);
            nid += 1;
            q.S.Add(new St("br", default, cond(first ? NCC[c] : c), j, first ? F : M.id));
            if (first) (q.succ, q.term, q.next) = ([F, M.id], "jcc", M.id);
            else (q.succ, q.term, q.next) = ([M.id, F], "jcc", F);
            (M.succ, M.pred, M.term, M.next) = ([J], [q.id], first ? "jmp" : "fall", J);
            B[M.id] = M;
            S = M.S;
            step(ins[h], h, b);
            crossings.Add((b.idx, M.id, J, F, first));
        }
        /// <summary>{instruction: exception state that begins in front of it}, from the compiler's table of places; written as a call
        /// of the pseudo function FUN_e001 + state (rceh turns these marks into objects)</summary>
        // rclow.py:1860
        public Dict<long, long> states() {
            var T = sorted(fn.eh!.ip.Where(x => va <= x.va && x.va < va + fn.size));

            long at(long k) {
                long s = -1;
                foreach (var (a, v) in T) {
                    if (a > ins[k].addr) break;
                    s = v;
                }
                return s;
            }
            var @out = new Dict<long, long>();
            foreach (var b in fn.blocks) {
                var K = list(range(b.start, b.end).Where(k => !fn.sw_ins.Has(k)));
                if (!Py.on(K)) continue;
                long now = at(K[0]);
                Set<long> P = Py.on(b.pred) ? set(b.pred.Select(p => at(B0[p].end - 1))) : [-1];
                if (P != new Set<long> { now }) @out[K[0]] = now;
                foreach (var k in K.Cut(1))
                    if (at(k) != now) now = @out[k] = at(k);
            }
            return @out;
        }
        /// <summary>`xor r,r; cmp ..; cmovcc r,s; test r,r; jcc`: with an `if` around the assignment the way that keeps the constant would
        /// have been led past the test (GoptConstantFoldCompareBlk 101119f0), so the source had `cc ? s : 0`.  The constant may stand in an
        /// earlier block and be any number, the test any compare with a number: its outcome is known all the same (csel1 = only the
        /// first form, the zero in the same block and the test right behind).  The routine walks into the block of the test and gives up at the first
        /// tuple that is neither the load of the tested variable (0x512) nor the compare: with a statement between the `if` and the test both sources
        /// give the same bytes (probe: `if (c) r = s; G = 7; if (r)`), so the question is always a possible form</summary>
        // rclow.py:1886
        public bool nested(long k) {
            var x = ins[k];
            var (r, b) = (x.ops[0].reg!, B0[blk[k]]);
            if (opts.Get("csel") == "0" || k + 2 >= b.end) return false;
            var (y, z) = (ins[k + 1], ins[k + 2]);
            if (opts.Get("csel") == "1") {
                if (y.mn != "test" || any(y.ops, o => o.k != "r" || o.reg != r) || !(z.mn is "je" or "jne")) return false;
                foreach (var j in range(k - 1, b.start - 1, -1)) {
                    y = ins[j];
                    if (y.mn == "call") return false;
                    if (Py.on(y.ops) && y.ops[0].k == "r" && y.ops[0].reg == r && !(y.mn is "cmp" or "test"))
                        return y.mn == "xor" && y.ops[1].k == "r" && y.ops[1].reg == r;
                }
                return false;
            }
            (y, z) = (ins[b.end - 2], ins[b.end - 1]);
            if (z.mn[0] != 'j' || z.mn == "jmp" || !(y.mn is "test" or "cmp") || y.ops[0].k != "r" || y.ops[0].reg != r || y.ops[0].hi ||
                    !(y.mn == "cmp" ? y.ops[1].k == "i" : y.ops[1].k == "r" && y.ops[1].reg == r && z.mn is "je" or "jne") ||
                    any(range(k + 1, b.end - 2), j => written(ins[j]).Contains(r))) return false;
            return setto(r, blk[k], k - 1);
        }
        /// <summary>cmov2 (see `byted`): the target holds a constant below 256 put there in 4 bytes, the source is a `movzx` of a byte: the constant
        /// is an ARM of a 1-byte question.  A variable set to it in front of an `if` would have it in a byte register and come in by `movzx`</summary>
        public bool bytearm(long k) {
            var o = ins[k].ops;
            if (opts.Get("cmov2") == "0" || o[0].w != 32 || o[1].k != "r" || !setto(o[0].reg!, blk[k], k - 1)) return false;
            for (long j = k - 1; j >= B0[blk[k]].start; j--)
                if (written(ins[j]).Contains(o[1].reg!)) return ins[j].mn == "movzx" && ins[j].ops[1].w == 8;
            return false;
        }
        /// <summary>qknow: the outcome of the test that a cmov reads is known on a way into its block (the operand is one constant there, or the way comes
        /// from a compare of the same operands).  GoptConstantFoldCompareBlk 101119f0 leads such a way past the test when the test is the first
        /// thing of the block (only the load 0x512 of the tested variable may stand in front) and its reader is a branch; it leaves a compare alone
        /// whose reader is a question (kind 0x10).  The way still leads to the test: the source had `cc ? s : d`, or `r = d;` stood directly in
        /// front of the `if` (that copy also ends the search; same bytes in the probe).  An `if` whose `r = d` stands elsewhere is not possible</summary>
        public bool asked(long k) {
            var b = B0[blk[k]];
            if (opts.Get("qknow") == "0" || b.pred.Count < 2 || any(b.pred, p => B0[p].start >= b.start)) return false;
            long j = k - 1;
            while (j >= b.start && !SETS.Has(ins[j].mn)) j--;
            if (j < b.start || ins[j].ops.Count < 2 || !(ins[j].mn is "test" or "cmp")) return false;
            var (x, c) = (ins[j], cc(ins[k])!);
            long n = 0;
            foreach (long i in range(b.start, j)) {
                var y = ins[i];
                if (y.mn == "nop" || y.mn == "mov" && y.ops[0].k == "r" && y.ops[1].k == "m" && y.ops[1].@base == "rsp" && !rcfn.VOLATILE.Contains(y.ops[0].reg!)) continue;        // a saved register
                if (y.mn != "mov" || y.ops[0].k != "r" || y.ops[1].k == "m" || n++ > 0) return false;
            }
            bool single = x.ops[0].k == "r" && (x.mn == "test" ? x.ops[1].k == "r" && x.ops[1].reg == x.ops[0].reg : x.ops[1].k == "i");
            string word(rcfn.Ins q) => q.mn + " " + q.text.SplitBy(" ", 1)[^1];
            foreach (long p in b.pred) {
                var P = B0[p];
                if (single && setto(x.ops[0].reg!, p, P.end - 1)) return true;
                var z = P.term == "jcc" && P.succ[0] != P.succ[-1] ? ins[P.end - 1] : null;
                if (z is null || cc(z) is not { } d) continue;
                long i = P.end - 2;
                while (i >= P.start && !SETS.Has(ins[i].mn)) i--;
                if (i < P.start || !(ins[i].mn is "test" or "cmp") || ins[i].ops.Count < 2) continue;
                var R = new Set<string>(ins[i].ops.SelectMany(o => new[] { o.reg, o.@base, o.index }).Where(r => r is not null).Select(r => r!));
                if (any(range(i + 1, P.end - 1), q => written(ins[q]).Any(R.Has))) continue;
                if (word(ins[i]) == word(x) && x.ops[0].k == "r" && x.ops[1].k != "m" && (c == d || c == NCC[d])) return true;
                bool eq = d == "e" && P.succ[0] == b.idx || d == "ne" && P.succ[-1] == b.idx;                     // behind `v == C` v is C
                if (eq && single && ins[i].ops[0].k == "r" && ins[i].ops[0].reg == x.ops[0].reg && ins[i].ops[0].w == x.ops[0].w &&
                        (ins[i].mn == "cmp" ? ins[i].ops[1].k == "i" : ins[i].ops[1].k == "r" && ins[i].ops[1].reg == x.ops[0].reg)) return true;
            }
            return false;
        }
        /// <summary>is the value of register r behind instruction j0 of block i0 a constant that ONE instruction put there (a register that holds the
        /// constant counts: GrgRewriteImmedAsReg 10188c00)?</summary>
        bool setto(string r, long i0, long j0, long deep = 0) {
            long at = -1;
            Set<long> seen = [];
            Lst<(long b, long k)> todo = [(i0, j0)];
            while (todo.Count > 0) {
                var (i, j) = todo.Pop();
                var b = B0[i];
                while (j >= b.start && !written(ins[j]).Contains(r)) j--;
                if (j >= b.start) {
                    if (at >= 0 && at != j) return false;
                    at = j;
                    continue;
                }
                if (b.pred.Count == 0) return false;
                foreach (long p in b.pred)
                    if (!seen.Has(p)) {
                        seen.Add(p);
                        todo.Add((p, B0[p].end - 1));
                    }
            }
            if (at < 0) return false;
            var x = ins[at];
            if (x.ops.Count > 1 && x.mn == "mov" && x.ops[1].k == "r" && x.ops[0].w >= 32) return deep < 3 && setto(x.ops[1].reg!, blk[at], at - 1, deep + 1);
            return x.ops.Count > 1 && (x.mn == "xor" && x.ops[1].k == "r" && x.ops[1].reg == r || x.mn == "mov" && x.ops[1].k == "i");
        }
        /// <summary>the address constant an instruction in front of k in its block put into the register, None for anything else</summary>
        N? addrof(string r, long k) {
            for (long j = k - 1; j >= B0[blk[k]].start; j--) {
                var x = ins[j];
                if (!written(x).Contains(r)) continue;
                if (x.mn != "lea" || x.ops[0].w != 64) return null;
                var a = x.ops[1];
                if (a.@base == "rip") return iscode(a.target!.Value) ? null : new N("ga", null, (1, 8), a.target!.Value);
                return soff(a, j) is long off && !Py.on(a.index) ? new N("sa", null, (1, 8), off) : null;
            }
            return null;
        }
        /// <summary>qaddr: `cmovcc d, s` with address constants (of globals or frame objects) in both registers.  QuesTryCMovPattern 100468b0 puts the value of
        /// the false arm into the target and moves the true arm over it; when the true arm is the address of a symbol (leaf kind 3) it takes the
        /// arms the other way round and inverts the condition.  So the address that stands in the target is the true arm: `!cc ? base : other`.
        /// That is the case for the question that MscBuildQuestion 1004e330 makes of `d = other; if (!cc) d = base;` and of an if / else: it comes behind
        /// AddrModes 10062620.  A `?:` of the source (question) is in the list before: AddrModes gives the first address of a global in every row that is no
        /// plain move and no argument a register of its own, so only the address of a frame object is still a leaf of kind 3 at the lowering, and with a
        /// global in the target the arms stand as they were written: `cc ? other : base`.  A function's address is no leaf of kind 3 (probe: never swapped)</summary>
        (N @base, N other)? swapped(long k, bool question = false) {
            var o = ins[k].ops;
            if (opts.Get("qaddr") == "0" || o[0].w != 64 || o[1].k != "r" || o[0].reg == o[1].reg) return null;
            return addrof(o[0].reg!, k) is { } a && addrof(o[1].reg!, k) is { } b && (!question || a.op == "sa") ? (a, b) : null;
        }
        /// <summary>cmovcc d, s was `if (cc) d = s;`: the block q ends here -> the block behind the assignment.
        /// SsaSearchCmovs / Lower turn a branch around plain assignments into conditional moves.</summary>
        // rclow.py:1904
        public rclow.Blk arm(rclow.Blk q, long k) {
            var x = ins[k];
            var c = cc(x)!;
            var o = x.ops;
            long n = fdiv(o[0].w, 8);
            var last = fork; Blk M;
            if (last is not null && ReferenceEquals(last.Value.Item1, q) && !Py.on(q.S)) {
                (_, var h, M, var E, var cc_) = last.Value;
                if (c == cc_) {
                    S = M.S;
                    wr(o[0].reg, n, val(o[1], k), k);
                    return q;
                }
                if (c == NCC[cc_]) {
                    if (E is null) {
                        E = new Blk(nid);
                        nid += 1;
                        (E.succ, E.pred, E.term, E.next) = ([q.id], [h.id], "fall", q.id);
                        B[E.id] = E;
                        order.Insert(order.Index(q.id), E.id);
                        h.S[-1].x = E.id;
                        h.succ[0] = E.id;
                        armb.Add(E.id);
                        M.term = "jmp";
                        q.pred = [M.id, E.id];
                        fork = (q, h, M, E, cc_);
                    }
                    S = E.S;
                    wr(o[0].reg, n, val(o[1], k), k);
                    return q;
                }
            }
            var s = val(o[1], k);
            if (swapped(k) is { } w) {                        // `d = s; if (!cc) d = base;`
                wr(o[0].reg, n, w.other, k);
                (c, s) = (NCC[c], w.@base);
            }
            if (o[1].k == "m" && s.op == "m") {               // the load stands in front of the branch
                wr(new Tup("t", k), n, s, k);
                s = rd(new Tup("t", k), n);
            }
            (M, var J) = (new Blk(nid), new Blk(nid + 1));
            nid += 2;
            (J.succ, J.term, J.next) = (q.succ, q.term, q.next);
            q.S.Add(new St("br", default, cond(NCC[c]), k, J.id));
            (q.succ, q.term, q.next) = ([J.id, M.id], "jcc", M.id);
            (M.succ, M.pred, M.term, M.next) = ([J.id], [q.id], "fall", J.id);
            J.pred = [q.id, M.id];
            foreach (var b in new[] { M, J }) {
                B[b.id] = b;
                order.Add(b.id);
            }
            S = M.S;
            wr(o[0].reg, n, s, k);
            fork = (J, q, M, null, c);
            armb.Add(M.id);
            return J;
        }
        /// <summary>(register, constant) when instruction k adds a constant to a pointer and nothing reads its flags</summary>
        // rclow.py:1952
        public (string, long)? update(long k) {
            var x = ins[k];
            var o = x.ops;
            if (x.@lock || !Py.on(o) || o[0].k != "r" || o[0].w != 64 || o[0].reg == "rsp" || fr[k].Has(o[0].reg!)) return null;
            string r = o[0].reg!;
            if (x.mn == "lea") return o[1].@base == r && !Py.on(o[1].index) && o[1].disp != 0 ? (r, o[1].disp) : null;
            long c = x.mn is "add" or "sub" && o[1].k == "i" ? o[1].val : x.mn is "inc" or "dec" ? 1 : 0;
            if (c == 0 || Py.on(readers(k))) return null;
            return (r, x.mn is "sub" or "dec" ? -c : c);
        }
        /// <summary>(displacement, what one step of r moves) of the memory accesses of instruction k with r as base or as index (SchmdBreakDep 100e5fa0, case 1: scale * constant for the index);
        /// None when k must stay on its side</summary>
        // rclow.py:1966
        public Lst<(long d, long f)>? based(long k, string r) {
            var x = ins[k];
            if (x.rep || x.@lock || x.mn is "call" or "ret" || x.mn[0] == 'j' || written(x).Contains(r) ||
                    x.mn is "mul" or "div" or "idiv" or "imul" or "cdq" or "cqo" or "cdqe" or "cwde" && r is "rax" or "rdx") return null;
            Lst<(long, long)> @out = [];
            foreach (var o in x.ops) {
                if (o.k == "r" && o.reg == r || o.k == "m" && (o.index == r && (o.@base == r || !Py.on(o.@base) || opts.Get("dep") == "b") || x.mn == "lea" && (o.@base == r || o.index == r))) return null;
                if (o.k == "m" && o.@base == r) @out.Add((o.disp + bias.Get((k, r), 0), 1));
                if (o.k == "m" && o.index == r) @out.Add((o.disp + o.scale * bias.Get((k, r), 0), o.scale));
            }
            return @out;
        }
        /// <summary>instructions of a block in the order before the scheduler took memory accesses across a change of their
        /// base register: the displacement was corrected by the constant (SchmdDepIsBreakable, SchmdBreakDep), so an
        /// access that lies outside the element on this side and inside it on the other side comes from there</summary>
        // rclow.py:1980
        public Lst<long> moved(Lst<long> K) {
            if (opts.Get("dep") == "0") return K;
            Set<long> seen = [];
            long p = 0;
            while (p < K.Count) {
                var u = seen.Has(K[p]) ? null : update(K[p]);
                if (u is null) {
                    p += 1;
                    continue;
                }
                var (r, c) = u.Value;
                seen.Add(K[p]);

                bool ok((long d, long f) q) => 0 <= q.d && q.d < abs(c) * q.f;
                bool went = false;
                foreach (long way in new long[] { -1, 1 }) {
                    long? at = null; long j = p + way;
                    while (0 <= j && j < K.Count) {
                        var D = based(K[j], r);
                        if (D is null || any(D, ok)) break;
                        if (Py.on(D) && all(D, d => ok((d.d + way * c * d.f, d.f)))) at = j;
                        j += way;
                    }
                    if (at is not null) {
                        foreach (var i in range(min(at.Value, p + way), max(at.Value, p + way) + 1))
                            if (Py.on(based(K[i], r))) bias[(K[i], r)] = bias.Get((K[i], r), 0) + way * c;
                        K.Insert(at.Value, K.Pop(p));
                        deps += 1;
                        went = true;
                        break;
                    }
                }
                if (!went) p += 1;
            }
            return K;
        }
        /// <summary>the handler of a mnemonic (getattr(self, "i_" + mn), names that share one included); false: there is none</summary>
        bool hand(string mn, rcfn.Ins x, long k) {
            switch (mn) {
                case "nop": case "ud2": i_nop(x, k); break; case "int3": i_int3(x, k); break;
                case "mov": case "movabs": i_mov(x, k); break;
                case "movzx": i_movzx(x, k); break;
                case "movsx": case "movsxd": i_movsx(x, k); break;
                case "cdqe": i_cdqe(x, k); break;
                case "cwde": i_cwde(x, k); break;
                case "cdq": i_cdq(x, k); break;
                case "cqo": i_cqo(x, k); break;
                case "lea": i_lea(x, k); break;
                case "add": i_add(x, k); break;
                case "sub": i_sub(x, k); break;
                case "and": i_and(x, k); break;
                case "or": i_or(x, k); break;
                case "xor": i_xor(x, k); break;
                case "inc": i_inc(x, k); break;
                case "dec": i_dec(x, k); break;
                case "shl": case "sal": i_shl(x, k); break;
                case "shr": i_shr(x, k); break;
                case "sar": i_sar(x, k); break;
                case "neg": i_neg(x, k); break;
                case "not": i_not(x, k); break;
                case "imul": i_imul(x, k); break;
                case "rdtsc": i_rdtsc(x, k); break;
                case "rol": case "ror": i_rol(x, k); break;
                case "bswap": i_bswap(x, k); break;
                case "maxss": case "minss": i_maxss(x, k); break;
                case "movmskps": case "movmskpd": i_movmskps(x, k); break;
                case "mul": i_mul(x, k); break;
                case "idiv": i_idiv(x, k); break;
                case "div": i_div(x, k); break;
                case "cmp": i_cmp(x, k); break;
                case "test": i_test(x, k); break;
                case "bt": i_bt(x, k); break;
                case "bts": i_bts(x, k); break;
                case "btr": i_btr(x, k); break;
                case "btc": i_btc(x, k); break;
                case "sbb": i_sbb(x, k); break;
                case "push": i_push(x, k); break;
                case "pop": i_pop(x, k); break;
                case "xchg": i_xchg(x, k); break;
                case "mfence": i_mfence(x, k); break;
                case "pause": i_pause(x, k); break;
                case "prefetchnta": i_prefetchnta(x, k); break;
                case "prefetcht0": i_prefetcht0(x, k); break;
                case "prefetcht1": i_prefetcht1(x, k); break;
                case "prefetcht2": i_prefetcht2(x, k); break;
                case "popcnt": i_popcnt(x, k); break;
                case "prefetchw": i_prefetchw(x, k); break;
                case "jmp": i_jmp(x, k); break;
                case "call": i_call(x, k); break;
                case "ret": i_ret(x, k); break;
                case "movss": i_movss(x, k); break;
                case "movsd": i_movsd(x, k); break;
                case "movaps": case "movups": case "movapd": case "movupd": case "movdqa": case "movdqu": i_movaps(x, k); break;
                case "xorps": case "xorpd": case "pxor": i_xorps(x, k); break;
                case "andps": case "andpd": i_andps(x, k); break;
                case "sqrtps": i_sqrtps(x, k); break;
                case "sqrtss": i_sqrtss(x, k); break;
                case "sqrtsd": i_sqrtsd(x, k); break;
                case "cvtsi2ss": i_cvtsi2ss(x, k); break;
                case "cvtsi2sd": i_cvtsi2sd(x, k); break;
                case "cvttss2si": i_cvttss2si(x, k); break;
                case "cvttsd2si": i_cvttsd2si(x, k); break;
                case "cvtss2sd": case "cvtps2pd": i_cvtss2sd(x, k); break;
                case "cvtsd2ss": case "cvtpd2ps": i_cvtsd2ss(x, k); break;
                case "movd": case "movq": i_movd(x, k); break;
                case "cvtdq2ps": i_cvtdq2ps(x, k); break;
                case "cvtdq2pd": i_cvtdq2pd(x, k); break;
                case "unpcklps": case "unpcklpd": i_unpcklps(x, k); break;
                default: return false;
            }
            return true;
        }

        // rclow.py:2018
        public rclow.St? step(rcfn.Ins x, long k, rcfn.Block b) {
            var (mn, o) = (x.mn, x.ops);
            if (x.@lock || mn is "xadd" or "cmpxchg" || mn == "xchg" && o[0].k == "m") return locked(x, k);
            if (x.rep) {
                filled(x, k);
                return null;
            }
            if (hand(mn, x, k)) return null;
            if (!TABLE.TryGet(mn, out var f)) {
                var c = cc(x);
                if (c is null) {
                    if (vecop(x, k)) return null;
                    throw new rcfn.Unsupported(mn);
                }
                if (mn == "adc") { carried(x, k); return null; }
                if (mn[0] == 'j') S.Add(new St("br", default, cond(c), k, b.succ[0]));
                else if (mn.StartsWith("set")) put(o[0], 1, new N("bool", [cond(c)], (2, 1)), k);
                else if (mn == "cmovo" && o[0].w == 64 || mn == "cmovb" && cookie(k, true))       // -1 when the product does not fit
                    wr(o[0].reg, 8, rd("sat", 8), k);
                else {
                    long n = fdiv(o[0].w, 8);
                    wr(o[0].reg, n, swapped(k, true) is { } w ? new N("sel", [cond(NCC[c]), w.@base, w.other], (0, n)) : new N("sel", [cond(c), val(o[1], k), rd(o[0].reg, n)], (0, n)), k);
                }
                return null;
            }
            f(this, x, k);
            return null;
        }
    }
}
