/// <summary>The exact comparer: a compiled function (listing + object file of rccl) against the game's bytes.
/// 
/// Both sides are decoded from BYTES with capstone, so listing spellings (`ret 0`, `npad n`, a lock prefix on its own
/// line) cannot count as differences. A row is equal when the instruction bytes are equal outside relocated fields and
/// every relocated field names the same target:
///   - our relocation against FUN_&lt;va> / DAT_&lt;va> (any decoration around it) + addend  ==  the game's target address,
///   - our relocation against a constant the compiler put into the object (float / xmm literal, string)  ==  the same
///     bytes in the game image at the game's target,
///   - a branch inside the function: same mnemonic and the target is the aligned instruction,
///   - a jump table inside the function (`mov ecx, [r13 + rax*4 + table]` with the image base in r13, an optional
///     byte index table in front of it): both sides refer to their own table, the tables have the same number of
///     entries and every entry's target is the aligned instruction. Table bytes are never decoded as instructions.
/// Rows are counted after aligning both instruction lists (difflib on mnemonic + operands with targets blanked): an
/// aligned pair that fails the exact test is 1 row, an unaligned run is max(game rows, our rows). A function matches at
/// 0 rows (which implies the same instruction count).</summary>
public static partial class rccmp {
    public static readonly Cs MD = new(64);
    public const long IMAGE_BASE = 0x140000000;
    public static readonly Rx _RIP = re.compile(@"\[rip(?: [+-] 0x[0-9a-f]+| [+-] \d+)?\]");
    public static readonly Rx _DISP = re.compile(@"\[([^\]]*?)(?: [+-] (?:0x[0-9a-f]+|\d+))?\]");
    public static readonly string[] _LITERAL = ["??_C@", "__real@", "__xmm@", "$SG"];                                // constants the compiler writes into the object
    public static readonly Rx _ADDR = re.compile(@"(?:FUN|DAT|LAB|PTR|VT|STR|thunk)_([0-9a-fA-F]{8,})");

    /// <summary>an instruction list with the jump tables that lie inside the function: tables = {table address: (kind,
    /// entries)}; kind "d": 32-bit entries, each the address of its target instruction (in the address space of the
    /// list's instructions); kind "b": byte entries (indexes into a "d" table)</summary>
    // rccmp.py:39
    public partial class IL : Lst<GI> {
        public Dict<long, (string, Lst<long>)>? tables;
    }

    /// <summary>one instruction of either side</summary>
    // rccmp.py:46
    public partial class GI : IRepr {
        public long addr;
        public Bytes raw = Bytes.Empty;
        public string mn = "", ops = "", key = "";
        public string? kind;
        public long? target;
        /// <summary>(place in the instruction, size, type, symbol, addend)</summary>
        public Lst<(long, long, long, rccoff.Sym?, long)> relocs = [];
        public string? text;
        public long? line;
        public Val src;

        // rccmp.py:50
        public string Repr() => F("%x %s %s", addr, mn, ops);
    }

    // rccmp.py:54
    public static GI _mk(CsInsn i, long lo, long hi) {
        var g = new GI();
        (g.addr, g.raw, g.mn, g.ops) = (i.address, i.bytes, i.mnemonic, i.op_str);
        string key = $"{i.mnemonic} {_RIP.sub("[rip]", i.op_str)}";
        if (i.group(capstone.CS_GRP_JUMP) || i.group(capstone.CS_GRP_CALL)) {
            var o = on(i.operands) ? i.operands[0] : null;
            if (o is not null && o.type == capstone.X86_OP_IMM) {
                g.target = o.imm;
                bool inside = lo <= o.imm && o.imm < hi;
                g.kind = inside && !i.group(capstone.CS_GRP_CALL) ? "jin" : "ext";
                key = $"{i.mnemonic} {(g.kind == "jin" ? "L" : "T")}";
            }
        }
        if (g.kind is null)
            foreach (var o in i.operands)
                if (o.type == capstone.X86_OP_MEM && o.mem.@base == capstone.X86_REG_RIP) {
                    g.kind = "rip";
                    g.target = i.address + i.size + o.mem.disp;
                }
        g.key = key;
        return g;
    }

    /// <summary>(table address, kind) when instruction i reads a jump table that lies inside [lo, hi): a memory operand
    /// `[R + I*4 + D]` (32-bit entries) or `[R + I + D]` (byte entries) whose displacement, taken relative to
    /// `base`, points behind the instruction into the function</summary>
    // rccmp.py:75
    public static (long, string)? _table_ref(CsInsn i, long lo, long hi, long @base) {
        foreach (var o in i.operands) {
            if (o.type != capstone.X86_OP_MEM || o.mem.index == 0 || o.mem.@base is 0 or capstone.X86_REG_RIP || o.mem.disp <= 0) continue;
            long t = @base + o.mem.disp;
            if (!(i.address < t && t < hi && lo <= t)) continue;
            if (o.mem.scale == 4 && o.size == 4) return (t, "d");
            if (o.mem.scale == 1 && o.size == 1) return (t, "b");
        }
        return null;
    }

    // rccmp.py:92
    public static string _tabkey(CsInsn i) => $"{i.mnemonic} {_DISP.sub(m => $"[{m.g(1)} + TAB]", i.op_str, 1)}";

    /// <summary>the game's instructions of [va, va+size): linear decode up to the first jump table inside the function;
    /// the tables are kept as lists of entries (IL.tables), not decoded</summary>
    // rccmp.py:96
    public static IL game(long va, long size) {
        var code = rcpe.image().read(va, size);
        var @out = new IL();
        Dict<long, string> starts = new();
        long end = va + size;
        foreach (var i in MD.disasm(code, va)) {
            if (i.address >= end) break;
            var g = _mk(i, va, va + size);
            var t = _table_ref(i, va, va + size, IMAGE_BASE);
            if (t is not null) {
                starts[t.Value.Item1] = t.Value.Item2;
                end = min(end, t.Value.Item1);
                (g.kind, g.target, g.key) = ("tab", t.Value.Item1, _tabkey(i));
            }
            @out.Add(g);
        }
        Dict<long, (string, Lst<long>)> tabs = new();
        var order = sorted(starts);
        long nmax = 0;
        foreach (var (n, t) in enumerate(order)) {                                                                     // 32-bit tables first: they bound the byte tables
            long lim = n + 1 < order.Count ? order[n + 1] : va + size;
            if (starts[t] != "d") continue;
            Lst<long> ent = [];
            foreach (var k in range(t, lim - 3, 4)) {
                long tgt = IMAGE_BASE + code.U32(k - va);
                if (!(va <= tgt && tgt < end)) break;
                ent.Add(tgt);
            }
            tabs[t] = ("d", ent);
            nmax = max(nmax, ent.Count);
        }
        foreach (var (n, t) in enumerate(order)) {
            long lim = n + 1 < order.Count ? order[n + 1] : va + size;
            if (starts[t] != "b") continue;
            Lst<long> ent = numbers(code.Cut(t - va, lim - va));
            while (on(ent) && ent[-1] >= nmax) ent.Pop();                                                               // padding behind the last table
            tabs[t] = ("b", ent);
        }
        @out.tables = tabs;
        return @out;
    }
    static Lst<long> numbers(Bytes b) => new(b.b.Select(x => (long)x));

    static readonly Rx DATA = re.compile(@"^(DD|DQ|DB|DW)\b");

    /// <summary>our instructions: fn = rccl listing entry ({"ins": [...]}), obj = rccoff.Obj, name = decorated name.
    /// Each relocation is attached to its instruction as (field offset, size, type, symbol, addend).</summary>
    // rccmp.py:140
    public static IL ours(rccl.Func fn, rccoff.Obj? obj, string name, long va = 0) {
        var loc = obj is not null ? obj.func(name) : null;
        Dict<long, (rccoff.Sym?, long)> rel = new();
        rccoff.Sec sec = null!; long @base = 0;
        if (loc is not null) {
            (sec, @base) = loc.Value;
            foreach (var (rva, sidx, rtyp) in sec.relocs) rel[rva - @base] = (obj!.syms.Get(sidx), rtyp);
        }
        var @out = new IL { tables = new() };
        Dict<long, string> starts = new();
        Lst<rccl.Ins> ins = new(fn.ins.Where(x => !DATA.Is(x.text ?? "")));
        long total = on(ins) ? ins[-1].off + ins[-1].raw.Count : 0;
        foreach (var x in ins) {
            long off = x.off;
            foreach (var i in MD.disasm(x.raw, va + off)) {
                var g = _mk(i, va, va + total);
                (g.text, g.line) = (x.text, x.line);
                foreach (var k in range(i.size))
                    if (rel.TryGet(off + k, out var q)) {
                        var (sym, rtyp) = q;
                        long sz = rtyp == 1 ? 8 : 4;
                        long add = (long)g.raw.Cut(k, k + sz).ToInt(signed: true);
                        g.relocs.Add((k, sz, rtyp, sym, add));
                    }
                if (on(g.relocs) && g.kind == "jin") {                                                                  // a relocated branch is never inside
                    g.kind = "ext";
                    g.key = $"{g.mn} T";
                }
                foreach (var (k, sz, rtyp, sym, add) in g.relocs)
                    // an image-relative reference to a label of this function behind its code: a jump table
                    if (rtyp == 3 && sym is not null && loc is not null && sym.sec == sec.index && sym.value + add - @base >= total) {
                        string? kind = null;
                        foreach (var o in i.operands)
                            if (o.type == capstone.X86_OP_MEM && o.mem.index != 0) kind = (o.mem.scale, o.size) == (4, 4) ? "d" : (o.mem.scale, o.size) == (1, 1) ? "b" : null;
                        if (on(kind)) {
                            (g.kind, g.target, g.key) = ("tab", va + sym.value + add - @base, _tabkey(i));
                            starts[g.target.Value] = kind;
                        }
                    }
                if (g.kind != "tab" && any(g.relocs, r => r.Item3 is 11 or 3)) {
                    // SECREL (a TLS offset): the game holds the resolved constant, so align on the resolved text.
                    // ADDR32NB (`[__ImageBase + i*4 + table]`, an array of the program read with an index): the same, the address counted from the image's base
                    var raw = g.raw;
                    foreach (var (k, sz, rtyp, sym, add) in g.relocs) {
                        long? a = rtyp == 11 && sym is not null ? _sym_addr(sym) : null;
                        long? tls = a is not null ? rcpe.image().section_start(a.Value) : null;
                        if (tls is not null) raw = raw.Cut(0, k) + le((Int)(a!.Value + add - tls.Value) & mask(8 * sz), sz) + raw.Cut(k + sz);
                        if (rtyp == 3 && sym is not null && _sym_addr(sym) is long at) raw = raw.Cut(0, k) + le((Int)(at + add - IMAGE_BASE) & mask(8 * sz), sz) + raw.Cut(k + sz);
                    }
                    foreach (var i2 in MD.disasm(raw, g.addr)) {
                        g.key = $"{i2.mnemonic} {_RIP.sub("[rip]", i2.op_str)}";
                        break;
                    }
                }
                @out.Add(g);
                off += i.size;
            }
        }
        if (on(starts)) {
            Dict<long, long> srel = new();
            foreach (var (rva, sidx, rtyp) in sec.relocs) if (rtyp == 3) srel[rva] = sidx;
            var order = sorted(starts);
            foreach (var (n, t) in enumerate(order)) {
                long o0 = t - va + @base;                                                                              // section offset of the table
                long lim = n + 1 < order.Count ? order[n + 1] - va + @base : sec.data.Count;
                Lst<long> ent = [];
                if (starts[t] == "d") {
                    long k = o0;
                    while (k + 4 <= lim && srel.Has(k)) {
                        var s2 = obj!.syms.Get(srel[k]);
                        if (s2 is null || s2.sec != sec.index) break;
                        ent.Add(va + s2.value + sec.data.I32(k) - @base);
                        k += 4;
                    }
                } else ent = numbers(sec.data.Cut(o0, lim));
                @out.tables[t] = (starts[t], ent);
            }
        }
        return @out;
    }

    public static Dict<string, long>? _KIT;

    /// <summary>the kit's shared symbols: decorated name -> game address (real-named functions, statics, import slots,
    /// _tls_index).  A draft written with the kit headers refers to those by name, not as FUN_/DAT_.</summary>
    // rccmp.py:217
    public static Dict<string, long> kit_symbols() {
        if (rcpe.EXT is { } x) {
            if (x.nameless) { x.nameless = false; foreach (var (n, a) in rcpe.runtime().Items) if (!x.symbols.Has(n)) x.symbols[n] = a; }
            return x.symbols;
        }
        if (_KIT is null) {
            string p = path(rcpath.ROOT, "local", "f4check", "f4decomp_symbols.json");
            try {
                _KIT = new(Json.obj(p).Sub("symbols").Items.Select(e => (e.k, int64((string)e.v, 16))));
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException || isValue(e) || isKey(e)) {
                _KIT = new();
            }
        }
        return _KIT;
    }

    public static readonly Dict<string, Rx> _ROLE = new([("1", re.compile(@"_D([0-9a-f]{8,})")), ("3", re.compile(@"_X([0-9a-f]{8,})"))]);

    // rccmp.py:236
    public static long? _sym_addr(rccoff.Sym sym) {
        M? m;
        string nm = sym.name.StartsWith("__imp_??") ? sym.name.Cut(6) : sym.name;                                         // an imported destructor: the address is that of its slot
        if (nm.Cut(0, 2) == "??" && _ROLE.TryGet(nm.Cut(2, 3), out var role)) {                              // a class of rcobj: .._FUN_<constructor>_D<destructor>_X<delete>
            m = role.search(nm.Split('@')[0]);
            if (m is not null) return int64(m.g(1), 16);
        }
        m = _ADDR.search(sym.name);
        if (m is not null) return int64(m.g(1), 16);
        if (sym.name == "__ImageBase") return IMAGE_BASE;
        return kit_symbols().TryGet(sym.name, out long a) ? a : null;
    }

    // rccmp.py:249
    public static Int? _game_target(GI g, long k, long sz, long rtyp) {
        var v = g.raw.Cut(k, k + sz).ToInt(signed: true);
        if (rtyp == 1) return v & mask(64);                                                                            // ADDR64
        if (rtyp == 2) return v & 0xffffffff;                                                                          // ADDR32
        if (rtyp == 3) return IMAGE_BASE + (v & 0xffffffff);                                                           // ADDR32NB
        if (4 <= rtyp && rtyp <= 9) return (g.addr + g.raw.Count + v) & mask(64);                                      // REL32 .. REL32_5: relative to the instruction end
        return null;
    }

    /// <summary>exact test of one aligned pair, branches inside the function excepted (done by the caller)</summary>
    // rccmp.py:262
    public static bool _pair(GI g, GI o, rccoff.Obj? obj, long gva, long ova) {
        if (!on(o.relocs)) return g.raw == o.raw;
        if (g.raw.Count != o.raw.Count) return false;
        var covered = new bool[g.raw.Count];
        foreach (var (k, sz, rtyp, sym, add) in o.relocs) {
            foreach (var j in range(k, k + sz)) covered[j] = true;
            var gt = _game_target(g, k, sz, rtyp);
            long? a;
            if (rtyp == 11 && sym is not null) {                                                                       // SECREL: offset inside the symbol's section (TLS)
                a = _sym_addr(sym);
                long? @base = a is not null ? rcpe.image().section_start(a.Value) : null;
                if (@base is null || (long)g.raw.Cut(k, k + sz).ToInt() != a!.Value + add - @base.Value) return false;
                continue;
            }
            if (gt is null || sym is null) return false;
            if (obj is not null && (sym.name.StartsWith("?$S", "??__F") || sym.name == "atexit" && _sym_addr(sym) is null)) {                                            // the guard of local statics and their exit functions: one name, one address
                if (obj.bound.TryGet(sym.name, out var at0)) { if (at0 != gt.Value - add) return false; }
                else if (any(obj.bound.Items, q => q.v == gt.Value - add)) return false;
                else obj.bound[sym.name] = gt.Value - add;
                continue;
            }
            a = _sym_addr(sym);
            if (a is not null) {
                if (gt.Value == (Int)a.Value + add) continue;                                                           // our addend sits in the field (0 or an offset)
                if (!sym.name.StartsWith(_LITERAL)) return false;
                // a literal the kit knows by one address: the game may hold the same bytes at another, so by value
            }
            var data = obj is not null ? obj.data_of(sym) : null;
            if (data is null) return false;
            var sec = obj!.secs[sym.sec - 1];
            if ((sec.flags & 0x20) != 0) {                                                                             // code in our object: the function itself or a label
                if (gt.Value - gva != sym.value + add - 0 && gt.Value - gva != sym.value + add) return false;
                continue;
            }
            data = add > 0 ? data.Cut(add) : data;
            long n;
            if (sym.name.StartsWith("??_C@") || sym.name.StartsWith("$SG"))
                // a string literal: compare through its terminator (wide strings: the whole section)
                n = data.Count;
            else n = data.Count;
            n = min(n, 256);
            Bytes gb;
            if (gt.Value > long.MaxValue) return false;
            try { gb = rcpe.image().read((long)gt.Value, n); } catch (ValueError) { return false; }
            if (gb != data.Cut(0, n)) return false;
        }
        return all(zip(covered, g.raw.b, o.raw.b), q => q.a || q.b == q.c);
    }

    static readonly bool SHORTEST = env("RC_ALIGN") != "0";
    /// <summary>how the two lists are lined up: the cheapest way from the start to the end.  An equal row costs nothing, the same operation with other registers or another place of the frame 1, a row only one side has 1, two different
    /// operations 2.  The longest equal stretch first (difflib) takes the wrong copy when a function holds the same block several times over (one helper expanded again and again): 4 wrong instructions of 0x140c37cc0 were 86 rows</summary>
    public static Lst<(string tag, long i1, long i2, long j1, long j2)> align(Lst<GI> G, Lst<GI> O, List<(int i, int j)>? alike = null) {
        if (!SHORTEST && alike is null) return new SequenceMatcher<string>(new Lst<string>(G.Select(g => g.key)), new Lst<string>(O.Select(o => o.key)), autojunk: false).get_opcodes();
        int n = (int)G.Count, m = (int)O.Count, lo = 0, hi = 0; while (lo < n && lo < m && G[lo].key == O[lo].key) lo++; while (hi < n - lo && hi < m - lo && G[n - 1 - hi].key == O[m - 1 - hi].key) hi++;
        int N = n - lo - hi, M = m - lo - hi; var pairs = new List<(int i, int j)>(); for (int k = 0; k < lo; k++) pairs.Add((k, k));
        if (N > 0 && M > 0) {
            var ids = new Dictionary<string, int>(); int id(string x) { if (!ids.TryGetValue(x, out int v)) ids[x] = v = ids.Count; return v; }
            var (ka, kb, na, nb) = (new int[N], new int[M], new int[N], new int[M]);
            for (int i = 0; i < N; i++) { var g = G[lo + i]; (ka[i], na[i]) = (id("k" + g.key), id("n" + rcread.shape(g))); } for (int j = 0; j < M; j++) { var o = O[lo + j]; (kb[j], nb[j]) = (id("k" + o.key), id("n" + rcread.shape(o))); }
            int band = (long)N * M <= 16_000_000 ? Math.Max(N, M) : Math.Abs(N - M) + 1500; var way = new byte[N + 1][]; int[] up = new int[M + 1], cur = new int[M + 1]; const int FAR = 1 << 28;       // 1 equal or paired, 2 only in G, 3 only in O
            way[0] = new byte[M + 1]; for (int j = 0; j <= M; j++) { up[j] = j <= band ? j : FAR; way[0][j] = 3; }
            for (int i = 1; i <= N; i++) {
                var w = way[i] = new byte[M + 1]; int from = Math.Max(1, i - band), to = Math.Min(M, i + band); if (from > 1) cur[from - 1] = FAR; cur[0] = i <= band ? i : FAR; w[0] = 2; int k = ka[i - 1], q = na[i - 1];
                for (int j = from; j <= to; j++) {
                    int d = up[j - 1] + (kb[j - 1] == k ? 0 : nb[j - 1] == q ? 1 : 2), u = up[j] + 1, l = cur[j - 1] + 1;
                    if (d <= u && d <= l) { cur[j] = d; w[j] = 1; } else if (u <= l) { cur[j] = u; w[j] = 2; } else { cur[j] = l; w[j] = 3; }
                }
                if (to < M) cur[to + 1] = FAR; (up, cur) = (cur, up);
            }
            var back = new List<(int, int)>(); for (int i = N, j = M; i > 0 || j > 0;) { byte w = i == 0 ? (byte)3 : j == 0 ? (byte)2 : way[i][j]; if (w == 1) { i--; j--; if (ka[i] == kb[j]) back.Add((lo + i, lo + j)); else if (na[i] == nb[j]) alike?.Add((lo + i, lo + j)); } else if (w == 2) i--; else j--; }
            back.Reverse(); pairs.AddRange(back);
        }
        for (int k = hi; k > 0; k--) pairs.Add((n - k, m - k));
        var R = new Lst<(string tag, long i1, long i2, long j1, long j2)>(); int x = 0, y = 0;
        for (int p = 0; p <= pairs.Count; p++) {
            var (i, j) = p < pairs.Count ? pairs[p] : (n, m); if (x < i || y < j) R.Add((x < i && y < j ? "replace" : x < i ? "delete" : "insert", x, i, y, j)); if (p == pairs.Count) break;
            int e = p; while (e + 1 < pairs.Count && pairs[e + 1] == (pairs[e].i + 1, pairs[e].j + 1)) e++; (x, y) = (pairs[e].i + 1, pairs[e].j + 1); R.Add(("equal", i, x, j, y)); p = e;
        }
        return R;
    }

    /// <summary>-> {"rows", "ng", "no", "diff": [(tag, [game rows], [our rows])]} for the game's and our instruction lists</summary>
    // rccmp.py:312
    public static Res compare(Lst<GI> G, Lst<GI> O, rccoff.Obj? obj = null) {
        obj?.bound.Clear();
        var ops = align(G, O);
        Dict<long, long> gmap = new();
        foreach (var (tag, i1, i2, j1, j2) in ops)
            if (tag == "equal")
                foreach (var k in range(i2 - i1)) gmap[i1 + k] = j1 + k;
        Dict<long, long> gidx = new(enumerate(G).Select(q => (q.x.addr, q.i)));
        Dict<long, long> oidx = new(enumerate(O).Select(q => (q.x.addr, q.i)));
        long gva = on(G) ? G[0].addr : 0;
        long ova = on(O) ? O[0].addr : 0;
        long rows = 0; Lst<(string tag, Lst<GI> G, Lst<GI> O)> diff = [];
        Set<long> gaddr = new();                                                                                       // game addresses at the differing rows (for guided searches)
        foreach (var (tag, i1, i2, j1, j2) in ops) {
            if (tag != "equal") {
                rows += max(i2 - i1, j2 - j1);
                diff.Add((tag, G.Cut(i1, i2), O.Cut(j1, j2)));
                var near = G.Cut(i1, i2);
                foreach (var g in on(near) ? near : G.Cut(max(0, i1 - 1), i1 + 1)) gaddr.Add(g.addr);
                continue;
            }
            foreach (var k in range(i2 - i1)) {
                var (g, o) = (G[i1 + k], O[j1 + k]); bool ok;
                if (g.kind == "jin" && o.kind == "jin") {
                    var (ti, tj) = (place(gidx, g.target), place(oidx, o.target));
                    ok = g.mn == o.mn && ti is not null && tj is not null && place(gmap, ti) == tj;
                    // a target after an unaligned run that ends where ours ends is the same place too
                    if (!ok && g.mn == o.mn && ti is not null && tj is not null) ok = _same_place(ops, ti.Value, tj.Value);
                } else if (g.kind == "tab" || o.kind == "tab") {
                    ok = g.kind == o.kind && _tab_pair(g, o, (G as IL)?.tables ?? new(), (O as IL)?.tables ?? new(), gidx, oidx, gmap, ops);
                } else ok = _pair(g, o, obj, gva, ova);
                if (!ok) {
                    rows += 1;
                    diff.Add(("target", [g], [o]));
                    gaddr.Add(g.addr);
                }
            }
        }
        return new Res { rows = rows, ng = G.Count, no = O.Count, diff = diff, gaddr = sorted(gaddr) };
    }
    static long? place(Dict<long, long> d, long? k) => k is not null && d.TryGet(k.Value, out long n) ? n : null;

    /// <summary>a pair of instructions that read a jump table inside their function: the same bytes outside the table's
    /// displacement, and tables of the same kind and length whose entries lead to aligned instructions</summary>
    // rccmp.py:356
    public static bool _tab_pair(GI g, GI o, Dict<long, (string, Lst<long>)> gt, Dict<long, (string, Lst<long>)> ot, Dict<long, long> gidx, Dict<long, long> oidx, Dict<long, long> gmap,
                                 Lst<(string tag, long i1, long i2, long j1, long j2)> ops) {
        if (g.raw.Count != o.raw.Count) return false;
        Lst<long> field = new(o.relocs.Where(r => r.Item3 == 3).Select(r => r.Item1));
        if (field.Count != 1) return false;
        long k = field[0];
        if (g.raw.Cut(0, k) != o.raw.Cut(0, k) || g.raw.Cut(k + 4) != o.raw.Cut(k + 4)) return false;
        if (g.target is null || o.target is null || !gt.TryGet(g.target.Value, out var a) || !ot.TryGet(o.target.Value, out var b)) return false;
        if (a.Item1 != b.Item1 || a.Item2.Count != b.Item2.Count) return false;
        if (a.Item1 == "b") return a.Item2 == b.Item2;
        foreach (var (ga, oa) in zip(a.Item2, b.Item2)) {
            var (ti, tj) = (place(gidx, ga), place(oidx, oa));
            if (ti is null || tj is null || !(place(gmap, ti) == tj || _same_place(ops, ti.Value, tj.Value))) return false;
        }
        return true;
    }

    /// <summary>True when game index ti and our index tj start the same unaligned run (both labels sit before a replaced
    /// stretch): the branch goes to the same place, the difference is counted in that run</summary>
    // rccmp.py:379
    public static bool _same_place(Lst<(string tag, long i1, long i2, long j1, long j2)> ops, long ti, long tj) {
        foreach (var (tag, i1, i2, j1, j2) in ops)
            if (tag != "equal" && i1 == ti && j1 == tj) return true;
        return false;
    }

    // rccmp.py:388
    public static string show(Res res, long limit = 60) {
        Lst<string> @out = [];
        foreach (var (tag, gs, os_) in res.diff.Cut(null, limit)) {
            long n = max(gs.Count, os_.Count);
            foreach (var k in range(n)) {
                var g = k < gs.Count ? gs[k] : null;
                var o = k < os_.Count ? os_[k] : null;
                @out.Add(F("%-7s %-46s | %s", k == 0 ? tag : "", g is not null ? F("%x %s %s", g.addr, g.mn, g.ops).Cut(0, 46) : "",
                           o is not null ? F("L%s %s", o.line, on(o.text) ? o.text : o.mn + " " + o.ops) : ""));
            }
        }
        return string.Join("\n", @out);
    }

    /// <summary>the aligned listings side by side, differing rows marked, `context` equal rows around them</summary>
    // rccmp.py:400
    public static string side(Res res, long context = 3) {
        var (G, O) = (res.G!, res.O!);
        Set<Id> bad_g = new();
        Set<Id> bad_o = new();
        foreach (var (tag, gs, os_) in res.diff) {
            bad_g.Update(gs.Select(g => new Id(g)));
            bad_o.Update(os_.Select(o => new Id(o)));
        }
        Lst<(string, GI?, GI?)> rows = [];
        foreach (var (tag, i1, i2, j1, j2) in align(G, O)) {
            long n = max(i2 - i1, j2 - j1);
            foreach (var k in range(n)) {
                var g = i1 + k < i2 ? G[i1 + k] : null;
                var o = j1 + k < j2 ? O[j1 + k] : null;
                string mark = " ";
                if (tag != "equal") mark = "!";
                else if (g is not null && bad_g.Has(new Id(g)) || o is not null && bad_o.Has(new Id(o))) mark = "~";
                rows.Add((mark, g, o));
            }
        }
        Set<long> keep = new();
        foreach (var (n, (m, g, o)) in enumerate(rows))
            if (m != " ") keep.Update(range(max(0, n - context), min(rows.Count, n + context + 1)));
        Lst<string> @out = [];
        long last = -1;
        foreach (var (n, (m, g, o)) in enumerate(rows)) {
            if (!keep.Has(n)) continue;
            if (n != last + 1) @out.Add("   ...");
            last = n;
            @out.Add(F("%s %-48s | %s", m, g is not null ? F("%x %s %s", g.addr, g.mn, g.ops).Cut(0, 48) : "",
                       o is not null ? F("L%-3s %s", o.line, on(o.text) ? o.text : o.mn + " " + o.ops) : ""));
        }
        return string.Join("\n", @out);
    }

    /// <summary>compile src, pick the function (name contains FUN_&lt;va> by default), compare with the game.
    /// -> {"ok", "rows", "ng", "no", "diff", "err", "listing fn"}</summary>
    // rccmp.py:439
    public static Res compile_and_compare(string src, Lst<string> flags, long va, long size, string? name = null, string? patch = null) {
        var r = rccl.compile_text(src, [.. flags.Where(f => f != "/w"), "/w"], patch: patch, want_obj: true);
        if (r.rc != 0 || !on(r.obj)) return new Res { ok = false, err = (r.@out ?? "").Cut(-1500) };
        var nm = rccl.pick(r.funcs, on(name) ? name : F("FUN_%x", va));
        if (!on(nm)) return new Res { ok = false, err = "function not in the listing" };
        var obj = new rccoff.Obj(r.obj);
        var G = game(va, size);
        var O = ours(r.funcs[nm], obj, nm, va);
        var res = compare(G, O, obj);
        res.ok = true;
        res.name = nm;
        res.O = O;
        res.G = G;
        return res;
    }
}
