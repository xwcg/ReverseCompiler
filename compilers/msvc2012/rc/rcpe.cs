/// <summary>The game image as data: bytes of a function, its unwind record and whether it has C++ exception handling.
/// 
/// Why EH matters (read from c2.dll, checked with the scheduler switched off, docs/compiler/rc_passes.md): a function
/// whose tagFUNC flags have 0xa00000 set is not scheduled (dop2_PreEncode) and gets no FgCodeMotion / FgCoalesceLabels
/// (dop2_FinalFlowOpts): its emitted instruction order is the code generator's order.</summary>
public static partial class rcpe {
    static Image? _PE;
    /// <summary>another project in the place of the game (rcext.use), null: the game</summary>
    public static rcext.Project? EXT;
    static Set<long>? _CXX;

    // rcpe.py:20
    public partial class Image {
        public Bytes b;
        public long nsec, @base, pdata_rva, pdata_size;
        /// <summary>(name, address, size in memory, place in the file, size in the file)</summary>
        public Lst<(string, long, long, long, long)> secs = [];
        /// <summary>exception directory: (begin, end, unwind record) of every function</summary>
        public Lst<(long, long, long)> rf = [];
        public Lst<long> rf_begin;

        // rcpe.py:21
        public Image(string path) {
            b = readBytes(path);
            long e = b.U32(0x3c);
            nsec = b.U16(e + 6);
            long opt = b.U16(e + 20);
            @base = (long)b.U64(e + 24 + 24);
            long s = e + 24 + opt;
            foreach (var i in range(nsec)) {
                string name = b.Cut(s + i * 40, s + i * 40 + 8).Latin1().RStrip("\0");
                var (vsz, rva, rsz, raw) = (b.U32(s + i * 40 + 8), b.U32(s + i * 40 + 12), b.U32(s + i * 40 + 16), b.U32(s + i * 40 + 20));
                secs.Add((name, rva, vsz, raw, rsz));
            }
            // exception directory (index 3)
            long dd = e + 24 + 112;
            (pdata_rva, pdata_size) = (b.U32(dd + 3 * 8), b.U32(dd + 3 * 8 + 4));
            long o = pdata_rva == 0 ? 0 : off(pdata_rva), n = pdata_rva == 0 ? 0 : fdiv(pdata_size, 12);       // an image of leaf functions only has no exception directory
            foreach (var i in range(n)) rf.Add((b.U32(o + i * 12), b.U32(o + i * 12 + 4), b.U32(o + i * 12 + 8)));
            rf_begin = new(rf.Select(r => r.Item1));
        }

        // rcpe.py:41
        public long off(long rva) {
            foreach (var (_, r, vsz, raw, rsz) in secs)
                if (r <= rva && rva < r + max(vsz, rsz)) return rva - r + raw;
            throw new ValueError(F("rva %x", rva));
        }

        /// <summary>VA of the start of the section holding va (None outside the image)</summary>
        // rcpe.py:47
        public long? section_start(long va) {
            long rva = va - @base;
            foreach (var (_, r, vsz, _, rsz) in secs)
                if (r <= rva && rva < r + max(vsz, rsz)) return @base + r;
            return null;
        }

        /// <summary>does va lie in the variables of the program (.data with what follows its file part)</summary>
        public bool variable(long va) => any(secs, q => q.Item1.StartsWith(".data") && @base + q.Item2 <= va && va < @base + q.Item2 + max(q.Item3, q.Item5));

        // rcpe.py:55
        public Bytes read(long va, long n) {
            long o = off(va - @base);
            return b.Cut(o, o + n);
        }

        // rcpe.py:59
        public (long, long, long)? runtime_function(long va) {
            long rva = va - @base, i = bisect_right(rf_begin, rva) - 1;
            if (i >= 0 && rf[i].Item1 <= rva && rva < rf[i].Item2) return rf[i];
            return null;
        }

        /// <summary>{"flags", "handler_rva", "prolog", "codes", "frame_reg", "chained"} of the function at va, or None.</summary>
        // rcpe.py:66
        public Unwind? unwind(long va) {
            if (runtime_function(va) is not (long, long, long) f) return null;
            long o = off(f.Item3);
            var (vf, prolog, ncodes, fr) = (b.U8(o), b.U8(o + 1), b.U8(o + 2), b.U8(o + 3));
            long flags = vf >> 3;
            var res = new Unwind { flags = flags, prolog = prolog, codes = ncodes, frame_reg = fr & 15, handler_rva = null, begin = f.Item1, end = f.Item2, lsda_rva = null };
            long p = o + 4 + ((ncodes + 1) & ~1L) * 2;
            if ((flags & 3) != 0) {
                res.handler_rva = b.U32(p);
                res.lsda_rva = f.Item3 + (p + 4 - o);
            }
            return res;
        }

        /// <summary>runtime function records inside [va, va+size): the main body and its funclets do not share one</summary>
        // rcpe.py:82
        public Lst<(long, long, long)> chunks(long va, long size) {
            long rva = va - @base, i = bisect_left(rf_begin, rva);
            Lst<(long, long, long)> @out = [];
            while (i < rf.Count && rf[i].Item1 < rva + size) {
                @out.Add(rf[i]);
                i += 1;
            }
            return @out;
        }
    }

    // rcpe.py:93
    public static Image image() => EXT is not null ? EXT.image() : _PE ??= new Image(rcpath.IMAGE);

    /// <summary>RVAs of the C++ EH personality routines (__CxxFrameHandler3 and its GS variant): the handlers whose language
    /// data starts with a FuncInfo magic 0x19930520..22 (read through the first dword of the RVA the LSDA points to).</summary>
    // rcpe.py:105
    public static Set<long> cxx_handlers() {
        if (EXT is not null) return EXT.handlers;
        if (_CXX is null) {
            var im = image(); Dict<long, (long, long)> cnt = new();
            foreach (var r in im.rf) {
                long o;
                try { o = im.off(r.Item3); } catch (ValueError) { continue; }
                long vf = im.b.U8(o), ncodes = im.b.U8(o + 2);
                if (((vf >> 3) & 3) == 0) continue;
                long p = o + 4 + ((ncodes + 1) & ~1L) * 2, h = im.b.U32(p), fi = im.b.U32(p + 4), magic;
                try { magic = im.b.U32(im.off(fi)); } catch (Exception e) when (e is ValueError or StructError) { magic = 0; }
                var c = cnt.Get(h, (0, 0));
                cnt[h] = (c.Item1 + 1, c.Item2 + (0x19930520 <= magic && magic <= 0x19930522 ? 1 : 0));
            }
            _CXX = new(cnt.Items.Where(x => x.v.Item2 * 2 > x.v.Item1 && x.v.Item1 > 20).Select(x => x.k));
        }
        return _CXX;
    }

    static (object im, long cookie, long check)? _GUARD;
    /// <summary>/GS: where this program has __security_cookie (its load configuration names it) and __security_check_cookie (the function that starts with the compare against it); (0, 0): it has none</summary>
    public static (long cookie, long check) guard() {
        var im = image(); if (_GUARD is { } g && ReferenceEquals(g.im, im)) return (g.cookie, g.check);
        var b = im.b; long dir = b.U32(b.U32(0x3c) + 24 + 112 + 10 * 8), cookie = dir != 0 ? (long)b.U64(im.off(dir) + 0x58) : 0, check = 0;
        if (cookie != 0)
            foreach (var (_, rva, vsz, raw, rsz) in im.secs.Where(q => q.Item1.StartsWith(".text")))
                for (long i = 0; check == 0 && i + 8 <= Math.Min(vsz, rsz); i++)
                    if (b.U8(raw + i) == 0x48 && b.U8(raw + i + 1) == 0x3b && b.U8(raw + i + 2) == 0x0d && b.U8(raw + i + 7) == 0x75 && im.@base + rva + i + 7 + unchecked((int)b.U32(raw + i + 3)) == cookie) check = im.@base + rva + i;
        // a program without the library's start-up code (the probes of readown) or without a load configuration: the debug file's names
        if (EXT is not null) {
            long find(string n) { if (EXT.symbols.TryGet(n, out long y)) return y; foreach (var (x, m) in EXT.stubs.Items) if (m == n) return x; return 0; }
            if (cookie == 0) cookie = find("__security_cookie");
            if (check == 0 && cookie != 0) check = find("__security_check_cookie");
        }
        _GUARD = (im, cookie, check); return (cookie, check);
    }

    static readonly byte[] PROBE = [0x48, 0x83, 0xec, 0x10, 0x4c, 0x89, 0x14, 0x24, 0x4c, 0x89, 0x5c, 0x24, 0x08, 0x4d, 0x33, 0xdb, 0x4c, 0x8d, 0x54, 0x24, 0x18, 0x4c, 0x2b, 0xd0];
    /// <summary>the functions and variables of the runtime library the compiler refers to by itself, found without a symbol table: name -> address (the cookie and its test, the stack probe, the functions behind import jumps)</summary>
    public static Dict<string, long> runtime() {
        var D = new Dict<string, long>(); var im = image(); var b = im.b; var (cookie, check) = guard();
        if (cookie != 0) D["__security_cookie"] = cookie;
        if (check != 0) D["__security_check_cookie"] = check;
        var I = imports();
        foreach (var (a, n) in I.Items) D["__imp_" + n] = a;
        foreach (var (_, rva, vsz, raw, rsz) in im.secs.Where(q => q.Item1.StartsWith(".text"))) {
            var T = b.b.AsSpan((int)raw, (int)Math.Min(vsz, rsz));
            int p = T.IndexOf(PROBE); if (p >= 0) D["__chkstk"] = im.@base + rva + p;
            for (int i = 0; i + 6 <= T.Length; i++) if (T[i] == 0xff && T[i + 1] == 0x25 && I.TryGet(im.@base + rva + i + 6 + BitConverter.ToInt32(T.Slice(i + 2, 4)), out string? n) && !D.Has(n)) D[n] = im.@base + rva + i;
        }
        return D;
    }

    static (object im, Dict<long, string> D)? _IMPORTS;
    /// <summary>the program's import table: address of the slot -> name</summary>
    public static Dict<long, string> imports() {
        var im = image(); if (_IMPORTS is { } t && ReferenceEquals(t.im, im)) return t.D;
        var D = new Dict<long, string>(); var b = im.b; long dir = b.U32(b.U32(0x3c) + 24 + 112 + 8);
        string text(long rva) { long o = im.off(rva), n = o; while (b.U8(n) != 0) n++; return b.Cut(o, n).Latin1(); }
        for (long e = dir != 0 ? im.off(dir) : 0; e != 0 && b.U32(e + 12) != 0; e += 20)
            for (long k = 0, names = b.U32(e) != 0 ? b.U32(e) : b.U32(e + 16); ; k++) {
                ulong v = (ulong)b.U64(im.off(names + 8 * k)); if (v == 0) break;
                if (v >> 63 == 0) D[im.@base + b.U32(e + 16) + 8 * k] = text((long)v + 2);
            }
        _IMPORTS = (im, D); return D;
    }

    static (object im, Dict<long, string> D)? _SLOTS;
    /// <summary>name of the function whose address the import slot at va holds, null: no slot or no name</summary>
    public static string? slotname(long va) {
        if (EXT is null) return imports().Get(va);
        var im = image();
        if (_SLOTS is not { } t || !ReferenceEquals(t.im, im)) _SLOTS = t = (im, new(EXT.symbols.Items.Where(q => q.Item1.StartsWith("__imp_")).Select(q => (q.Item2, q.Item1.Cut(6))).ToLst()));
        return t.D.Get(va);
    }
    static (object im, Dict<long, string?> D)? _CALLED;
    /// <summary>name of the imported function behind va: a slot of the import table, a jump to one, or a function the linker had no body for</summary>
    public static string? called(long va) {
        var im = image();
        if (_CALLED is not { } t || !ReferenceEquals(t.im, im)) _CALLED = t = (im, new());
        lock (t.D) if (t.D.TryGet(va, out var known)) return known;
        string? r = slotname(va);
        if (r is null && EXT is { } x && x.stubs.TryGet(va, out string? stub)) r = stub;
        if (r is null) try {
            long o = im.off(va - im.@base);
            if (im.b.U8(o) == 0xff && im.b.U8(o + 1) == 0x25) r = slotname(va + 6 + unchecked((int)im.b.U32(o + 2)));
        }
        catch (Exception e) when (e is not SystemExit) { }
        lock (t.D) return t.D[va] = r;
    }
    /// <summary>the functions malloc.h and stdlib.h of Visual C++ 2012 declare `__declspec(noalias)`: such a call touches nothing but what its arguments point at (ItfBuildNoAliasCallInterf 101a06d0,
    /// WpaTupIsNoAliasCall 100cf940), so a store to an object that dies behind it is dead</summary>
    public static readonly Set<string> NOALIAS = ["free", "malloc", "calloc", "realloc", "_recalloc", "_aligned_free", "_aligned_malloc", "_aligned_offset_malloc", "_aligned_offset_realloc",
        "_aligned_offset_recalloc", "_aligned_realloc", "_aligned_recalloc"];

    static (object im, Set<long> S)? _SEH;
    /// <summary>where this program has __C_specific_handler (and its /GS form __GSHandlerCheck_SEH), the handler of functions with `__try`: the debug file's names, the import slots and the linker's thunks through them</summary>
    public static Set<long> sehhandlers() {
        var im = image(); if (_SEH is { } t && ReferenceEquals(t.im, im)) return t.S;
        var S = new Set<long>(); var names = new[] { "__C_specific_handler", "__GSHandlerCheck_SEH" };
        if (EXT is not null) foreach (string n in names) { foreach (var (x, m) in EXT.stubs.Items) if (m == n) S.Add(x); if (EXT.symbols.TryGet(n, out long y)) S.Add(y); }
        var slots = imports().Items.Where(q => names.Contains(q.Item2)).Select(q => q.Item1).ToList(); foreach (var sl in slots) S.Add(sl);
        if (slots.Count > 0) {
            var b = im.b;
            foreach (var (_, rva, vsz, raw, rsz) in im.secs.Where(q => q.Item1.StartsWith(".text")))
                for (long i = 0; i + 6 <= Math.Min(vsz, rsz); i++)
                    if (b.U8(raw + i) == 0xff && b.U8(raw + i + 1) == 0x25 && slots.Contains(im.@base + rva + i + 6 + unchecked((int)b.U32(raw + i + 2)))) S.Add(im.@base + rva + i);
        }
        _SEH = (im, S); return S;
    }

    static (object im, Dict<long, string> D)? _SJ;
    /// <summary>where this program has `_setjmp` / `_setjmpex` (the front end's intrinsics 0xdb, 0x11e: 05.4.9), address -> name: the function by the debug file's name, the import slots of that name,
    /// and the linker's thunks `jmp [slot]` through them (review 22: the game's nine setjmp calls go through such a thunk)</summary>
    public static Dict<long, string> setjmps() {
        var im = image(); if (_SJ is { } t && ReferenceEquals(t.im, im)) return t.D;
        var D = new Dict<long, string>();
        foreach (string n in new[] { "_setjmp", "_setjmpex" }) {
            if (EXT is not null) { foreach (var (x, m) in EXT.stubs.Items) if (m == n) D[x] = n; if (EXT.symbols.TryGet(n, out long y)) D[y] = n; }
            foreach (var (x, m) in imports().Items) if (m == n) D[x] = n;
        }
        var slots = D.Items.Where(q => imports().Has(q.Item1)).ToList();
        if (slots.Count > 0) {
            var b = im.b;
            foreach (var (_, rva, vsz, raw, rsz) in im.secs.Where(q => q.Item1.StartsWith(".text")))
                for (long i = 0; i + 6 <= Math.Min(vsz, rsz); i++)
                    if (b.U8(raw + i) == 0xff && b.U8(raw + i + 1) == 0x25) { long to = im.@base + rva + i + 6 + unchecked((int)b.U32(raw + i + 2)); foreach (var (sl, n) in slots) if (sl == to) D[im.@base + rva + i] = n; }
        }
        _SJ = (im, D); return D;
    }

    static (object im, long? a)? _ISA;
    /// <summary>the address of the library's processor level variable `__isa_available`, which VECT_IsaRuntimeChecks 101b1280 compares in front of packed code: by its name in the debug file (the
    /// program's public symbols; for the game its data symbols, data/flt_datasym.json).  Without a debug file (RC_NOPDB=1): unknown, so no processor check is recognised (finding the library's
    /// start-up code that sets it: not done)</summary>
    public static long? isalevel() {
        var im = image(); if (_ISA is { } t && ReferenceEquals(t.im, im)) return t.a;
        long? a = null;
        if (EXT is not null) { if (EXT.symbols.TryGet("__isa_available", out long y)) a = y; else foreach (var (x, n) in EXT.stubs.Items) if (n == "__isa_available") a = x; }
        else if (env("RC_NOPDB", "0") != "1" && rcpath.in_project("data/flt_datasym.json") is var f && File.Exists(f)) {
            foreach (var (k, v) in Json.obj(f).Sub("sym").Items) if (v.As<Lst<Val>>() is { Count: > 0 } L && str(L[0]) == "__isa_available") { a = int64(k, 16); break; }
        }
        _ISA = (im, a); return a;
    }

    static (object im, Set<long> S)? _THROW;
    /// <summary>where this program has _CxxThrowException: by its symbol, by the import and the jumps through it, or, in a program that holds the runtime library itself, the function that calls
    /// RaiseException with a copy of the record that holds the exception number 0xe06d7363 and the magic number 0x19930520</summary>
    public static Set<long> throwers() {
        var im = image(); if (_THROW is { } t && ReferenceEquals(t.im, im)) return t.S;
        var S = new Set<long>(); var b = im.b; const string NAME = "_CxxThrowException";
        if (EXT is not null) { foreach (var (a, n) in EXT.stubs.Items) if (n == NAME) S.Add(a); if (EXT.symbols.TryGet(NAME, out long y)) S.Add(y); }
        long thrown = 0, raise = 0;
        foreach (var (a, n) in imports().Items) if (n == NAME) thrown = a - im.@base; else if (n == "RaiseException") raise = a - im.@base;
        if (S.Count == 0 && thrown != 0) {
            S.Add(im.@base + thrown);
            foreach (var (_, rva, vsz, raw, rsz) in im.secs.Where(q => q.Item1.StartsWith(".text")))
                for (long i = 0; i + 6 <= Math.Min(vsz, rsz); i++) if (b.U8(raw + i) == 0xff && b.U8(raw + i + 1) == 0x25 && rva + i + 6 + unchecked((int)b.U32(raw + i + 2)) == thrown) S.Add(im.@base + rva + i);
        }
        bool template(long rva) { try { long o = im.off(rva); return b.U32(o) == 0xe06d7363 && b.U32(o + 0x20) == 0x19930520; } catch (Exception e) when (e is ValueError or StructError) { return false; } }
        if (S.Count == 0 && raise != 0)
            foreach (var (at, end, _) in im.rf) {
                if (at == 0 || end - at > 400) continue; long o = im.off(at); bool magic = false, call = false;
                for (long i = 0; i + 4 <= end - at; i++) { magic |= i + 7 <= end - at && b.U8(o + i) == 0x48 && b.U8(o + i + 1) == 0x8b && b.U8(o + i + 2) == 5 && template(at + i + 7 + unchecked((int)b.U32(o + i + 3))); call |= i + 6 <= end - at && b.U8(o + i) == 0xff && b.U8(o + i + 1) == 0x15 && at + i + 6 + unchecked((int)b.U32(o + i + 2)) == raise; }
                if (magic && call) S.Add(im.@base + at);
            }
        _THROW = (im, S); return S;
    }

    // rcpe.py:135
    public static bool has_cxx_eh(long va) => image().unwind(va) is Unwind u && u.handler_rva is long h && cxx_handlers().Has(h);

    // rcpe.py:145
    public static void main(Lst<string> argv) {
        var im = image();
        print("image", rcpath.IMAGE, F("base %x", im.@base), "runtime functions", im.rf.Count, "C++ EH handlers", new Lst<string>(cxx_handlers().Select(h => x(h))), "throw", new Lst<string>(throwers().Select(h => x(h))));
        foreach (var a in argv) {
            long va = int64(a, 16);
            print(a, im.unwind(va), "C++ EH:", has_cxx_eh(va));
        }
    }
}
