using Fail = rcdtor.Fail;
using Flag = rcdtor.Flag;
using Out = rcdtor.Out;
using Region = rcdtor.Region;
using Parts = (Lst<string> head, string ret, Lst<string> par, Lst<string> decl, Lst<string> body);

/// <summary>rcobj: the reader's flat text written with the objects the compiler's exception tables name
///
/// The front end numbers a state for every object with a destructor (and for a new expression, whose memory is given back when
/// the constructor throws); the back end keeps the table "place in the code -> state" and a cleanup funclet per state.  The
/// lifter marks the places as calls of FUN_e001 + state (rclow.states), rceh reads what the funclets do.  Here the marks become
/// objects again:
///
///   this      bases and members of a constructor / destructor: classes with (inline) constructors and destructors
///   new       `new ((void*)p) C(args)`: the null test, the constructor (a call or an expanded body with its own bases and members)
///   object    a local object: declaration with constructor, end of its scope for the destructor
///   returned  an object returned by value (cleanup guarded by a flag): the function returns the class
///   thunk     `sub rcx, N; jmp F`: a class whose second base sits at N
///
///   raised(text, va) -> text        the flat text without marks where a form is not possible
///   rcobj show ADDR..            flat text, raised text, rows</summary>
public static partial class rcobj {
    public static readonly Rx MARK = re.compile(@"^(?:x\d+_)?FUN_(e[0-9a-f]{3})\(\);$");
    public static readonly Rx PIN = re.compile(@"^(?:x\d+_)?FUN_ea([0-9a-f]{2})\((.*)\);$");
    public static readonly Rx MARKS = re.compile(@"^(?:extern ""C"" void )?(?:x\d+_)?FUN_e[0-9a-f]{3}\(.*\);$");
    public static readonly Rx SIG = re.compile(@"^extern ""C"" (.*?)\brt_fn\((.*)\)$");
    public static readonly Rx DECL = re.compile(@"^(?:__declspec\(align\(\d+\)\) )*(?:volatile )?[\w<>]+(?: \*)?\*? ?[va]\d+(?:\[\d+\])?;$|^struct \{.*\} v\d+;$");
    public static readonly Rx NAME = re.compile(@"\b[av]\d+\b");

    /// <summary>(lines in front of the signature, return type, [parameter], declarations, body lines) of a printed text</summary>
    // rcobj.py:37
    public static Parts? split(string text) {
        var L = text.SplitBy("\n");
        long i = next(range(L.Count).Where(k => SIG.Is(L[k])), -1);
        if (i < 0 || i + 1 >= L.Count || L[i + 1].Strip() != "{") return null;
        var m = SIG.match(L[i])!;
        long e = max(range(L.Count).Where(k => L[k].Strip() == "}"));
        var B = L.Cut(i + 2, e).Select(x => x.Strip()).Where(x => x != "").ToLst();
        long j = 0;
        while (j < B.Count && DECL.Is(B[j])) j++;
        Lst<string> par = m.g(2).Strip() is "" or "void" ? [] : m.g(2).SplitBy(",").Select(q => q.Strip()).ToLst();
        return (L.Cut(null, i), m.g(1).Strip(), par, B.Cut(null, j), B.Cut(j));
    }

    /// <summary>the parts of an argument list</summary>
    // rcobj.py:53
    public static Lst<string> arguments(string tx) => rcdtor.split(tx);

    // rcobj.py:67
    public static long? mark(Nd n) {
        var m = n.line ? MARK.match(n.h) : null;
        return m is not null ? int64(m.g(1), 16) - 0xe001 : null;
    }

    /// <summary>a tree without marks</summary>
    // rcobj.py:72
    public static Lst<Nd> unmarked(Lst<Nd> L) {
        Lst<Nd> @out = [];
        foreach (var n in L) {
            if (n.line) {
                if (mark(n) is null) @out.Add(n);
            }
            else @out.Add(new Nd(n.h, unmarked(n.b!), n.e is null ? null : unmarked(n.e), n.z!));
        }
        return @out;
    }

    // rcobj.py:84
    public static string text_of(Lst<Nd> L) => "\n".Join(rcalt.lines(L));

    // rcobj.py:88
    public class State {
        /// <summary>none, ptr, obj, delete, returned, body, empty, vbase = a virtual base, destroyed when the bit n of the cell place is set (a constructor), guard = the bit n of the guard glob of a local static object</summary>
        public string kind = "none";
        /// <summary>the state behind the action; the address of the function that destroys; what is added to the pointer</summary>
        public long to; public string? call; public long add;
        /// <summary>the frame cell: a number, "g" for a global object, None</summary>
        public Val cell;
        public long? place; public long n, glob;
        /// <summary>delete: the place the cleanup code works out again from the variables of the source: C12 = the 8 bytes of cell 12, I12 = its 4 bytes widened, G = an address, L() = a load</summary>
        public string? where;

        static readonly Rx MOV = re.compile(@"^(mov|movsxd) (r\w+), (?:qword|dword) ptr \[(\w+)(?: ([+-]) (0x[0-9a-f]+|\d+))?\]$"), MUL = re.compile(@"^imul (r\w+), (\w+), (0x[0-9a-f]+|\d+)$"),
            ADD = re.compile(@"^add (r\w+), (\w+)$"), LEA = re.compile(@"^lea (r\w+), \[rip ([+-]) (0x[0-9a-f]+)\]$");
        /// <summary>`new (place) C(..)` whose class has an operator delete with the place: the cleanup code calls it with the pointer and the place, and the place is the expression of the source, worked out
        /// again from the variables it names (they stay in memory for that): (cell of the pointer, the expression), null for any other code</summary>
        // probe: runs/low/claude/hE/n1.txt, n5.txt
        static (long, string)? placed(Lst<rccmp.GI> rows, long depth) {
            Dict<string, string> R = new();
            foreach (var row in rows) {
                string t = str(row).Words(1)[1];
                if (t.StartsWith("push ", "sub rsp", "mov rbp, rdx", "nop", "mov qword ptr [rsp + 0x10], rdx")) continue;
                if (t.StartsWith("call 0x") || t.StartsWith("jmp 0x")) return R.Get("rcx") is { } c && c[0] == 'C' && R.Get("rdx") is { } e && e[0] != 'C' ? (int64(c.Cut(1)), e) : null;
                if (MOV.match(t) is { } m) {
                    long d = on(m[5]) ? int64(m.g(5), 0) * (m[4] == "-" ? -1 : 1) : 0;
                    if (m[3] == "rbp") R[m.g(2)] = (m[1] == "mov" ? "C" : "I") + str(d - depth);
                    else if (R.Get(m.g(3)) is { } b) R[m.g(2)] = (m[1] == "mov" ? "L" : "W") + "(" + (d != 0 ? $"({b}+{d})" : b) + ")";
                    else return null;
                }
                else if (MUL.match(t) is { } u && R.Get(u.g(2)) is { } f) R[u.g(1)] = $"({f}*{int64(u.g(3), 0)})";
                else if (ADD.match(t) is { } a && R.Get(a.g(1)) is { } g) {
                    if (R.Get(a.g(2)) is { } h) R[a.g(1)] = $"({g}+{h})";
                    else if (char.IsDigit(a.g(2)[0])) R[a.g(1)] = $"({g}+{int64(a.g(2), 0)})";
                    else return null;
                }
                else if (LEA.match(t) is { } l) R[l.g(1)] = F("G%x", row.addr + row.raw.Count + int64(l.g(3), 16) * (l[2] == "+" ? 1 : -1));
                else return null;
            }
            return null;
        }
        static readonly Rx GUARD = re.compile(@"^(and|btr) eax, (0x[0-9a-f]+|\d+)$");
        static readonly Rx FIXED = re.compile(@"^lea rcx, \[rip [+-] 0x[0-9a-f]+\]$"), RIP = re.compile(@"\[rip ([+-]) (0x[0-9a-f]+)\]");
        // rcobj.py:89
        public State(long to, long act, long depth) {
            this.to = to;
            if (act == 0) return;
            var (k, off, cal, rows) = rceh.funclet(act);
            var T = rows.Select(r => str(r).Words(1)[1]).ToLst();
            T = T.Where(t => !t.StartsWith("push ", "pop ", "sub rsp", "add rsp", "mov rbp, rdx", "ret", "nop", "mov qword ptr [rsp + 0x10], rdx")).ToLst();
            kind = k;
            if (k is "ptr" or "member" or "obj") {
                string f = (string)cal;
                (cell, call, add) = (off!.Value - depth, f, rceh.added(rows));
                if (k == "member") kind = "ptr";
                if (!f.StartsWith("0x")) kind = "body";
                return;
            }
            var C = T.Select(t => rceh.CELL.search(t)).Where(m => m is not null).Select(m => int64(on(m![2]) ? m.g(2) : "0", 0) * (m[1] == "-" ? -1 : 1) - depth).ToLst();
            string? g = T.Count > 0 && T[-1].StartsWith("call 0x", "jmp 0x") ? T[-1].Words()[-1] : null;
            if (Py.env("RCOBJ_SAY") == "2") print("funclet " + hex(act) + " | " + " | ".Join(T));
            if (T.Count == 3 && T[0].StartsWith("mov rdx, qword") && T[1].StartsWith("mov rcx, qword") && on(g) && C.Count == 2)
                (kind, place, cell, call) = ("delete", C[0], C[1], g);
            else if (vector(T, rows) is { } ve)
                (kind, cell, call, add) = (ve.Item1, ve.Item2 - depth, "0x" + ve.Item3, ve.Item4);
            else if (T.Count == 3 && rcdtor.on("inobj") && FRAMED.match(T[0]) is { } fr && fr.g(1).StartsWith("lea") && T[1].StartsWith("add rcx, ") && (T[2].StartsWith("jmp ") || T[2].StartsWith("call ")) && on(g))
                (kind, cell, call) = ("obj", (on(fr[2]) ? int64(fr.g(2), 0) : 0) + int64(T[1].Cut(9), 0) - depth, g);        // the only member with a destructor of an object in the frame, whose own destructor is expanded in the cleanup code: for the text the member is the object
            else if (on(g) && T.Count >= 3 && rcdtor.on("where") && placed(rows, depth) is { } w)
                (kind, cell, call, where) = ("delete", w.Item1, g, w.Item2);
            else if (T.Count > 0 && T[0].StartsWith("mov eax, dword") && T.Contains("test eax, eax") && on(g) && C.Count >= 3 && T[-2].StartsWith("mov rcx, qword"))
                (kind, cell, call) = ("returned", C[-1], g);
            else if (T.Count > 4 && T[0].StartsWith("mov eax, dword") && T.Contains("test eax, eax") && on(g) && C.Count >= 3 && T[-2].StartsWith("add rcx, ") && T[-3].StartsWith("mov rcx, qword"))
                (kind, place, cell, call, add, n) = ("vbase", C[0], C[-1], g, int64(T[-2].Words()[-1], 0), int64(T.First(t => t.StartsWith("and eax, ")).Words()[-1], 0));
            else if (T.Count > 0 && on(g) && FIXED.Is(T[0]) && (T.Count == 2 || T.Count == 3 && T[1].StartsWith("add rcx, "))) {
                var r = next(rows.Where(r => str(r).Contains("lea rcx")));                                     // a base or member of a global object
                var m = RIP.search(T[0])!;
                (kind, cell, call, add) = ("ptr", "g", g, rceh.added(rows));
                glob = r.addr + 7 + int64(m.g(2), 16) * (m[1] == "+" ? 1 : -1);
            }
            else if (T.Count == 3 && GUARD.match(T[1]) is { } mk && T[0].StartsWith("mov eax, dword ptr [rip ") && T[2].StartsWith("mov dword ptr [rip ")) {
                var r = next(rows.Where(r => str(r).Contains("mov eax, dword ptr [rip")));                        // the guard of a local static object: its bit is taken back
                var m = RIP.search(T[0])!;
                (kind, call) = ("guard", null);
                n = mk[1] == "and" ? ~int64(mk.g(2), 0) & 0xffffffff : 1L << (int)int64(mk.g(2), 0);
                glob = r.addr + 6 + int64(m.g(2), 16) * (m[1] == "+" ? 1 : -1);
            }
        }
    }

    // rcobj.py:119
    public partial class Raise {
        /// <summary>the object at a0 is a parameter, not the one the function belongs to</summary>
        public bool own;
        public Lst<string> head; public string ret; public Lst<string> par, decl;
        public long va; public rceh.Info? x;
        public Lst<State> S;
        public Lst<string> structs; public long n;
        /// <summary>{variable: (cell, bytes)} of the variables that lie in the frame</summary>
        public Dict<string, (long, long)> frame;
        public Dict<string, string> type;
        /// <summary>{variable: the alignment its declaration has written, as text}</summary>
        public readonly Dict<string, string> algn = new();
        public string al(string v) => algn.Get(v, "")!;
        static readonly Rx ALIGNED = re.compile(@"^(__declspec\(align\(\d+\)\)) +");
        /// <summary>{cell the cleanup code reads: the value last stored there}; the cells; all values stored there</summary>
        public Dict<long, string> pins; public Lst<long> cells; public Dict<long, Lst<string>> held;
        public Dict<string, string>? env;
        public Dict<long, (long, long, long, Lst<(long, long, long, long, long)>)> tries;
        public Lst<Nd> tree;
        public string? sig; public bool flag;
        public Set<string> used; public bool @void, quiet;
        /// <summary>{state: the body its destructor's copies have}: a rcdtor.Body or "call"</summary>
        public Dict<Id, Val> swap;
        /// <summary>{state: (the state of a member that was complete before, the statements between)}</summary>
        public Dict<long, (State s, Lst<Nd> L)> halves;

        static readonly Rx FRAME = re.compile(@"(v\d+):(-?\d+):(\d+)"), TYPED = re.compile(@"^(.*?)\b([av]\d+)$"), CASTS = re.compile(@"^(?:\((?:s8|P)\))+"), CAST1 = re.compile(@"^\((?:s8|P)\)");

        // rcobj.py:120
        public Raise(long va, rceh.Info? x, Parts w, bool own = false) {
            this.own = own;
            (head, ret, par, decl, var B) = w;
            head = head.Copy();
            (this.va, this.x) = (va, x);
            S = x is not null ? x.states.Select(s => new State(s.to, s.act, rceh.depth(va))).ToLst() : [];
            structs = [];
            n = 0;
            frame = new();
            foreach (string ln in head)
                if (ln.StartsWith("// frame "))
                    foreach (var m in FRAME.finditer(ln)) frame[m.g(1)] = (int64(m.g(2)), int64(m.g(3)));
            type = new();
            Lst<string> inner = [];                           // declared at the head of a block: the object gets a block of its own, its variable is taken out of the lifter's
            if (rcdtor.on("inner") && B.Any(q => MARK.Is(q))) {
                bool state(string v) => frame.TryGet(v, out var f) && S.Any(s => s.kind == "obj" && f.Item1 <= s.cell && s.cell < f.Item1 + f.Item2);
                foreach (string q in B.Where(q => DECL.Is(q)).ToLst()) {
                    var m = TYPED.match(q.Cut(null, -1));
                    if (m is null || decl.Contains(q)) continue;
                    if (state(m.g(2)) && B.Count(y => y == q) == 1) { B = bare(B, B.Index(q)); decl = decl + new Lst<string> { q }; }
                    else inner.Add(q.Cut(null, -1));
                }
            }
            foreach (string q in inner + par + decl.Select(z => z.Cut(null, -1)).ToLst()) {
                var m = TYPED.match(q);
                if (m is null || q.Contains('{')) continue;
                string ty = m.g(1).Strip();
                if (ALIGNED.match(ty) is { } al) { algn[m.g(2)] = al.g(1) + " "; ty = ty.Cut(al.end()); }
                type[m.g(2)] = ty;
            }
            pins = new();
            cells = x is not null ? rceh.pins(va) : [];
            env = null;
            held = new();
            tries = x is not null ? x.tries.ToDict(t => t.Item1, t => t) : new();
            foreach (var s in S) if (s.where is not null) (decl, B) = named(s, decl, B);
            B = virtuals(B);
            tree = regions(rcscope.settle(rcalt.parse(older(B))), -1).Item1;
            if (rcdtor.on("split")) tree = split(tree);
            if (rcdtor.on("home")) tree = homed(tree);
            tree = parted(tree);
            if (env("RCOBJ_byval") == "1") tree = valued(tree);                      // off: written on 29 December, not measured yet
            unused();
            if (rcdtor.on("still") && !STILL_OFF) { ghosts = false; haunt(tree); }
            if (rcdtor.on("argwall")) argwall(tree, string.Join("\n", B));
            taken = new(re.findall(@"&([av]\d+)\b", string.Join("\n", B)).Select(x => (string)x));
            sig = null;
            used = new();
            (@void, quiet) = (false, false);
            swap = new();
            halves = new();
            foreach (var s in rcdtor.on("vol") ? S : [])      // the cleanup code reads it: that is why it lies in the frame
                foreach (var (v, (o, _)) in frame.Items)
                    if (s.kind == "obj" && s.cell == o && type.Get(v, "").StartsWith("volatile ")) type[v] = type[v].Cut(9);
            flag = head.Contains("// result");
        }

        /// <summary>the variables the place of a new expression names stay in memory because the cleanup code reads them (State.placed): their stores into the frame are the compiler's, not the source's,
        /// and a parameter among them is used itself, not a copy of it</summary>
        (Lst<string>, Lst<string>) named(State s, Lst<string> decl, Lst<string> B) {
            foreach (var g in re.finditer(@"[CI](-?\d+)", s.where!)) {
                long c = int64(g.g(1));
                foreach (var (v, (o, _)) in frame.Items.ToList()) {
                    if (o != c || type.Get(v) is not string t || !t.StartsWith("volatile ") || re.findall($@"\b{v}\b", "\n".Join(B)).Count != B.Count(y => y.StartsWith($"{v} = "))) continue;
                    B = B.Where(y => !y.StartsWith($"{v} = ")).ToLst(); decl = decl.Where(d => !d.EndsWith($" {v};")).ToLst();
                }
                if (c < 8 || c % 8 != 0 || c / 8 > par.Count) continue;
                string a = $"a{c / 8 - 1}", tx = "\n".Join(B);
                if (re.search($@"(?m)(?:^|&){a}\b(?: = |\b(?<=&{a}))", tx) is not null || re.search($@"(?m)^(v\d+) = {a};$", tx) is not { } m) continue;
                string w = m.g(1);
                if (re.findall($@"(?m)^{w} = ", tx).Count != 1 || re.search($@"&{w}\b", tx) is not null || type.Get(w) != type.Get(a)) continue;
                B = B.Where(y => y != $"{w} = {a};").Select(y => re.sub($@"\b{w}\b", a, y)).ToLst(); decl = decl.Where(d => !d.EndsWith($" {w};")).ToLst();
            }
            return (decl, B);
        }
        /// <summary>the lines without the declaration at i, and without the braces of its block when that was the last declaration in it</summary>
        static Lst<string> bare(Lst<string> B, long i) {
            long b = i; while (b > 0 && DECL.Is(B[b - 1])) b--;
            B = B.Cut(null, i) + B.Cut(i + 1);
            if (b == 0 || B[b - 1] != "{" || DECL.Is(B[b])) return B;
            long d = 1, e = b;
            while (e < B.Count && (d += (B[e].EndsWith("{") ? 1 : 0) - (B[e].StartsWith("}") ? 1 : 0)) > 0) e++;
            return e < B.Count && B[e] == "}" ? B.Cut(null, b - 1) + B.Cut(b, e) + B.Cut(e + 1) : B;
        }

        // ---- marks -> regions
        /// <summary>cells an address was stored in since the last region that reads them began</summary>
        readonly Set<long> renewed = [];
        // rcobj.py:156
        public Lst<long> up(long s) {
            Lst<long> @out = [];
            while (s != -1) {
                @out.Add(s);
                s = S[s].to;
            }
            return @out;
        }

        /// <summary>the call that kept a state without calls in the tables: it stood behind a condition that is a constant only after the inliner</summary>
        public const string GHOST = "if (g0_()) g1_();";
        bool ghosts;
        /// <summary>the second try, without the rule</summary>
        [ThreadStatic] internal static bool STILL_OFF;

        static readonly Rx RETIN = re.compile(@"^return ([^;]+);$");
        /// <summary>(statements that go into the object's scope, what stays behind it): `return E;` right behind the scope, in a function that saves a register no instruction uses
        /// (head mark rcread.EMPTYSAVE).  The source computed E before the destructor, so E was alive across its call and got a callee-saved register; LateGlobalOptimize 1007bac0 then
        /// rewrote the one copy into the result as `lea` at the copy (PpSsaRewriteByLea 100e7fc0, PpSsaMoveUseUp 100763a0; ch19a 19a.28, 19a.29) and took the first one out, behind the
        /// frame that had already saved the register (dop2_CodegenUpdate 10092120 runs in front of dop2_CodegenFinish 10091c90).  Seen in the running compiler: `D a(n); g1(n); return n + 1;`
        /// has `ebx <- lea[edi+1]` in front of the destructor at NColor:leave and LateGlobalOptimize:enter, `eax <- lea[edi+1]` behind it at LateGlobalOptimize:leave.  Option RCOBJ_retin</summary>
        // probes: runs/low/claude/leafold/ehc.cpp ehc2, runs/low/prs3/ret/inner.cpp; rc_passes 102.40
        (Lst<Nd>, Lst<Nd>) retin(Lst<Nd> after) {
            if (!rcdtor.on("retin") || !head.Contains(rcread.EMPTYSAVE) || after.Count != 1 || !after[0].line || RETIN.match(after[0].h) is not { } m || !pure(m.g(1))) return ([], after);
            return ([after[0]], []);
        }
        /// <summary>variables whose address the text takes (`&v`): memory, see pure</summary>
        Set<string> taken = new();
        static readonly Rx IMPURE = re.compile(@"\*\(|\bDAT_|->|\[|\w\(|[/%]|&[av]\d"), VARNAME = re.compile(@"\b[av]\d+\b");
        /// <summary>an expression that may be computed on either side of a destructor: it reads no memory (no load, no global, no variable that lies in the frame or whose address is taken),
        /// calls nothing (no function, intrinsic, virtual or indirect call), and cannot fault (no division).  Moved in front of the destructor anything else can change its meaning (review 26:
        /// `return G;`, `return *q;`, `return fp(n);` behind the scope of an object whose destructor stores G, increments *q or has calls)</summary>
        public bool pure(string e) => IMPURE.search(e) is null && VARNAME.findall(e).All(v => !frame.Has((string)v) && !taken.Contains((string)v));
        static readonly Rx ADDRVAR = re.compile(@"^(v\d+) = \(s8\)\w+ [+-] \d+i64;$");
        /// <summary>an address calculated in front of the call that reads it once, and another address as an argument further right (`q = a + 24; f(q, b + 48)`, kept apart by rclow `sooner`).
        /// GoptSingleUseCopyProp 1010c770 puts q back into the call, where it is calculated last, unless a mark of kind 0x14 stands further down in the same block (1010caf9, 1010d0a1).  The end of an exception
        /// state is such a mark and stands in the text already.  Where none follows, the mark was one that leaves nothing in the bytes: an assertion (tuple 0x58d, taken out by GoptRemoveAssumes 10155fc0), as in
        /// rc_passes 67.  tail: does a state end behind the list?  Option RCOBJ_argwall</summary>
        // probes: one source per branch, rc_passes 102.39
        static void argwall(Lst<Nd> L, string tx, bool tail = false) {
            for (int i = 0; i < L.Count; i++) {
                var n = L[i];
                if (n is Region r) { argwall(r.L, tx, true); continue; }
                if (n.block) { argwall(n.b!, tx); if (n.e is not null) argwall(n.e, tx); continue; }
                if (!n.line || i + 1 >= L.Count || ADDRVAR.match(n.h) is not { } m || L[i + 1] is Region || !L[i + 1].line) continue;
                string v = m.g(1);
                if (re.findall($@"\b{v}\b", tx).Count != 2 || re.search($@"[(,] ?{v}, .*\(s8\)\w+ [+-] \d+i64[,)]", L[i + 1].h) is null) continue;
                int k = i + 2; while (k < L.Count && L[k] is not Region && L[k].line) k++;
                if (k < L.Count ? L[k] is Region : tail) continue;
                L.Insert(i + 1, new Nd(rcread.WALL)); i++;
            }
        }
        /// <summary>EhSyncWalk 10097d20 marks every state that is open at a call that may throw, and EhSyncCleanDtor 10098b90 takes the unmarked ones out of the tables; both run behind the inliner
        /// and in front of every folding of constants (EhSynchronousCleanup 100996c0, called by dop2_InitialOptsAndSetup 100961b0).  So a state of the tables whose statements hold no call in the
        /// final code held one in a branch that was folded away later, like `if (allocator != other.allocator) clear(); else swap(..);` of the library.  The branch is written again at the start of
        /// the region (option RCOBJ_still); is there a call in the list?</summary>
        bool haunt(Lst<Nd> L) {
            bool any = false;
            foreach (var n in L) {
                if (n is Region r) {
                    if (!haunt(r.L) && S[r.k].kind != "returned" && !(tries.Has(r.k) && S[r.k].kind == "none") && !nothing(r.L)) {        // a try stays without a call
                        r.L.Insert(0, new Nd(GHOST));
                        ghosts = true;
                    }
                    any = true;                               // its destructor behind it, or the call inside
                }
                else if (n.line) any |= rcdtor.calls(n.h, new()).Count > 0;
                else if (n.block) any = haunt(n.b!) | (n.e is not null && haunt(n.e)) | rcdtor.calls(n.h, new()).Count > 0 | any;
            }
            return any;
        }

        /// <summary>(the list with Region / Out nodes, the state behind it)</summary>
        // rcobj.py:163
        public (Lst<Nd>, long) regions(Lst<Nd> L, long cur) {
            Lst<Nd> @out = []; Lst<Lst<Nd>> stack = [@out]; Lst<long> inside = [];
            foreach (var n in L) {
                if (mark(n) is not long s) {
                    var m = n.line ? PIN.match(n.h) : null;
                    if (m is not null) {
                        long c = cells[int64(m.g(1), 16)];
                        pins[c] = m.g(2);
                        renewed.Add(c);
                        held.SetDefault(c, () => []).Add(CASTS.sub("", m.g(2)));
                        continue;
                    }
                    if (n.line) {
                        stack[-1].Add(n);
                        continue;
                    }
                    var a = regions(n.b!, cur).Item1;
                    var b = n.e is null ? null : regions(n.e, cur).Item1;
                    stack[-1].Add(new Nd(n.h, a, b, n.z!));
                    continue;
                }
                if (s == 0x800) {
                    stack[-1].Add(new Flag());
                    continue;
                }
                if (s >= S.Count) throw new Fail("state");
                var P = up(s);
                while (cur != -1 && !P.Contains(cur)) {
                    if (inside.Count > 0) {
                        inside.Pop();
                        stack.Pop();
                    }
                    else stack[-1].Add(new Out(cur));
                    cur = S[cur].to;
                }
                foreach (long k in reversed(P))
                    if (k != cur && (cur == -1 || up(k).Contains(cur))) {
                        var r = new Region(k);
                        r.at = S[k].kind == "ptr" && S[k].cell.IsInt ? pins.Get((long)S[k].cell) : null;
                        if (S[k].cell.IsInt && renewed.Contains((long)S[k].cell)) { r.anew = true; renewed.Remove((long)S[k].cell); }
                        stack[-1].Add(r);
                        stack.Add(r.L);
                        inside.Add(k);
                        cur = k;
                    }
            }
            return (@out, cur);
        }

        // ---- helpers
        // rcobj.py:207
        public Lst<string> names(Lst<Nd> L) => NAME.findall(flat(L));

        /// <summary>text of a list, regions opened, for looking at names only</summary>
        // rcobj.py:210
        public string flat(Lst<Nd> L) {
            Lst<string> @out = [];
            foreach (var n in L) {
                if (n.line) @out.Add(n.h);
                else if (n is Region r) @out.Add(flat(r.L));
                else if (n is Out or Flag) { }
                else {
                    @out.Add(n.h);
                    @out.Add(flat(n.b!));
                    if (n.e is not null) @out.Add(flat(n.e));
                    @out.Add(n.z!);
                }
            }
            return "\n".Join(@out);
        }
        /// <summary>the text of what runs behind a place: a text already, or a list</summary>
        string shown(Val later) => later.IsStr ? (string)later : flat(later.As<Lst<Nd>>()!);

        // rcobj.py:228
        public IEnumerable<Region> regs(Lst<Nd> L) {
            foreach (var n in L) {
                if (n is Region r) {
                    yield return r;
                    foreach (var q in regs(r.L)) yield return q;
                }
                else if (n.block) {
                    foreach (var q in regs(n.b!)) yield return q;
                    foreach (var q in regs(n.e ?? [])) yield return q;
                }
            }
        }

        /// <summary>the variable me written as this, for an object that lies `off` bytes behind it</summary>
        // rcobj.py:237
        public string @this(string tx, string me, long off) {
            string f(M m) {
                long n = int64(m.g(1)) - off;
                return n > 0 ? $"(s8)this + {n}i64" : n != 0 ? $"(s8)this - {-n}i64" : "(s8)this";
            }
            tx = re.sub($@"\(s8\){me} \+ (\d+)i64", f, tx);
            if (re.search($@"&{me}\b", tx) is not null) throw new Fail("address of the object's pointer");
            string b = off != 0 ? $"((s8)this - {off}i64)" : "(s8)this";
            if (type.Get(me) == "P") {
                tx = re.sub($@"\(s8\){me}\b", b, tx);
                return re.sub($@"\b{me}\b", $"((P){b})", tx);
            }
            return re.sub($@"\b{me}\b", off != 0 ? $"({b})" : b, tx);
        }

        static readonly Rx LEAVES = re.compile(@"\breturn\b|\bgoto\b|^L\d+:", re.M);
        /// <summary>(parameters, arguments, text) of an inline function made of the statements L</summary>
        // rcobj.py:251
        public (Lst<string>, Lst<string>, string) body(Lst<Nd> L, string? me, long off, [As(typeof(Lst<Nd>))] Val later) {
            string tx = flat(L);
            if (LEAVES.Has(tx) || loose(L)) throw new Fail("jump out of an expanded body");
            string rest = shown(later);
            var V = once(NAME.findall(tx)).Where(v => v != me).ToLst();
            Lst<string> par = [], args = [], loc = [];
            foreach (string v in V) {
                string? d = decl.FirstOrDefault(y => re.search($@"\b{v}(?:\[\d+\])?;$", y) is not null);
                string? t = type.Get(v);
                bool wr = re.search($@"(?m)^(?:\w+ )?{v}(?:\.\w+)* = |\({v} = ", tx) is not null;
                bool here = !(rcdtor.on("alive") ? rcscope.alive(v, rest) : re.search($@"\b{v}\b", rest) is not null);
                long at = re.search($@"\b{v}\b", tx)!.start();                                                 // its first place: a value read there comes from outside
                string z = tx.Cut(tx.RFind("\n", 0, at) + 1, at + v.Length + 60);
                if (d is not null && here && (re.match($@"^(?:\w+ )?{v}(?:\.\w+)* = (?!.*\b{v}\b)", z.SplitBy("\n")[0]) is not null ||
                                              z.Takes(v) || t is null || t.Contains("U_") || frame.Has(v))) {
                    loc.Add(d);                               // used here only
                    continue;
                }
                if (t is null) throw new Fail("type of " + v);
                bool obj = t.Contains("U_") || re.search($@"&{v}\b", tx) is not null;
                if (wr && !obj && !here) throw new Fail("value set in an expanded body", v);
                par.Add($"{t}{(obj ? "&" : "")} {v}");
                args.Add(v);
            }
            used.Update(loc);
            string u = " ".Join(loc + rcalt.lines(plain(L)));
            return (par, args, on(me) ? @this(u, me!, off) : u);
        }
        public (Lst<string>, Lst<string>, string) body(Lst<Nd> L, string? me, long off, Lst<Nd> later) => body(L, me, off, Val.Of(later));

        /// <summary>a break / continue that belongs to a loop outside of L</summary>
        // rcobj.py:281
        public bool loose(Lst<Nd> L) {
            foreach (var n in L) {
                if (n is { line: true, h: "break;" or "continue;" }) return true;
                if (n.block && n.h.StartsWith("if (") && (loose(n.b!) || loose(n.e ?? []))) return true;
            }
            return false;
        }

        /// <summary>a list without regions in it: the inner ones have to be written first</summary>
        // rcobj.py:290
        public Lst<Nd> plain(Lst<Nd> L) {
            Lst<Nd> @out = [];
            foreach (var n in L) {
                if (n is Region) throw new Fail("state inside");
                if (n is Out) throw new Fail("way out inside");
                if (n is Flag) continue;
                @out.Add(n.block ? new Nd(n.h, plain(n.b!), n.e is null ? null : plain(n.e), n.z!) : n);
            }
            return @out;
        }

        /// <summary>parameter types of a declared function</summary>
        // rcobj.py:303
        public Lst<string>? @params(string f) {
            var m = re.search($@"(?m)^extern ""C"" (?:__declspec\(dllimport\) )?(?:__declspec\(noalias\) )?[\w ]+?\b{f}\((.*)\);$", "\n".Join(head));
            return m is null ? null : arguments(m.g(1));
        }

        static readonly Rx FUN = re.compile(@"FUN_([0-9a-f]+)$");
        // rcobj.py:308
        public void declare(string f, long args = 1) {
            if (re.search($@"\b{f}\(", "\n".Join(head + structs)) is null) {
                var m = FUN.search(f);
                structs.Add(F("extern \"C\" %svoid %s(%s);", m is not null && rclow.iat(int64(m.g(1), 16)) ? "__declspec(dllimport) " : "", f, ", ".Join(new Lst<string> { "s8" } * args)));
            }
        }

        /// <summary>body of a destructor that calls the function of the table</summary>
        // rcobj.py:314
        public string dtor(State s) {
            string f = "FUN_" + s.call!.Cut(2);
            var P = @params(f);
            if (P is not null && P.Count != 1) f = $"d{structs.Count}_{f}";                                    // printed with another prototype: a name of its own
            declare(f);
            return $"{f}((s8)this);";
        }

        // ---- a constructor: bases and members in front of its own body
        /// <summary>([(state, statements in front of it)], statements of the body): the bases and members set up in the list L</summary>
        // rcobj.py:324
        public (Lst<(long, Lst<Nd>)>, Lst<Nd>) chain(Lst<Nd> L, Val cell) {
            Lst<(long, Lst<Nd>)> sub = []; Lst<Nd> pre = [];
            while (true) {
                long i = next(range(L.Count).Where(j => L[j] is Region q && S[q.k].kind == "ptr" && S[q.k].cell == cell), -1);
                if (i < 0) return (sub, pre + L);
                var r = (Region)L[i];
                sub.Add((r.k, pre + L.Cut(null, i)));
                pre = [];
                L = r.L + L.Cut(i + 1);
            }
        }

        public static readonly Rx STORE = re.compile(@"^(\*\(\w+\*\)(?:\(s8\)(\w+)|\(\(s8\)(\w+) \+ (\d+)i64\))) = (.*);$");

        /// <summary>where a state without calls began or ended (the tables do not keep it): the optimizer neither forwards a stored
        /// value nor drops a dead store across a change of state, so a reload or a second store shows that there was one</summary>
        // rcobj.py:336
        public long? hidden(Lst<Nd> L, string me) {
            Dict<string, long> at = new();
            foreach (var (i, n) in enumerate(L)) {
                var m = n.line ? STORE.match(n.h) : null;
                if (m is null || (on(m[2]) ? m[2] : m[3]) != me) {
                    at = new();
                    continue;
                }
                var low = at.Items.Where(x => x.k == m[1] || m.g(5).Contains(x.k)).Select(x => x.v).ToLst();
                if (low.Count > 0) return max(low) + 1;
                at[m.g(1)] = i;
            }
            return null;
        }

        /// <summary>a number of a match that can be missing: 0 then</summary>
        static long number(string? s) => on(s) ? int64(s!) : 0;
        /// <summary>how many leading statements belong to the object around: up to the last one that touches it outside [lo, hi)</summary>
        // rcobj.py:351
        public long outside(Lst<Nd> L, string me, long lo, long? hi) {
            long k = 0;
            foreach (var (i, n) in enumerate(L)) {
                string tx = flat([n]);
                foreach (var m in re.finditer($@"\(s8\){me}\b(?: \+ (\d+)i64)?", tx)) {
                    long q = number(m[1]);
                    if (q < lo || hi is not null && q >= hi) k = i + 1;
                }
            }
            return k;
        }

        /// <summary>statements between two bases as the constructor of a member of one byte -> (class, arguments)</summary>
        // rcobj.py:362
        public (string, Lst<string>, Lst<string>, Lst<string>) helper(Lst<Nd> L, string me, string after) {
            var (p, a, tx) = body(L, null, 0, after);
            n += 1;
            string c = $"E{n}";
            structs.Add(F("struct %s { char b; __forceinline %s(%s) { %s } };", c, c, ", ".Join(p), tx));
            return (c, a.Select(v => v == me ? $"({type[me]})(s8)this" : v).ToLst(), p, a);
        }

        /// <summary>class of a base or member: constructor from the statements in front of its state, destructor of the table</summary>
        // rcobj.py:370
        public (string, Lst<string>, Lst<string>) ctor(Lst<Nd> seg, string me, long off, string after, State s, long z) {
            long? h = hidden(seg, me);
            n += 1;
            string c = $"S{n}_D{s.call!.Cut(2)}";
            if (h is null) {
                var (p0, a0, t0) = body(seg, me, off, after);
                structs.Add(F("struct %s { char b[%d]; __forceinline %s(%s) { %s } __forceinline ~%s() { %s } };", c, z, c, ", ".Join(p0), t0, c, dtor(s)));
                return (c, p0, a0);
            }
            var (p, a, tx) = body(seg.Cut(null, h), me, off, []);
            string d = dtor(s);
            structs.Add(F("struct V%s { char b[1]; __forceinline V%s(%s) { %s } __forceinline ~V%s() { %s } };", c, c, ", ".Join(p), tx, c, d));
            var (q, b, ty) = body(seg.Cut(h), me, off, after);
            Lst<string> P = p.Copy(), A = a.Copy();
            foreach (var (x, v) in zip(q, b))
                if (!A.Contains(v)) {
                    A.Add(v);
                    P.Add(x);
                }
            structs.Add(F("struct %s { V%s v; char b[%d]; __forceinline %s(%s) : v(%s) { %s } __forceinline ~%s() { %s } };",
                c, c, max(1, z - 1), c, ", ".Join(P), ", ".Join(a), ty, c, d));
            return (c, P, A);
        }

        /// <summary>a class whose constructor consists of the statements L (me = its address) -> (members and constructor, arguments)</summary>
        // rcobj.py:394
        public (Lst<string>, Lst<string>, Lst<string>, Lst<string>, Lst<Nd>) klass(string name, Lst<Nd> L, string me, Val cell, [As(typeof(Lst<Nd>))] Val later, long size = 8) {
            var (found, own) = chain(L.Copy(), cell);
            var sub = found.Select(x => (S[x.Item1], write(x.Item2))).ToLst();
            long? h = hidden(own, me);
            var m = on(h) ? STORE.match(own[0].s) : null;
            if (m is not null && sub.Count > 0 && number(m[4]) > sub[-1].Item1.add) {
                var q = new State(-1, 0, 0);                  // one more member, whose state the tables do not keep
                (q.kind, q.call, q.add) = ("ptr", sub[-1].Item1.call, number(m[4]));
                sub.Add((q, own.Cut(null, h)));
                own = own.Cut(h);
            }
            Lst<string> M = [], init = [], A = [], par = []; long at = 0;
            Lst<long> E = [0];
            foreach (var (j, (s, seg)) in enumerate(sub.Cut(1))) E.Add(outside(seg, me, s.add, j + 2 < sub.Count ? sub[j + 2].Item1.add : null));
            foreach (var (j, (s, segment)) in enumerate(sub)) {
                var seg = segment;
                long z = j + 1 < sub.Count ? sub[j + 1].Item1.add - s.add : vb is { } vq && me == "a0" ? vq.vbptr - s.add : 8;       // the bases end where the pointer to the virtual one lies
                if (s.add < at || z <= 0) throw new Fail("bases out of order");
                string after = "\n".Join(sub.Cut(j + 1).Select(x => flat(x.Item2)).Append(flat(own)).Append(shown(later)));
                if (E[j] != 0) {
                    var (e, w, ep, ea) = helper(seg.Cut(null, E[j]), me, flat(seg.Cut(E[j])) + "\n" + after);
                    M.Add($"{e} e{j};");
                    init.Add(F("e%d(%s)", j, ", ".Join(w)));
                    foreach (var (q, v) in zip(ep, ea))
                        if (!A.Contains(v) && v != me) {
                            A.Add(v);
                            par.Add(q);
                        }
                    at += 1;
                    seg = seg.Cut(E[j]);
                }
                if (j + 1 < sub.Count && E[j + 1] != 0) {
                    z -= 1;                                   // room for the helper of the next one
                    if (z == 0) throw new Fail("no room between two bases");
                }
                var (c, p, a) = ctor(seg, me, s.add, after, s, z);
                if (s.add > at) M.Add($"char p{j}[{s.add - at}];");
                M.Add($"{c} m{j};");
                at = s.add + z;
                init.Add(F("m%d(%s)", j, ", ".Join(a)));
                foreach (var (q, v) in zip(p, a))
                    if (!A.Contains(v)) {
                        A.Add(v);
                        par.Add(q);
                    }
            }
            if (sub.Count == 0) M.Add($"char b[{size}];");
            return (M, init, par, A, own);
        }
        public (Lst<string>, Lst<string>, Lst<string>, Lst<string>, Lst<Nd>) klass(string name, Lst<Nd> L, string me, Val cell, Lst<Nd> later, long size = 8) => klass(name, L, me, cell, Val.Of(later), size);

        // ---- the forms
        static readonly Rx PINNED = re.compile(@"^(?:\((?:s8|P)\))*&v\d+$");
        /// <summary>the list with its regions written as objects; later: text of what runs behind it</summary>
        // rcobj.py:442
        public Lst<Nd> write(Lst<Nd> L, string later = "") {
            L = L.Copy();
            long i = 0;
            while (i < L.Count) {
                var n = L[i];
                if (n.block && @static(L, i, later) is { } st) { L = st; i += 1; continue; }
                if (n.block) {
                    string z = flat(L.Cut(i + 1)) + "\n" + later;
                    if (!n.h.StartsWith("if (")) z = flat([n]) + "\n" + z;
                    L[i] = new Nd(n.h, write(n.b!, z), n.e is null ? null : write(n.e, z), n.z!);
                }
                else if (n is Region r) {
                    var s = S[r.k];
                    if (s.kind == "none") {
                        if (tries.Has(r.k) && rcdtor.on("try")) {
                            L.SetCut(i, i + 1, tried(r, tries[r.k], flat(L.Cut(i + 1)) + "\n" + later));
                            i += 2;
                            continue;
                        }
                        L.SetCut(i, i + 1, r.L);
                        continue;
                    }
                    if (s.kind == "delete" || s.kind == "ptr" && (s.cell <= 0 || homenew(L, i, r)) && isnew(r)) {
                        if (rcdtor.on("vnew") && i != 0 && voidnew(L, i)) {
                            i -= 1;
                            r = (Region)L[i];
                        }
                        else if (rcdtor.on("vnew") && i != 0 && prenull(L, i, later)) {
                            i -= 1;
                            r = (Region)L[i];
                        }
                        var made = @new(r, L.Cut(i + 1), later);
                        if (s.where is not null && put(L, i, r, s, made, later) is { } M2) { i = M2.Item1; L = M2.Item2; continue; }
                        if (s.kind == "ptr" && i > 0 && ordinary(L[i - 1], made, s, r, flat(L.Cut(null, i - 1)) + "\n" + later) is { } plainnew) { L.SetCut(i - 1, null, plainnew); i -= 1; continue; }
                        L.SetCut(i, null, made);
                        continue;
                    }
                    if (s.kind == "ptr") {                    // a destructor or constructor expanded here
                        if (!on(r.at)) r.at = aimed(L, i, s);
                        if (rcdtor.on("pinobj") && PINNED.Is(r.at ?? "")) return pinned(L, i, later);
                        string p = pointer(L, i);
                        if (rcdtor.on("built") && !dying(L, i, p)) {
                            (i, L) = @implicit(L, i, p, s.cell, later);
                            continue;
                        }
                        L = @explicit(L, i, p, s.cell);
                        i = 0;
                        continue;
                    }
                    if (s.kind == "obj") {
                        if (rcdtor.on("part") && part(L, i)) continue;
                        long i0; Lst<Nd> R;
                        try {
                            if (halves.Has(r.k)) throw new Fail("parts of an object");
                            (i0, R) = attempt(() => @object(L, i));
                        }
                        catch (Fail e) {
                            if (!rcdtor.on("dtor") || e.Message == "object without a name") throw;
                            (i0, R) = attempt(() => local(L, i, later));
                        }
                        L.SetCut(i0, null, R);
                        i = i0;
                        continue;
                    }
                    throw new Fail("form " + s.kind);
                }
                i += 1;
            }
            return L;
        }

        static readonly Rx SCALED = re.compile(@"\(s8\)([av]\d+) \* (\d+)(?:i64)?");
        /// <summary>the list from `p = place;` on, with the place written in the new expression itself: the front end keeps the expression for operator delete, and only so its variables are kept in memory
        /// (State.placed).  made: the statements the region became.  Null: the place is not one expression in front of the region (option RCOBJ_where)</summary>
        (long, Lst<Nd>)? put(Lst<Nd> L, long i, Region r, State s, Lst<Nd> made, string later) {
            long k = next(range(made.Count).Where(j => made[j].line && made[j].h.Contains("new ((void*)")), -1);
            if (k < 0) return null;
            string v = re.search(@"new \(\(void\*\)(\w+)\) ", made[k].h)!.g(1), rest = flat(made.Cut(null, k)) + "\n" + made[k].h.Replace($"new ((void*){v}) ", "") + "\n" + flat(made.Cut(k + 1));
            if (s.where![0] == 'G') {                         // a global object
                string g = $"DAT_{s.where.Cut(1)}";
                if (k != 1 || v != "v91" || made[0].h != $"s8 v91 = (s8){g};" && made[0].h != $"s8 v91 = (s8)&{g};") return null;
                string at = made[0].h.Cut(9, -1);
                return (i + made.Count - 1, L.Cut(null, i) + made.Cut(1).Select(y => y.line ? new Nd(y.h.Replace("(void*)v91", $"(void*){at}").Replace("(s8)v91", at)) : y).ToLst());
            }
            if (i == 0 || !L[i - 1].line || re.match($@"^{v} = (.*);$", L[i - 1].h) is not { } d || k + 1 == made.Count && rcscope.word(v, rest)) return null;
            long uses(string y) => re.findall($@"\b{v}\b", y).Count;
            if (uses(flat(tree)) != uses(flat([L[i - 1], r]))) return null;      // the pointer is used further on
            string x = CASTS.sub("", d.g(1));
            if (s.where.Contains('*') && SCALED.search(x) is null) // the product stands in a variable of its own: the source has it in the expression
                foreach (string w in NAME.findall(x)) {
                    var D = flat(tree).SplitBy("\n").Where(y => re.match($@"^{w} = ", y.Strip()) is not null).ToLst();
                    if (D.Count == 1 && re.match($@"^{w} = (?:\(P\))?\(?({SCALED.pattern})\)?;$", D[0].Strip()) is { } m) { x = re.sub($@"(?:\(s8\))?\b{w}\b", m.g(1), x); break; }
                }
            var Z = L.Cut(null, i - 1) + made; Z = Z.Cut(null, i - 1 + k) + new Lst<Nd> { new Nd(made[k].h.Replace($"new ((void*){v}) ", $"new ((void*)({x})) ")) } + made.Cut(k + 1);
            return (i - 1 + made.Count, Z);
        }

        public static readonly Rx COND = re.compile(@"^if \((?:\(s8\))?([av]\d+) != 0i64\) \{$");

        // rcobj.py:502
        static readonly Rx NUMBERS = re.compile(@"^(?:(?:\(\w+\))?-?\d+(?:u?i64)?(?:, )?)*$");
        /// <summary>`new C(args)` with an operator new of its own instead of `new ((void*)p) C(args)`: operator delete with the same extra parameters is the one the cleanup calls, and each of its
        /// arguments is kept in a cell.  A placement new keeps p twice (pointer and place), an ordinary one once.  Told by the bytes: one store of the pointer into the frame behind the call.  The
        /// allocation stands in front with constants as arguments and becomes the body of operator new.  Null: not this form (option RCOBJ_ordinary)</summary>
        Lst<Nd>? ordinary(Nd call, Lst<Nd> made, State s, Region r, string around) {
            if (!rcdtor.on("ordinary") || !call.line || CALL.match(call.h) is not { } c || !on(c[2]) || !NUMBERS.Is(c[4] ?? "") || !s.cell.IsInt || structs.Count == 0) return null;
            string p = c.g(2), place = $"new ((void*){p}) ";
            long k = next(range(made.Count).Where(j => made[j].line && made[j].h.Contains(place)), -1);
            if (k < 0) return null;
            string e = made[k].h.Replace(place, "new ");
            string rest = flat(made.Cut(null, k)) + "\n" + around, behind = flat(made.Cut(k + 1));
            bool own = e.StartsWith(p + " = ");
            if (rcscope.word(p, rest) || !own && rcscope.word(p, behind) || rcscope.word(p, own ? e.Cut(p.Length + 3) : e)) return null;
            long off = (long)s.cell + rceh.depth(va);
            var G = rccmp.game(va, rctruth.size_of(hex(va)) ?? 0).Select(g => str(g).Words(1)[1]).ToLst();
            var K = range(G.Count).Where(j => re.match($@"^mov qword ptr \[rsp \+ {hex(off)}\], (\w+)$", G[j]) is not null).ToLst();
            if (K.Count == 0) return null;                     // (several new expressions of a function share the cell: each of them has to be single)
            foreach (long q in K) {
                string g1 = re.match(@".*, (\w+)$", G[q])!.g(1);
                if (range(max(0, q - 3), min(G.Count, q + 4)).Any(j => j != q && re.match($@"^mov qword ptr \[rsp \+ 0x[0-9a-f]+\], {g1}$", G[j]) is not null)) return null;
            }
            string t = structs[-1], two = "static __forceinline void* operator new(size_t, void* q) { return q; } static __forceinline void operator delete(void* p, void* q) {";
            if (!t.Contains(two)) return null;
            structs[-1] = t.Replace(two, $"static __forceinline void* operator new(size_t) {{ return (void*){c[3]}({c[4]}); }} static __forceinline void operator delete(void* p) {{");
            return made.Cut(null, k) + new Lst<Nd> { new Nd(e) } + made.Cut(k + 1);
        }
        /// <summary>the pointer `operator new` gave is kept for the cleanup code (operator delete with one argument) in the home cell of a register parameter that needs none: a cell above the
        /// return address does not say that it is a parameter.  Told by the bytes: the value stored there is the result of the call right in front, and the region starts with its null test
        /// (option RCOBJ_newhome)</summary>
        bool homenew(Lst<Nd> L, long i, Region r) {
            if (!rcdtor.on("newhome") || i == 0 || r.L.Count == 0 || !r.L[0].block || !on(r.at)) return false;
            string p = CASTS.sub("", r.at!);
            return re.fullmatch(@"v\d+", p) is not null && COND.match(r.L[0].h) is { } m && m.g(1) == p && L[i - 1].line && CALL.match(L[i - 1].h) is { } c && c[2] == p;
        }
        public bool isnew(Region r) => any(r.L.Cut(null, 1), n => n.block && COND.Is(n.h));

        static readonly Rx GOES = re.compile(@"^(?:return|goto|break|continue|L\d+:)");
        /// <summary>statements as one comma expression (what an argument computes before the call)</summary>
        // rcobj.py:505
        public string expr(Lst<Nd> L) {
            Lst<string> @out = [];
            foreach (var n in L) {
                if (n.line) {
                    if (!n.h.EndsWith(';') || GOES.Is(n.h)) throw new Fail("statement in an argument");
                    @out.Add(n.h.Cut(null, -1));
                }
                else if (n.block && n.h.StartsWith("if (") && n.h.EndsWith(") {")) @out.Add(F("(%s ? (%s) : (%s))", n.h.Cut(3, -2), expr(n.b!), on(n.e) ? expr(n.e!) : "0"));
                else if (n is not (Out or Flag)) throw new Fail("block in an argument");
            }
            return ", ".Join(@out + ["0"]);
        }

        public static readonly Rx CALL = re.compile(@"^(?:(return )|([av]\d+) = )?(?:\(\w+\))?((?:x\d+_)?FUN_[0-9a-f]+)\((.*)\);$");
        static readonly Rx GLOBAL = re.compile(@"^\(s8\)&?DAT_[0-9a-f]+$"), RETURNS0 = re.compile(@"^return (?:\(\w+\))?0\w*;$"), NULLED = re.compile(@"^([av]\d+) = (?:\(P\))?0i64;$"),
            CALLED = re.compile(@"^(?:\(\w+\))?(?:x\d+_)?FUN_[0-9a-f]+\(");

        /// <summary>`new ((void*)p) C(args)` for a region that consists of the null test and the constructor; -> the list from there on</summary>
        // rcobj.py:521
        public Lst<Nd> @new(Region r, Lst<Nd> after, string later = "") {
            var s = S[r.k];
            var R = r.L.Where(y => !(y is Region g && S[g.k].kind == "none" && g.L.Count == 0)).ToLst();
            long t = next(range(R.Count).Where(j => R[j].block && COND.Is(R[j].h)), -1);
            string? @fixed = null;
            if (t < 0 && rcdtor.on("place")) {                // `new (&global) C`: the place is a constant
                var g = R.Where(y => y.line).Select(y => CALL.match(y.h)).FirstOrDefault(y => y is not null);
                string a = g is not null && on(g[4]) ? arguments(g.g(4))[0] : "";
                if (GLOBAL.Is(a)) {
                    @fixed = a;
                    type["v91"] = "s8";
                    R = R.Select(y => y.line ? new Nd(y.h.Replace(a, "(s8)v91")) : y).ToLst();
                }
            }
            string p; Lst<Nd> pre, T, tail; Lst<Nd>? E;
            if (t < 0) {                                      // the pointer is known not to be null: the test was folded
                M? g = null; bool made = false;               // made: a call, not a store
                foreach (var y in R) {
                    if (!y.line) continue;
                    g = CALL.match(y.h);
                    made = g is not null;
                    g ??= STORE.match(y.h);
                    if (g is not null) break;
                }
                if (g is null) throw new Fail("new without a test");
                p = made && on(g[4]) ? CAST1.sub("", arguments(g.g(4))[0]) : (on(g[2]) ? g[2] : g[3]) ?? "";
                pre = [];
                (T, E, tail) = (R, null, after);
                if (p == "" || NAME.fullmatch(p) is null) throw new Fail("new without a test");
            }
            else {
                p = COND.match(R[t].h)!.g(1);
                (pre, T, E, tail) = (R.Cut(null, t), R[t].b!.Copy(), R[t].e, R.Cut(t + 1) + after);
            }
            string? res = null, val = null;                   // how the value is used: None, variable, "return"
            if (T.Count > 1 && T[-1].line && T[-1].h.StartsWith("return ") && T[-2] is Out) {
                var z = tail.Count > 0 && E is null ? tail[0] : on(E) ? E![-1] : null;
                if (E is not null && E.Count > 2 || z is null || !z.line || !RETURNS0.Is(z.h)) throw new Fail("returns behind new");
                val = T[-1].h.Cut(7, -1);
                T = T.Cut(null, -2);
                tail = E is null ? tail.Cut(1) : tail;
                res = "return";
            }
            else {
                T = T.Where(y => y is not Out).ToLst();
                if (E is not null) {
                    E = E.Where(y => y is not Out).ToLst();
                    var g = E.Count == 1 && E[0].line ? NULLED.match(E[0].h) : null;
                    if (g is null) throw new Fail("other way of new");
                    res = g.g(1);
                    if (res != p) {
                        g = T.Count > 0 && T[-1].line ? re.match($@"^{res} = (.*);$", T[-1].h) : null;
                        if (g is null) throw new Fail("value of new");
                        val = g.g(1);
                        if (CALLED.Is(val)) {
                            T[-1] = new Nd(val + ";");
                            val = null;
                        }
                        else T = T.Cut(null, -1);
                    }
                }
                else if (t >= 0 && rcdtor.on("newp") && T.Count > 0 && T[-1].line && re.match($@"^{p} = (.*);$", T[-1].h) is { } own1 && CALLED.Is(own1.g(1)) &&
                         CALL.match(own1.g(1) + ";") is { } mk && on(mk[4]) && CAST1.sub("", arguments(mk.g(4))[0]) == p) {
                    // `p ? C(p, ..) : 0` (RdrQuestionOp 10112720) whose value goes into p itself: the arm of 0 needs no assignment, p is 0 there
                    T = T.Cut(null, -1) + new Lst<Nd> { new Nd(own1.g(1) + ";") };
                    res = p;
                }
                else if (t >= 0 && rcdtor.on("newz") && T.Count > 0 && T[-1].line && re.match(@"^(v\d+) = (.*);$", T[-1].h) is { } own2 && own2.g(1) != p && CALLED.Is(own2.g(2)) &&
                         CALL.match(own2.g(2) + ";") is { } mz && on(mz[4]) && CAST1.sub("", arguments(mz.g(4))[0]) == p && nought(own2.g(1), T[-1].h)) {
                    // the arm of 0 is empty because the variable is 0 already: value numbering made one value of the two zeros
                    T = T.Cut(null, -1) + new Lst<Nd> { new Nd(own2.g(2) + ";") };
                    res = own2.g(1);
                }
            }
            if (val is not null) {
                string v = CAST1.sub("", val);
                if (v != p) {                                 // the value of the constructor's call in a variable
                    var g = T.Count > 0 && T[-1].line ? re.match($@"^{re.escape(v)} = (.*);$", T[-1].h) : null;
                    if (g is null) throw new Fail("value of new");
                    T[-1] = new Nd(g.g(1) + ";");
                }
            }
            string dele = delete(s);
            n += 1;
            string c = $"C{n}_X{s.call!.Cut(2)}";
            var q = T.Count > 0 && T[-1].line ? CALL.match(T[-1].h) : null;
            if (q is not null && (on(q[1]) || on(q[2]) && (names(tail) + NAME.findall(later)).Contains(q.g(2)))) q = null;
            Lst<string> A = q is not null ? arguments(q.g(4)) : [], args;
            var P = q is not null ? @params(q.g(3)) : null;
            if (q is not null && A.Count > 0 && CAST1.sub("", A[0]) == p && P is not null && P.Count == A.Count && !names(T.Cut(null, -1)).Contains(p) && (T.Count == 1 || A.Count > 1)) {
                c = $"{c}_{q[3]}";
                structs.Add(F("struct %s { char b[8]; %s(%s); %s };", c, c, ", ".Join(P.Cut(1)), dele));
                args = A.Cut(1);
                if (T.Count > 1) args[-1] = $"({expr(T.Cut(null, -1)).Cut(null, -3)}, {args[-1]})";            // what the arguments compute: the last one is evaluated first
            }
            else {
                string behind = flat(tail) + "\n" + later;
                var (M, init, kp, ka, own) = klass(c, T, p, s.cell, behind);
                args = ka;
                own = write(own, behind);
                var (bp, ba, tx) = body(own, p, 0, behind);
                foreach (var (x, v) in zip(bp, ba))
                    if (!args.Contains(v)) {
                        args.Add(v);
                        kp.Add(x);
                    }
                structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s } %s };", c, " ".Join(M), c, ", ".Join(kp), init.Count > 0 ? " : " + ", ".Join(init) : "", tx, dele));
            }
            string e = F("new ((void*)%s) %s(%s)", p, c, ", ".Join(args));
            if (on(@fixed)) pre = pre + [new Nd($"s8 v91 = {@fixed};")];                                       // a variable that holds the constant: the cleanup code has two cells
            if (res is null) return pre + [new Nd(e + ";")] + tail;
            string? ty = res == "return" ? ret : type.Get(res);
            return pre + [new Nd(F("%s(%s)%s;", res == "return" ? "return " : res + " = ", ty, e))] + tail;
        }

        /// <summary>is the variable v 0 where the line h sets it?  Its only other assignment is a zero in front of h, and nothing reads it between the two (option RCOBJ_newz)</summary>
        bool nought(string v, string h) {
            var B = flat(tree).SplitBy("\n").ToLst();
            var A = range(B.Count).Where(i => re.match($@"^{v} = ", B[i]) is not null).ToLst();
            return A.Count == 2 && B[A[1]] == h && NULLED.match(B[A[0]]) is not null && !range(A[0] + 1, A[1]).Any(i => rcscope.word(v, B[i]));
        }

        // rcobj.py:613
        public string delete(State s) {
            string f = "FUN_" + s.call!.Cut(2);
            long k = s.kind == "delete" ? 2 : 1;
            var P = @params(f);
            if (P is not null && P.Count != k) f = $"d{structs.Count}_{f}";
            declare(f, k);
            return F("static __forceinline void* operator new(size_t, void* q) { return q; } " +
                     "static __forceinline void operator delete(void* p, void* q) { %s(%s); }", f, k == 2 ? "(s8)p, (s8)q" : "(s8)p");
        }

        static readonly Rx BUILT = re.compile(@"^(?:([av]\d+) = (?:\(\w+\))?)?((?:x\d+_)?FUN_[0-9a-f]+)\((.*)\);$");
        /// <summary>a local object: (index of its first statement, the list from there on)</summary>
        // rcobj.py:623
        public (long, Lst<Nd>) @object(Lst<Nd> L, long i) {
            var r = (Region)L[i];
            var s = S[r.k];
            if (!_named.Has(new Id(s)) && rcdtor.on("nofield") && !frame.Values.Any(x => x.Item1 <= s.cell && s.cell < x.Item1 + x.Item2)) this.var(s);
            string? v = _named.TryGet(new Id(s), out string own) ? own : frame.Items.Where(x => x.v.Item1 <= s.cell && s.cell < x.v.Item1 + x.v.Item2).Select(x => x.k).FirstOrDefault();
            if (v is null || frame[v].Item1 != s.cell || (on(type.Get(v)) ? type[v] : "{").Contains('{')) {
                if (env("RCOBJ_SAY") == "1") print(F("noname: state %d cell %s call %s v %s type %s | %s", r.k, s.cell, s.call, v ?? "-", v is null ? "-" : type.Get(v), "; ".Join(frame.Items.Select(x => F("%s:%s+%s", x.k, x.v.Item1, x.v.Item2)))));
                throw new Fail("object without a name");
            }
            string D = "FUN_" + s.call!.Cut(2);
            var dt = re.compile($@"^(?:\w+_)?{D}\(\(s8\)&{v}\);$");
            var body = leave(r.L, r.k, dt);
            var after = L.Cut(i + 1);
            if (after.Count > 0 && after[0].line && dt.Is(after[0].h)) after = after.Cut(1);
            else if ((after.Count > 0 || falls(body)) && !dead(body)) throw new Fail("end of an object");
            string t = type[v];
            n += 1;
            // the constructor: the call in front, or the stores into the object there
            long b = i; Lst<string> args; string ctor;
            string c = $"O{n}_D{s.call!.Cut(2)}";
            var q = i != 0 && L[i - 1].line ? BUILT.match(L[i - 1].h) : null;
            Lst<string> A = q is not null ? arguments(q.g(3)) : [];
            if (q is not null && A.Count > 0 && A[0] == "(s8)&" + v && !on(q[1])) {
                var P = @params(q.g(2));
                if (P is null || P.Count != A.Count) throw new Fail("constructor's prototype");
                c = $"{c}_{q[2]}";
                ctor = F("%s(%s);", c, ", ".Join(P.Cut(1)));
                (args, b) = (A.Cut(1), i - 1);
            }
            else {
                while (b != 0 && L[b - 1].line && re.match($@"^{v}(?:\.\w+)* = ", L[b - 1].h) is not null) b -= 1;
                var seg = L.Cut(b, i).Select(x => x.h).ToLst();
                string tx = "\n".Join(seg);
                var V = once(NAME.findall(tx)).Where(x => x != v).ToLst();
                if (any(V, x => type.Get(x) is not string y || y.Contains("U_"))) throw new Fail("constructor of an object");
                args = V;
                ctor = F("__forceinline %s(%s) { %s }", c, ", ".Join(V.Select(x => $"{type[x]} {x}")), " ".Join(seg.Select(x => member(x, v))));
            }
            string fld = t.Contains("U_") ? "" : t + " o0;";
            if (fld == "" && re.search($@"(?m)^union {t} |^union \w*{v}\b", "\n".Join(head)) is not null) throw new Fail("object in a union");
            structs.Add(F("struct %s%s { %s %s __forceinline ~%s() { %s } };", c, fld != "" ? "" : " : " + t, fld, ctor, c, dtor(s)));
            if (fld != "") body = each(body, h => field(h, v));
            if (any(L.Cut(null, b) + after, x => re.search($@"\b{v}\b", flat([x])) is not null)) throw new Fail("object used outside of its scope");
            used.Update(decl.Where(z => re.search($@"\b{v}(?:\[\d+\])?;$", z) is not null));
            var made = new Nd(F("%s%s %s%s;", al(v), c, v, args.Count > 0 ? "(" + ", ".Join(args) + ")" : ""));
            var (inret, rest) = retin(after);                  // `return E;` inside the scope (rc_passes 102.40)
            return (b, new Lst<Nd> { new("{", new Lst<Nd> { made } + write(body) + inret, null, "}") } + rest);
        }

        // rcobj.py:673
        public static string member(string ln, string v) => re.sub($@"\b{v}\.(\w)", @"this->\1", re.sub($@"^{v} = ", "o0 = ", ln));

        // rcobj.py:676
        public string field(string ln, string v) => re.sub($@"(?<!&)\b{v}\b(?!\.)", v + ".o0", ln);

        /// <summary>ways out of the object's scope: the compiler writes the destructor's call there itself</summary>
        // rcobj.py:679
        public Lst<Nd> leave(Lst<Nd> L, long k, Rx dt) {
            Lst<Nd> @out = [];
            long i = 0;
            while (i < L.Count) {
                var n = L[i];
                if (n is Out o && o.k == k) {
                    if (i + 1 >= L.Count || !L[i + 1].line || !dt.Is(L[i + 1].h)) throw new Fail("way out without the destructor");
                    i += 2;
                    continue;
                }
                if (n.block) n = new Nd(n.h, leave(n.b!, k, dt), n.e is null ? null : leave(n.e, k, dt), n.z!);
                else if (n is Region r) n = new Region(r.k, r.at) { anew = r.anew, L = leave(r.L, k, dt) };
                @out.Add(n);
                i += 1;
            }
            return @out;
        }

        /// <summary>functions the compiler knew never to come back</summary>
        public Set<string> gone = [];
        static readonly Rx LASTCALL = re.compile(@"^(?:(?:return |[av]\d+(?:\.\w+)* = ))?(?:\([\w ]+\*?\))*((?:x\d+_)?FUN_([0-9a-f]+))\(");
        static string? called(string h) => LASTCALL.match(h) is { } m ? m.g(1) : null;
        /// <summary>does every way that falls out of L end in a call that never comes back?  Their names go to N</summary>
        static bool lost(Lst<Nd> L, Set<string> N) {
            long k = L.Count - 1; while (k >= 0 && L[k].line && L[k].h.StartsWith("__assume(1)")) k--;
            if (k < 0) return false;
            var n = L[k];
            if (n.line) {
                if (n.h.StartsWith("return", "goto ", "break;", "continue;") && LASTCALL.match(n.h) is null) return true;
                if (LASTCALL.match(n.h) is not { } m || !rcfn.never(int64(m.g(2), 16))) return false;
                N.Add(m.g(1)); return true;
            }
            if (n is Region r) return lost(r.L, N);
            return n is not (Out or Flag) && n.e is not null && lost(n.b!, N) && lost(n.e, N);
        }
        /// <summary>the destructor of an object alive is missing behind L: the call in front never comes back, and the compiler knew it (RdrFunction 1014a5a0: jump 0x54e behind the call, the rest is dead).
        /// The functions are declared so</summary>
        public bool dead(Lst<Nd> L) {
            var N = new Set<string>(); if (!lost(L, N) || N.Count == 0) return false;
            foreach (string f in N) {
                gone.Add(f);
                for (long i = 0; i < head.Count; i++) if (head[i].StartsWith("extern \"C\" ") && !head[i].Contains("noreturn") && head[i].Contains(f + "(")) head[i] = "extern \"C\" __declspec(noreturn) " + head[i].Cut(11);
            }
            return true;
        }

        // rcobj.py:700
        public bool falls(Lst<Nd> L) {
            if (L.Count == 0) return true;
            var n = L[-1];
            if (n.line && n.h.StartsWith("__assume(1)") && gone.Count > 0) return falls(L.Cut(null, -1));
            if (n.line) return !n.h.StartsWith("return", "goto ", "break;", "continue;") && !(gone.Count > 0 && called(n.h) is { } f && gone.Has(f));
            if (n is Region r) return falls(r.L);
            if (n is Out or Flag) return true;
            return n.e is null || falls(n.b!) || falls(n.e);
        }

        // ---- the function itself
        // rcobj.py:713
        public Lst<Nd> whole() {
            if (rcdtor.on("param") && S.Count > 0) {
                var (type0, par0, swap0) = (type.Copy(), par.Copy(), swap.Copy());
                try { tree = attempt(() => given(tree)); }
                catch (Fail) { (type, par, swap) = (type0, par0, swap0); }
            }
            var L = tree;
            if (vb is not null) return virtualbase(L);
            if (any(S, s => s.cell == "g") && !any(S, s => s.kind == "guard") && rcdtor.on("glob")) return globe(L);
            var R = L.OfType<Region>().ToLst();
            bool old = any(regs(L), r => S[r.k].kind == "returned" && S[r.k].cell == 8);
            if (rcdtor.on("result") && any(regs(L), r => S[r.k].kind == "returned")) {
                string why;
                try { return attempt(() => result(L)); }
                catch (Fail e) {
                    if (!old) throw;
                    why = e.Message;
                }
                try { return attempt(() => returned(L)); }
                catch (Fail) { throw new Fail(why); }
            }
            if (flag && !old && rcdtor.on("zero"))
                try { return attempt(() => unthrown(L)); }
                catch (Fail e) { if (env("RCOBJ_SAY") == "1") print("result without a state: " + e.Message); }
            if (old || flag) return returned(L);
            if (env("RCOBJ_SAY") == "1" && R.Count > 0) print($"method? regions {R.Count} kind {S[R[0].k].kind} cell {S[R[0].k].cell} at {R[0].at} states {string.Join(" ", S.Select(z => z.to + ":" + z.kind + ":" + z.cell + "+" + z.add + ":" + z.call))}");
            if (R.Count == 1 && S[R[0].k].kind == "ptr" && S[R[0].k].cell == 8 && par.Count > 0 && CASTS.sub("", on(R[0].at) ? R[0].at! : "a0") == "a0") return method(L);
            return write(L);
        }

        /// <summary>the regions of a destructor: ([(state, code behind it, does it begin with the destructor's call)], innermost code)</summary>
        // rcobj.py:743
        public (Lst<(long, Lst<Nd>, bool)>, Lst<Nd>) nest(Region r, Lst<Nd> Q, string var, Val cell) {
            Lst<(long, Lst<Nd>, bool)> N = []; Lst<Nd> pre = [];
            var x = r;
            while (true) {
                var s = S[x.k];
                string a = $@"\(s8\){var}" + (s.add != 0 ? $@" \+ {s.add}i64" : "");
                var d = re.compile($@"^(?:return )?(?:\(\w+\))?(?:x\d+_)?FUN_{s.call!.Cut(2)}\({a}\);$");
                N.Add((x.k, Q, Q.Count > 0 && Q[0].line && d.Is(Q[0].h)));
                var y = x;
                long j = next(range(y.L.Count).Where(k => y.L[k] is Region q && S[q.k].kind == "ptr" && S[q.k].cell == cell), -1);
                if (j < 0) return (N, pre + x.L);
                (pre, Q, x) = (pre + x.L.Cut(null, j), x.L.Cut(j + 1), (Region)x.L[j]);
            }
        }

        static readonly Rx ENDS = re.compile(@"^return(?: (?:\(\w+\))?a0)?;$"), DELETES = re.compile(@"^if \(\((?:\(\w+\))?a1 & 1", re.M), ENDS0 = re.compile(@"^return(?: \(s8\)a0| a0)?;$");
        /// <summary>the names of the parameters behind the first</summary>
        Lst<string> others() => par.Cut(1).Select(q => NAME.findall(q)[-1]).ToLst();
        /// <summary>constructor or destructor: bases and members of the class at a0</summary>
        // rcobj.py:757
        public Lst<Nd> method(Lst<Nd> L) {
            long i = next(range(L.Count).Where(j => L[j] is Region));
            var (N, own) = nest((Region)L[i], L.Cut(i + 1), "a0", 8);
            copied = on(((Region)L[i]).at) && rcdtor.on("copied");
            var Q = N[0].Item2; bool hit = N[0].Item3;
            var K = Q.Where(q => !(q.line && ENDS.Is(q.h))).ToLst();
            if (K.Count > 0 && !any(N, x => x.Item3) && Q.Count > 0 && Q[-1] is { line: true, h: "return (s8)a0;" or "return a0;" } && !DELETES.Has(flat(K))) return inner(L, i, K);
            if (K.Count > 0 && (par.Count > 1 || hit && K.Count > 1 || any(Q, q => q.line && q.h.StartsWith("return ")) && !(hit && K.Count == 1))) return @explicit(L, i, "a0", 8);
            if (K.Count > 0 || any(N, x => x.Item3)) return destructor(N, own, L.Cut(null, i));
            if (L.Count > 0 && L[-1].line && ENDS0.Is(L[-1].h)) L = L.Cut(null, -1);
            (var M, var init, var kp, var args, own) = klass("rt_fn", L, "a0", 8, "");
            foreach (var (_, v) in zip(kp, args)) if (!others().Contains(v)) throw new Fail("a local in front of the bases");
            if (copied) {                                     // expanded one level down, as a member
                var (bp, ba, tx) = body(write(own), "a0", 0, "");
                if (bp.Count == 0) {
                    n += 1;
                    string c = $"B{n}";
                    structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s } };", c, " ".Join(M), c, ", ".Join(kp), init.Count > 0 ? " : " + ", ".Join(init) : "", tx));
                    structs.Add(F("struct rt_fn { %s m0; rt_fn(%s); };", c, ", ".Join(par.Cut(1))));
                    sig = F("rt_fn::rt_fn(%s) : m0(%s)", ", ".Join(par.Cut(1)), ", ".Join(args));
                    return [];
                }
            }
            own = write(own);
            structs.Add(F("struct rt_fn { %s rt_fn(%s); };", " ".Join(M), ", ".Join(par.Cut(1))));
            sig = F("rt_fn::rt_fn(%s)%s", ", ".Join(par.Cut(1)), init.Count > 0 ? " : " + ", ".Join(init) : "");
            return own.Select(me).ToLst();
        }

        /// <summary>does the cleanup code read a copy of `this` and not the parameter?  BuildArgMap 100b9e10 and ExamineInlinee 100bb180: the parameter of an expanded function is replaced by its argument when that is a
        /// variable (`this` as the address of a base class at offset 0), any number of times, but an expression (`&this->member`) only when it is read once; else the expanded function gets a variable of its own.
        /// The copy is stored behind the prologue, the parameter in front of it (MdmAdjustRegParams 1015d430): the member is a class whose constructor or destructor was expanded, the parameter a base class</summary>
        bool copied;
        /// <summary>the class c at the parameter p, as the object of a call that is expanded: a member of a class around it where the cleanup code reads a copy of the parameter (see copied)</summary>
        public string through(string c, string p, Region r) {
            if (!rcdtor.on("copied") || !on(r.at) || re.match(@"^a\d+$", p) is null) return $"(({c}*){p})->";
            structs.Add(F("struct W%s { %s m0; W%s(); ~W%s(); };", c, c, c, c));
            return $"((W{c}*){p})->m0.";
        }
        /// <summary>a constructor whose state ends early: that of a base with a constructor of its own, expanded here; the state of
        /// the finished base covers only code that cannot throw, and the tables do not keep it</summary>
        // rcobj.py:781
        public Lst<Nd> inner(Lst<Nd> L, long i, Lst<Nd> K) {
            n += 1;
            string c = $"B{n}";
            var (M, init, kp, args, own) = klass(c, L.Cut(null, i + 1), "a0", 8, K);
            var (bp, ba, tx) = body(write(own), "a0", 0, K);
            foreach (var (x, v) in zip(bp, ba))
                if (!args.Contains(v)) {
                    args.Add(v);
                    kp.Add(x);
                }
            foreach (string v in args) if (!others().Contains(v)) throw new Fail("a local in front of the bases");
            structs.Add(F("struct %s { %s __forceinline %s(%s)%s { %s } };", c, " ".Join(M), c, ", ".Join(kp), init.Count > 0 ? " : " + ", ".Join(init) : "", tx));
            string f = copied || !rcdtor.on("based") ? "m0" : c;
            structs.Add(F(f == "m0" ? "struct rt_fn { %s m0; rt_fn(%s); };" : "struct rt_fn : %s { rt_fn(%s); };", c, ", ".Join(par.Cut(1))));
            sig = F("rt_fn::rt_fn(%s) : %s(%s)", ", ".Join(par.Cut(1)), f, ", ".Join(args));
            return write(K).Select(me).ToLst();
        }

        static readonly Rx FIRST = re.compile(@"^\((?:s8|P)\)([av]\d+)\b");
        /// <summary>the variable whose object the cleanup of the region L[i] destroys</summary>
        // rcobj.py:801
        public string pointer(Lst<Nd> L, long i) {
            var r = (Region)L[i];
            var s = S[r.k];
            if (on(r.at)) return based(L, i);
            string? v = _named.TryGet(new Id(s), out string own) ? own : frame.Items.Where(x => x.v.Item1 == s.cell).Select(x => x.k).FirstOrDefault();
            if (v is not null)                                // a copy kept for the cleanup alone
                foreach (long j in range(i - 1, -1, -1)) {
                    var g = L[j].line ? re.match($@"^{v} = (?:\((?:s8|P)\))?([av]\d+);$", L[j].h) : null;
                    if (g is not null) {
                        L[j] = new Nd("");
                        used.Update(decl.Where(z => re.search($@"\b{v};$", z) is not null));
                        return g.g(1);
                    }
                }
            if ((s.cell == 8 || s.cell == 16 || s.cell == 24 || s.cell == 32) && type.Has($"a{(long)s.cell / 8 - 1}")) return $"a{(long)s.cell / 8 - 1}";
            var m = i + 1 < L.Count && L[i + 1].line ? CALL.match(L[i + 1].h) : null;
            var q = m is not null && on(m[4]) ? FIRST.match(arguments(m.g(4))[0]) : null;
            if (q is null) throw new Fail("pointer of a destructor");
            return q.g(1);
        }

        /// <summary>a destructor expanded in another function: `((T*)p)->~T();` (deleting destructors)</summary>
        // rcobj.py:823
        public Lst<Nd> @explicit(Lst<Nd> L, long i, string var, Val cell) {
            var r0 = (Region)L[i];
            var (N, own) = nest(r0, L.Cut(i + 1), var, cell);
            var rest = N[0].Item2;
            if (N[0].Item3) {                                 // behind the destructor's call: the caller's code
                N[0] = (N[0].Item1, rest.Cut(null, 1), true);
                rest = rest.Cut(1);
            }
            else {
                long? z = rcdtor.on("built") ? spot(rest, var, S[N[0].Item1]) : null;
                bool found = false;
                foreach (long k in on(z) ? range(z!.Value, z.Value + 1) : range(1, rest.Count + 1)) {
                    Lst<string> kp;
                    try { kp = body(write(again(rest.Cut(null, k), var)), var, S[N[0].Item1].add, rest.Cut(k)).Item1; }
                    catch (Fail) { continue; }
                    if (kp.Count == 0) {
                        N[0] = (N[0].Item1, rest.Cut(null, k), false);
                        rest = rest.Cut(k);
                        found = true;
                        break;
                    }
                }
                if (!found) throw new Fail("destructor in the main path");
            }
            var M = bases(N, var);
            var (p, _, tx) = body(write(own), var, 0, rest);
            if (p.Count > 0) throw new Fail("value for a destructor");
            n += 1;
            string c = $"T{n}";
            structs.Add($"{outer(c, M)} __forceinline ~{c}() {{ {tx} }} }};");
            return write(L.Cut(null, i)) + [new Nd($"{through(c, var, r0)}~{c}();")] + write(rest);
        }

        // rcobj.py:852
        public Nd me(Nd n) {
            if (n.line) return new Nd(@this(n.h, "a0", 0));
            if (n.block) return new Nd(@this(n.h, "a0", 0), n.b!.Select(me).ToLst(), n.e is null ? null : n.e.Select(me).ToLst(), @this(n.z!, "a0", 0));
            throw new Fail("state inside");
        }

        /// <summary>is it the line `return;`</summary>
        static bool ends(Nd q) => q is { line: true, h: "return;" };
        /// <summary>the bases and members a destructor destroys</summary>
        // rcobj.py:860
        public Lst<string> bases(Lst<(long, Lst<Nd>, bool)> N, string var) {
            Lst<string> M = []; long at = 0;
            var K = N.Select(x => (S[x.Item1], x.Item2, x.Item3)).ToLst();
            foreach (var (j, (s, Q, hit)) in enumerate(K)) {
                long z = j + 1 < K.Count ? K[j + 1].Item1.add - s.add : 8;
                if (s.add < at || z <= 0) throw new Fail("bases out of order");
                string d;
                if (hit) {
                    if (any(Q.Cut(1), q => !ends(q))) throw new Fail("code behind a destructor");
                    d = dtor(s);
                }
                else {
                    (var p, _, d) = body(write(again(Q.Where(q => !ends(q)).ToLst(), var)), var, s.add, "");
                    if (p.Count > 0) throw new Fail("value for a destructor");
                }
                n += 1;
                string c = $"S{n}_FUN_{s.call!.Cut(2)}";
                structs.Add(F("struct %s { char b[%d]; __forceinline ~%s() { %s } };", c, z, c, d));
                if (s.add > at) M.Add($"char p{j}[{s.add - at}];");
                M.Add(j == 0 && s.add == 0 && !hit && shared(s, Q) ? $": {c}" : $"{c} m{j};");
                at = s.add + z;
            }
            return M;
        }

        /// <summary>the expanded destructor of a part at offset 0 has no `this` of its own: the cleanup code inside of it reads the same cell as the one around it.  Then the part is a base class: its address
        /// is `this` itself, a plain variable, which takes the parameter's place (BuildArgMap 100b9e10, ExamineInlinee 100bb180); the address of a member is an expression and gets a variable</summary>
        bool shared(State s, Lst<Nd> Q) {
            if (!rcdtor.on("basedt")) return false;
            Region? r = null;
            foreach (var q in Q) if (q is Region x && S[x.k].kind == "ptr") { r = x; break; }
            return r is not null && !r.anew && S[r.k].cell == s.cell;                 // stored a second time: a variable of its own that shares the cell
        }

        /// <summary>the head of a class with the parts M; a part `: C` is its base class</summary>
        static string outer(string c, Lst<string> M) => M.Count > 0 && M[0].StartsWith(": ") ? $"struct {c} {M[0]} {{ {" ".Join(M.Cut(1))}" : $"struct {c} {{ {" ".Join(M)}";

        /// <summary>is a variable other than the object me named in both lists</summary>
        bool shares(Lst<Nd> A, Lst<Nd> B, string me) { var N = set(NAME.findall(flat(B))); return any(NAME.findall(flat(A)), v => v != me && N.Has(v)); }
        /// <summary>a destructor: front = the statements in front of the first state, own = those inside it.  The front end stores the address of the virtual table before it enters the state of the bases and members;
        /// written by hand in the body that store comes behind the state's beginning, with the same bytes and another table "place in the code -> state".  So the front stays in the function, and the rest is the
        /// destructor of a class of its own, expanded behind it (option RCOBJ_front); a value of the front that the rest reads keeps the old form.  Not verified in the code: shown on probes with known
        /// source (rc_passes 102.30); the front end is decompiled (docs frontend.md), the routines that place the state (candidates DestroyBaseClasses 10067b60, the state stack and unwind 100cdac0) are not read</summary>
        // rcobj.py:886
        public Lst<Nd> destructor(Lst<(long, Lst<Nd>, bool)> N, Lst<Nd> own, Lst<Nd> front) {
            var M = bases(N, "a0");
            if (!copied && rcdtor.on("front") && any(front, q => !q.line || q.h != "") && !shares(front, own, "a0")) {
                try {
                    return attempt(() => {
                        var own2 = own.Copy(); while (own2.Count > 0 && ends(own2[-1])) own2.Pop();
                        var (p, _, tx) = body(write(own2), "a0", 0, "");
                        if (p.Count > 0) throw new Fail("value for a destructor");
                        n += 1; string c = $"T{n}";
                        structs.Add($"{outer(c, M)} __forceinline ~{c}() {{ {tx} }} }};"); structs.Add("struct rt_fn { char b[8]; ~rt_fn(); };");
                        var R = write(front.Copy()).Select(me).ToLst() + [new Nd($"(({c}*)(s8)this)->{c}::~{c}();")];
                        sig = "rt_fn::~rt_fn()"; return R;
                    });
                }
                catch (Fail) { }                              // the old form
            }
            own = front + own;
            while (own.Count > 0 && ends(own[-1])) own.Pop();           // behind the join, as before the rule (RCOBJ_front=0 gives the old form exactly)
            if (copied) {
                var (p, _, tx) = body(write(own), "a0", 0, "");
                if (p.Count == 0) {
                    n += 1;
                    structs.Add($"{outer($"B{n}", M)} __forceinline ~B{n}() {{ {tx} }} }};");
                    structs.Add(F("struct rt_fn { B%d m0; ~rt_fn(); };", n));
                    sig = "rt_fn::~rt_fn()";
                    return [];
                }
            }
            structs.Add($"{outer("rt_fn", M)} ~rt_fn(); }};");
            sig = "rt_fn::~rt_fn()";
            return write(own).Select(me).ToLst();
        }

        static readonly Rx PLACE = re.compile(@"^return (?:\(s8\))?a([01]);$"), MADE = re.compile(@"^((?:x\d+_)?FUN_[0-9a-f]+)\((.*)\);$");
        /// <summary>an object returned by value: a0 (a1 for a member function) is the place the caller gives for it.  The cleanup code,
        /// or the flag kept for it (set to 0 at the start and never read), shows that the class has a destructor</summary>
        // rcobj.py:894
        public Lst<Nd> returned(Lst<Nd> L) {
            long i = next(range(L.Count).Where(j => L[j] is Region g && S[g.k].kind == "returned"), -1);
            State? s = null;
            if (i >= 0) {
                var r = (Region)L[i];
                s = S[r.k];
                L = L.Cut(null, i) + r.L + L.Cut(i + 1);
            }
            else i = L.Count - 1;
            var m = L.Count > 0 && L[-1].line ? PLACE.match(L[-1].h) : null;
            if (m is null || flat(L.Cut(null, -1)).Contains("return") || int64(m.g(1)) >= par.Count) throw new Fail("other returns");
            long K = int64(m.g(1));
            string v = $"a{K}";
            var q = i != 0 && L[i - 1].line ? MADE.match(L[i - 1].h) : null;
            Lst<string> A = q is not null ? arguments(q.g(2)) : [], args;
            n += 1;
            string c = $"R{n}" + (s is not null ? "_D" + s.call!.Cut(2) : ""), ctor;
            string? d = s is not null ? dtor(s) : null;
            long b;
            if (q is not null && A.Count > 0 && (A[0] == "(s8)" + v || A[0] == v)) {
                var P = @params(q.g(1));
                if (P is null || P.Count != A.Count) throw new Fail("constructor's prototype");
                (c, args, b) = ($"{c}_{q[1]}", A.Cut(1), i - 1);
                ctor = F("%s(%s);", c, ", ".Join(P.Cut(1)));
            }
            else {
                b = i;
                while (b != 0 && L[b - 1].line &&
                       re.match($@"^\*\(\w+\*\)(?:\(s8\){v}|\(\(s8\){v} \+ \d+i64\)) = |^(?:x\d+_)?FUN_[0-9a-f]+\(\(s8\){v}[,) ]", L[b - 1].h) is not null) b -= 1;
                if (b == i) throw new Fail("constructor of the result");
                (var p, args, var tx) = body(L.Cut(b, i), v, 0, L.Cut(null, b) + L.Cut(i, -1));
                ctor = F("__forceinline %s(%s) { %s }", c, ", ".Join(p), tx);
            }
            structs.Add(F("struct %s { char b[16]; %s %s };", c, ctor, on(d) ? F("__forceinline ~%s() { %s }", c, d) : $"~{c}();"));
            var rest = L.Cut(i, -1);
            if (re.search($@"\b{v}\b", flat(L.Cut(null, b))) is not null) throw new Fail("result used before its constructor");
            var others = enumerate(par).Where(x => x.i != K).Select(x => x.x).ToLst();
            var @out = write(L.Cut(null, b));
            if (rest.Count == 0) @out.Add(new Nd(F("return %s(%s);", c, ", ".Join(args))));
            else {
                var lines = rcalt.lines(plain(write(rest))).Select(x => re.sub($@"\(s8\){v}\b|\b{v}\b", "(s8)&r0", x)).ToLst();
                @out.Add(new Nd(F("%s r0%s;", c, args.Count > 0 ? "(" + ", ".Join(args) + ")" : "")));
                @out.Extend(rcalt.parse(lines) + [new Nd("return r0;")]);
            }
            if (K != 0) {
                structs.Add(F("struct T_ { %s rt_fn(%s); };", c, ", ".Join(others.Cut(1))));
                sig = F("%s T_::rt_fn(%s)", c, ", ".Join(others.Cut(1)));
                return @out.Select(me).ToLst();
            }
            sig = F("%s rt_fn(%s)", c, ", ".Join(others));
            return @out;
        }

        static readonly Rx INNER = re.compile(@"(?:^|[ ;{(\n])[\w<>&*]+ $");
        // rcobj.py:947
        public string text() {
            var L = plain(whole());
            if (rcdtor.on("nested")) L = nested(L);
            if (@void && sig is null) (L, ret) = (rcdtor.voided(L), "void");
            var B = rcalt.lines(L);
            if (any(B, x => MARK.Is(x))) throw new Fail("mark left");
            string tx = "\n".Join(B);
            var D = decl.Where(d => !used.Has(d) || re.search($@"\b{NAME.findall(d)[-1]}\b", tx) is not null &&
                                                    re.search($@"(?m)(?:^|[ ;{{(])[\w<>]+ {NAME.findall(d)[-1]}(?:;| = |\()", tx) is null).ToLst();
            foreach (string d in decl) {                      // declared in an inner block: is that the first place it stands at?
                string v = NAME.findall(d)[-1];
                var m = !D.Contains(d) ? re.search($@"\b{v}\b", tx) : null;
                if (m is not null && !INNER.Has(tx.Cut(max(0, m.start() - 60), m.start()))) throw new Fail("object used outside of its scope");
            }
            foreach (string v in _shared) (D, B) = inblock(D, B, v);
            var head = this.head.Where(h => !MARKS.Is(h)).ToLst();
            string s = on(sig) ? sig! : F("extern \"C\" %s rt_fn(%s)", ret, ", ".Join(par));
            if (ghosts) head.Add("void g1_(); static __forceinline bool g0_() { return false; }");
            string all = "\n".Join(head + structs + [s, "{"] + (D + B).Select(x => "    " + x).ToLst() + ["}"]) + "\n";
            return rcdtor.on("qualified") ? DIRECT.sub(m => $"{m.g(1)}{m.g(2)}::~{m.g(2)}()", all) : all;
        }
        /// <summary>`p->~T()` goes through the scalar deleting destructor of T with the flag 0 (`xor edx, edx`), a function of the compiler's own that is not __forceinline: it is expanded only while it is small,
        /// and with several bases and members it is not (InlineCandidate, ch. 04).  `p->T::~T()` calls the destructor itself (probe: runs/low/claude/hE/d0.txt, d1.txt: 38 rows and 0; front end, not verified in
        /// the code).  Option RCOBJ_qualified</summary>
        static readonly Rx DIRECT = re.compile(@"(->|\.)~(\w+)\(\)");
    }

    static readonly Rx INSIDE = re.compile(@"\((?:x\d+_)?FUN_e[0-9a-f]{3}\((?:[^()]|\([^()]*\))*\), ");
    /// <summary>a mark in the middle or at the end of a comma list (the lifter puts a loop condition's statements into one: ct.cpp ct5, ct11)</summary>
    static readonly Rx MIDDLE = re.compile(@", (?:x\d+_)?FUN_e[0-9a-f]{3}\((?:[^()]|\([^()]*\))*\)(?=[,)])");
    /// <summary>the text without marks</summary>
    // rcobj.py:969
    public static string flat(string text) {
        Lst<string> @out = [];
        foreach (string x in text.SplitBy("\n")) {
            if (MARKS.Is(x.Strip())) continue;
            @out.Add(MIDDLE.sub("", INSIDE.sub("(", x)));
        }
        return "\n".Join(@out);
    }

    /// <summary>{function: why its text has no objects, None when it has them}</summary>
    public static readonly Dict<long, string?> WHY = new();

    public static readonly Lst<string> CALLS = ["destructor in the main path", "value for a destructor", "bases out of order"];
    static readonly Lst<string> VALUES = ["value set in an expanded body", "value of new", "value of the call that builds an object", "values of a temporary's scope"];

    /// <summary>another function in the place of raised (scripts/ehtry), None: raised itself</summary>
    public static Func<string, long, string>? RAISED;

    /// <summary>the text with the objects of the exception tables; the flat text without marks where that is not possible</summary>
    // rcobj.py:986
    public static string raised(string text, long va) => RAISED is not null ? RAISED(text, va) : imported(written(text, va));
    static string written(string text, long va) {
        text = dotted(text, va);
        var p = rceh.parent(va);
        va = p is null ? va : p.Value.Item1;                  // a piece is written by its parent's text
        string? t = rceh.thunk(va);
        if (on(t)) return t!;
        var x = rceh.info(va);
        if (x is null && !text.Contains("\n// result\n")) return text;
        if (x is not null && !FOLDED && rcdtor.on("array")) {
            Dict<string, (string, string)> back = new();
            if (folded(text, x, va, back) is { } f0) {
                FOLDED = true;
                try { return unfolded(raised(f0, va), back); }
                finally { FOLDED = false; }
            }
        }
        if (split(text) is not { } w) return text;
        try {
            string r = rcscope.classes(new Raise(va, x, w).text(), va);
            WHY[va] = null;
            return r;
        }
        catch (Fail e) {
            if (env("RCOBJ_SAY") == "1") print("raised: no objects: " + e.Message);
            WHY[va] = e.Message; var f1 = e; var w1 = w;
            for (int go = 0; go < 6 && f1.name is not null && rcdtor.on("reread") && reread(w1, f1.name) is { } w3; go++) {
                w1 = w3;
                try {
                    string r = rcscope.classes(new Raise(va, x, w1).text(), va);
                    WHY[va] = null;
                    return r;
                }
                catch (Fail g) { f1 = g; WHY[va] = e.Message + "; read again: " + g.Message; }
                catch (Exception g) when (g is not SystemExit) { break; }
            }
            if (rcdtor.on("param") && x is not null && any(x.states.Select(s => new State(s.to, s.act, rceh.depth(va))), q => q.kind == "ptr" && q.cell == 8 && q.to == -1)) {
                try {
                    string r = rcscope.classes(new Raise(va, x, w, true).text(), va);
                    WHY[va] = null;
                    return r;
                }
                catch (Exception f) when (f is not SystemExit) { }
            }
        }
        catch (Exception e) when (e is not SystemExit) {      // the flat text is always there
            if (on(env("RCOBJ_stop"))) throw;
            if (env("RCOBJ_SAY") == "1") print("raised: error: " + errname(e) + " " + e.Message.Cut(null, 160));
            WHY[va] = F("error: %s %s", errname(e), e.Message.Cut(null, 60));
        }
        string? why = WHY[va];
        if (why!.StartsWith("value set in an expanded body", StringComparison.Ordinal) && rcdtor.on("placeagain") && places(w) is { } w2) {
            try {
                string r = rcscope.classes(new Raise(va, x, w2).text(), va);
                WHY[va] = null;
                return r;
            }
            catch (Exception e) when (e is not SystemExit) { WHY[va] = why + "; sums again: " + e.Message.Cut(null, 60); }
        }
        var v = rcdtor.on("novalue") && (VALUES + CALLS).Contains(why!) ? rcscope.novalue(w, CALLS.Contains(why!)) : (Parts?)null;
        if (v is not null) {                                  // what the return gives back is set inside: a function without a value
            try {
                string r = rcscope.classes(new Raise(va, x, v.Value).text(), va);
                WHY[va] = null;
                return r;
            }
            catch (Exception e) when (e is not SystemExit) { }
        }
        if (rcdtor.on("still") && !Raise.STILL_OFF && x is not null) {      // the same without the calls that were folded away
            Raise.STILL_OFF = true;
            try { return raised(text, va); }
            finally { Raise.STILL_OFF = false; }
        }
        return flat(text);
    }

    static readonly Rx DOTS = re.compile(@"(?m)^(extern ""C"" .*\brt_fn\()(.*)\)$"), HOMES = re.compile(@"^mov [dq]word ptr \[rsp(?: \+ (0x[0-9a-f]+|\d+))?\], (rcx|rdx|r8|r9|ecx|edx|r8d|r9d)$"),
        PUSHED = re.compile(@"^(?:push \w+|sub rsp, (0x[0-9a-f]+|\d+)|mov qword ptr \[rsp(?: \+ (?:0x[0-9a-f]+|\d+))?\], \w+)$"), HOMELEA = re.compile(@"^lea \w+, \[rsp \+ (0x[0-9a-f]+|\d+)\]$");
    static readonly Lst<Lst<string>> ARG = [["rcx", "ecx"], ["rdx", "edx"], ["r8", "r8d"], ["r9", "r9d"]];
    /// <summary>a function with `...` that takes the address of its list: the entry stores the last named parameter (its address is taken: va_start) and all register arguments behind it into their
    /// home cells, and the address of the cell behind the last named one is used (probes A11.cpp v1 to v7).  The text of the lifter has a parameter of its own, or a variable, for that cell: it
    /// becomes `(PC)&aK + 8` and the parameters behind aK become `...`.  Not when anything else reads one of these cells by name (option RCOBJ_dots)</summary>
    static string dotted(string text, long va) {
        if (!rcdtor.on("dots") || DOTS.search(text) is not { } g || g.g(2).Contains("...")) return text;
        if (rctruth.size_of(hex(va)) is not long size) return text;
        long sp = 0; bool front = true, lea = false; Set<long> home = [];
        foreach (var r in rccmp.game(va, min(size, 600))) {
            string t = str(r).Words(1)[1].Strip();
            if (front && HOMES.match(t) is { } h) {
                long i = range(4).First(i => ARG[i].Contains(h.g(2)));
                if (int64(h[1] ?? "0", 0) - sp == 8 * (i + 1)) home.Add(i);
                continue;
            }
            if (front && PUSHED.match(t) is { } p) { sp += t.StartsWith("push") ? 8 : p[1] is { } z ? int64(z, 0) : 0; continue; }
            if (home.Count == 0) return text;
            front = false;
            if (HOMELEA.match(t) is { } l && int64(l.g(1), 0) - sp == 8 * (home.Min() + 2)) { lea = true; break; }
        }
        if (home.Count == 0 || !lea) return text;
        long k = home.Min(); var par = g.g(2).SplitBy(", ").ToLst();
        if (home.Count != 4 - k || par.Count <= k || par.Count > 4) return text;
        string body = text.Cut(g.end()), head = text.Cut(null, g.start());
        body = re.sub(@"(?m)^\s*(a\d) = \1;\n", m => int64(m.g(1).Cut(1)) >= k ? "" : m[0]!, body);
        string? list = k < 3 ? $"a{k + 1}" : re.findall(@"(?m)^\s*s8 (v\d+);$", body).Where(v => re.findall($@"\b{v}\b", body).Count == re.findall($@"&{v}\b", body).Count + 1).ToLst() is { Count: 1 } V ? V[0] : null;
        if (list is null || re.search($@"&{list}\b", body) is null) return text;
        if (re.search($@"&a{k}\b", body) is not null) return text;           // its address is used for itself: two parameters handed on by reference look the same
        foreach (long i in range(k + 1, 4)) if (re.findall($@"\ba{i}\b", body).Count != ($"a{i}" == list ? re.findall($@"\(s8\)&a{i}\b", body).Count : 0)) return text;
        if (k == 3) body = re.sub($@"(?m)^\s*s8 {list};\n", "", body);
        body = re.sub($@"\(s8\)&{list}\b", $"(s8)((PC)&a{k} + 8)", body);
        return $"{head}{g[1]}{", ".Join(par.Cut(null, k + 1))}, ...){body}";
    }

    static readonly Rx OFPAR = re.compile(@"^(?:\(\w+\))*\(?(?:\(\w+\))*(a\d+)(?: \+ \d+i64)?\)?$");
    static readonly Rx KONST = re.compile(@"^(?:\(\w+\))*-?(?:\d+(?:u?i64)?|\d+\.\d*f?)$");
    /// <summary>a value the body of an expanded constructor (or a member's) worked out and the code behind it uses as well, although nothing hands it over: the code behind read the member the value was
    /// stored in (VNF_AvailableMemory takes the stored value for the load), or it has the same constant (one value number for both).  So behind the mark where the body ends the variable is
    /// read from the member again, or set again.  Null: neither (option RCOBJ_reread)</summary>
    static Parts? reread(Parts w, string v) {
        var (h, r, par, decl, B) = w; var word = re.compile($@"\b{v}\b"); var set = re.compile($@"^{v} = (.*);$");
        string? d0 = decl.FirstOrDefault(y => re.search($@"\b{v};$", y) is not null); if (d0 is null) return null;
        long at(long i) { long d = 0; for (int k = 0; k < i; k++) d += (B[k].EndsWith("{") ? 1 : 0) - (B[k].StartsWith("}") ? 1 : 0); return d; }
        bool under(long a, long b, long d) { long e = at(a); for (int k = (int)a; k < b; k++) { if (B[k].StartsWith("}")) e--; if (e < d) return false; if (B[k].EndsWith("{")) e++; } return true; }
        long def = next(range(B.Count).Where(i => set.Is(B[i])), -1); if (def < 0) return null;
        long first = next(range(def + 1, B.Count).Where(i => MARK.Is(B[i])), -1); if (first < 0) return null;
        long use = next(range(first + 1, B.Count).Where(i => word.search(B[i]) is not null), -1); if (use < 0) return null;
        long m = use - 1; while (m > first && !MARK.Is(B[m])) m--;
        long last = max(range(B.Count).Where(i => word.search(B[i]) is not null));
        if (B.Any(y => re.search($@"&{v}\b", y) is not null) || !under(def, m, at(def)) || !under(m, last, at(m))) return null;
        long now = max(range(m).Where(i => set.Is(B[i])));
        string x = set.match(B[now])!.g(1); string? again = KONST.Is(x) && at(now) == at(def) ? x : null;
        // a copy of a parameter nobody sets (the conversion of an argument in front of the first base's constructor): the parameter itself is still there
        if (again is null && at(now) == at(def) && OFPAR.match(x) is { } pa && !B.Any(y => re.search($@"&{pa.g(1)}\b|^{pa.g(1)}(?:\.\w+)* = ", y) is not null)) again = x;
        if (again is null && now == def)
            foreach (long i in range(def + 1, m)) {
                if (re.match($@"^(\*\((\w+)\*\)(.*)) = ((?:\(\w+\))*){v};$", B[i]) is not { } g || at(i) != at(def)) continue;
                string a = g.g(1);
                if (range(i + 1, m).Any(k => B[k].StartsWith(a + " = ")) || NAME.findall(g.g(3)).Any(q => range(def, m).Any(k => re.match($@"^{q} = ", B[k]) is not null))) continue;
                again = decl.Contains($"P {v};") ? $"(P){a}" : a;
            }
        if (again is null) return null;
        long top = max((h + decl + B + par).SelectMany(y => re.findall(@"\bv(\d+)\b", y)).Select(q => int64(q)).Append(0)); string n = $"v{top + 1}";
        B = B.Cut(null, m + 1) + new Lst<string> { $"{n} = {again};" } + B.Cut(m + 1).Select(y => word.sub(n, y)).ToLst();
        return new Parts(h, r, par, decl + new Lst<string> { re.sub($@"\b{v};$", n + ";", d0) }, B);
    }

    static readonly Rx PLACE = re.compile(@"^\s*(v\d+) = (?:\(P\))?\(?(\(s8\)a\d+ \+ \d+i64)\)?;$");
    /// <summary>`v = this + 8` made in the body of an expanded constructor and used behind it as well: each expanded body (and the function itself) worked the address of the member out for itself, the
    /// value table made one value of the equal sums (HshFindEntry 100a1f20, asked by the sweeps of GlobalOptimize).  So the sum is written at each use again.  Only sums of a parameter nobody sets
    /// and a constant.  Null: no such variable (option RCOBJ_placeagain)</summary>
    static Parts? places(Parts w) {
        var (h, r, par, decl, B) = w;
        string tx = "\n".Join(B); bool any = false;
        foreach (string ln in B.ToLst()) {
            if (PLACE.match(ln) is not { } m) continue;
            string v = m.g(1), e = m.g(2), a = re.search(@"a\d+", e)!.g(0);
            if (re.search($@"&{v}\b|&{a}\b|(?m)^\s*{a}(?:\.\w+)* = ", tx) is not null || re.findall($@"(?m)(?:^|[ (;]){v}(?:\.\w+)* = ", tx).Count != 1) continue;
            B = [.. B.Where(x => x != ln).Select(x => re.sub($@"\b{v}\b", $"({e})", re.sub($@"\(s8\){v}\b", $"({e})", x)))];
            decl = [.. decl.Where(d => re.search($@"\b{v};$", d) is null)];
            tx = "\n".Join(B); any = true;
        }
        return any ? new Parts(h, r, par, decl, B) : null;
    }

    // rcobj.py:1030
    public static void show(string a) {
        long va = int64(a, 16);
        var (T, size, _) = rcread.lifted(a);
        var (_, how, fl, t) = T[0];
        string u = raised(t!, va);
        string? why = WHY.Get(va);
        print(on(why) ? flat(t!) : u);
        var r = rcbatch.run([(0, t!, va, size)], fl!)[0];
        print(a, size, "rows", r.err is null ? r.rows : (long?)null, how, on(why) ? "not raised: " + why : "raised", (r.err ?? "").Cut(null, 300));
        foreach (var (_, g, o) in r.diff.Cut(null, 12)) {
            print("  G", " | ".Join(g.Select(z => str(z).Cut(4))).Cut(null, 240));
            print("  O", " | ".Join(o.Select(z => str(z).Cut(4))).Cut(null, 240));
        }
    }

    public static void main(Lst<string> argv) {
        foreach (string q in argv.Cut(1)) show(q);
    }
}
