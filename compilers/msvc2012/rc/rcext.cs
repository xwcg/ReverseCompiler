using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

/// <summary>rcext: other projects compiled with the same compiler as a test set of the reader (their sources are known).
///
/// Eleven open-source projects (extbuild compiled them and linked one DLL + PDB each): cl
/// 17.00.61030 x64, /O2 /Gy /GS- /MD /W0 /Z7 /EHsc /GR.  use(project) puts the project in the place of the game: the image,
/// the function sizes, the debug records and prototypes, the symbol names, the exception handlers, the variadic list and the
/// flags all come from the project then, in every module of the reader.  The reader itself is unchanged.
///
///     use(project, rec=True)      switch (None = back to the game); worker processes started afterwards switch by themselves
///                                 (environment RCEXT = project, RCEXT_REC = 1 | 0, read at the start of a process)
///                                 rec=False: no debug record for any function, the state 83 % of the game's functions are in
///     functions(project)          [(address, size, name)] sorted by address; kind= "own" (a file of the project), "lib"
///                                 (STL / CRT headers), "gen" (written by the compiler); default all three, no funclets
///     source(project, address)    (file, first line, last line, text) of the definition, or None
///     truth(project, address)     (truths: many functions, one compile per file) the compile of the function's own source file: {"name", "flags", "text", "first", "opt", "rows"}
///                                 first / opt = instruction lists (rcil0) at the entry and the return of GlobalOptimize
///     decorated(address)          decorated name in the current project
///
///     rcext build [PROJECT ..]    index (local/ext_db/&lt;project>.db); done by itself at the first use
///     rcext list PROJECT [LO HI]  functions
///     rcext show PROJECT ADDR     source and the game-side listing
///     rcext truth PROJECT ADDR [first|opt]   statements of the first list / the optimized list
///
/// How the switch is made (one place per data source; `rcpe.EXT` is the project or None):
///   image            rcpe.image(): the DLL moved to 0x140000000 (base relocations applied), so that every address
///                    computation with the game's base holds
///   handlers         rcpe.cxx_handlers(): the public __CxxFrameHandler3
///   sizes            rcdec._kit_size: length in the debug information (function_index.json of the game)
///   records          pdbfull.get / _static_member, devcalls.procs / callees / size_of: they ask the project while one is in use
///   symbols          rccmp.kit_symbols: the public symbols (f4decomp_symbols.json of the game)
///   imports          rclow.iat: the slots of the undefined __imp_ symbols (the DLLs have no import directory)
///   variadic         rcdec.variadic: the scan of rcsig over the project (variadic.json of the game)
///   flags            rcbench.flag_sets_of
///   true source      rcprint.truth_cap: truth()
/// Undefined functions: the link wrote 16 bytes `int3` for each.  C and std names become `jmp [slot]`, what the game has for
/// its imports; other C++ names get the argument registers of their decorated type (the game has a body to read there).</summary>
public static partial class rcext {
    /// <summary>RCEXT_DIR: a folder of own images (script readown) in the place of the projects</summary>
    public static readonly string BUILD = env("RCEXT_DIR") is { Length: > 0 } d ? winpath.P(d, "build") : winpath.P(rcpath.ROOT, "local", "ext_build");
    /// <summary>folder of the indexes; a test can name another one</summary>
    public static string DB = env("RCEXT_DIR") is { Length: > 0 } e ? winpath.P(e, "db") : winpath.P(rcpath.ROOT, "local", "ext_db");
    public const long BASE = 0x140000000;
    /// <summary>the test project probe3 with an __ImageBase of its own (see _image)</summary>
    public static readonly bool OWNBASE = env("RC_IMGBASE") is { Length: > 0 };
    public static readonly Lst<string> PROJECTS = ["bullet", "angelscript", "recast", "ogre", "irrlicht", "newton", "box2d", "squirrel", "assimp", "cegui", "torque3d"];
    /// <summary>what the objects were built with (/W0 /Z7 change no code)</summary>
    public static readonly Lst<string> FLAGS = ["/O2", "/Gy", "/GS-", "/MD", "/EHsc", "/GR"];
    public const long VERSION = 6;
    /// <summary>stands for the path separators in the line tables</summary>
    public const byte _SEP = 1;

    /// <summary>pdbfull.scan keeps base file names only: with the separators replaced it keeps the whole path</summary>
    // rcext.py:62
    public sealed class _Lines : IDisposable {
        readonly Func<pdbfull.MSF, Bytes> old;

        // rcext.py:62
        public _Lines() {
            old = pdbfull.NAMES;
            pdbfull.NAMES = msf => new(old(msf).b.Select(c => c is (byte)'\\' or (byte)'/' ? _SEP : c).ToArray());
        }
        // rcext.py:66
        public void Dispose() => pdbfull.NAMES = old;
    }

    // rcext.py:73
    public static Dict<long, Lst<string>> _publics(pdbfull.MSF msf) {
        var dbi = msf.stream(3);
        var secs = pdbfull._sections(msf, dbi);
        var s = msf.stream(dbi.U16(20));
        Dict<long, Lst<string>> @out = new(() => []); long o = 0;
        while (o + 4 <= s.Count) {
            var (ln, kind) = (s.U16(o), s.U16(o + 2));
            if (kind == 0x110e) {
                var (off, seg) = (s.U32(o + 8), s.U16(o + 12));
                var (nm, _) = pdbfull._cstr(s, o + 14);
                if (0 < seg && seg <= secs.Count) @out[secs[seg - 1] + off].Add(nm);
            }
            o += 2 + ln;
        }
        return @out;
    }

    static unsafe partial class Dbg {
        [LibraryImport("dbghelp.dll")] private static partial uint UnDecorateSymbolName(byte* name, byte* text, uint size, uint flags);
        public static string? undecorate(string m, long flags) {
            var b = new byte[8192];
            fixed (byte* p = Encoding.Latin1.GetBytes(m + "\0"), q = b) if (UnDecorateSymbolName(p, q, 8192, (uint)flags) == 0) return null;
            return Encoding.Latin1.GetString(b, 0, Array.IndexOf(b, (byte)0) is >= 0 and int n ? n : b.Length);
        }
    }

    // rcext.py:90
    public static string undecorate(string m, long flags = 0) => Dbg.undecorate(m, flags) ?? m;

    /// <summary>top-level commas</summary>
    // rcext.py:97
    public static Lst<string> _split(string s) {
        Lst<string> @out = []; long d = 0, k = 0;
        foreach (var (i, c) in enumerate(s)) {
            if (c is '<' or '(') d += 1;
            else if (c is '>' or ')') d -= 1;
            else if (c == ',' && d == 0) {
                @out.Add(s.Cut(k, i).Strip());
                k = i + 1;
            }
        }
        return @out + [s.Cut(k).Strip()];
    }

    /// <summary>{"params", "return", "class"} of an undefined C++ function from its decorated name, None for data and C names</summary>
    // rcext.py:111
    public static Obj? prototype(string m) {
        if (!m.StartsWith("?")) return null;
        string t = undecorate(m).Replace(" __ptr64", "").Replace("__ptr64", "");
        if (!t.Contains("__cdecl") || m.StartsWith("??_7", "??_R", "??_8")) return null;
        var (head, _, rest) = t.Partition("__cdecl");
        rest = rest.Strip();
        long d = 0; long? k = null;
        foreach (var i in range(rest.Length - 1, -1, -1)) {      // the parameter list is the last bracket pair
            if (rest.At(i) == ')') d += 1;
            else if (rest.At(i) == '(') {
                d -= 1;
                if (d == 0) {
                    k = i;
                    break;
                }
            }
        }
        if (k is null) return null;
        string name = rest.Cut(null, k).Strip(), ps = rest.Cut(k + 1, rest.RIndex(")")).Strip();
        var acc = re.match(@"(?:(?:\[thunk\]:|public:|private:|protected:)\s*)*(static\s+|virtual\s+)?(.*)$", head.Strip())!;
        string ret = re.sub(@"\b(class|struct|union|enum) ", "", acc.g(2)).Strip();
        bool member = re.match(@"(public|private|protected):", head.Strip().Replace("[thunk]:", "")) is not null;
        Lst<Val> @params = ps is "void" or "" ? [] : new(_split(ps).Select(p => (Val)re.sub(@"\b(class|struct|union|enum) ", "", p)));
        Obj x = new([("name", name), ("params", Val.Of(@params)),
            ("static", member && (acc[1] ?? "").Contains("static ")), ("cls", member ? name.RSplitBy("::", 1)[0] : null)]);
        if (on(@params) && @params[-1] == "...") @params[-1] = "void";   // what the debug record says for `...`
        if (on(ret) || !member) x["ret"] = on(ret) ? ret : "void";
        else                                                     // constructor (returns this) / destructor
            x["ret"] = !name.Contains('~') && !m.StartsWith("??1") ? "void *" : "void";
        return x;
    }

    // ---------------------------------------------------------------------------------------------------- the index
    /// <summary>a source path as the debug file names it -> the same file in this project (the projects were compiled in another folder)</summary>
    // rcext.py:147
    public static string here(string path) {
        var m = re.search(@"[\\/](refs[\\/](?:ext_pilot|ext_b2)|kit[\\/]vs2012)[\\/]", path, re.I);
        if (m is null) return path;
        string k = m.g(1).ToLowerInvariant().Replace("\\", "/");
        return winpath.P([rcpath.ROOT, "local", k.StartsWith("kit") ? "vs2012" : "ext_src/" + k, .. path.Cut(m.end()).Split('\\', '/').Where(s => s is not ("" or "."))]);
    }

    // rcext.py:156
    public static string _kind(string n, string path, string root) {
        if (re.search(@"'::(`\d+'::)?(dtor|catch|filt|fin)\$\d+", n) is not null) return "funclet";
        if (n.Contains("`dynamic ") || n.Contains("`vector deleting destructor'") || n.Contains("`scalar deleting destructor'") || !on(path) ||
            n.Contains("`vcall'") || n.Contains("`vbase") || n.Contains("`default constructor closure'")) return "gen";
        return path.ToLowerInvariant().StartsWith(root) ? "own" : "lib";
    }

    /// <summary>the project's DLL as if it had been linked at the game's base, undefined functions written as import jumps</summary>
    // rcext.py:166
    public static rcpe.Image _image(string project) {
        var im = new rcpe.Image(winpath.P(BUILD, project, "link", project + ".dll"));
        Bytes b = new(im.b.b.ToArray()); Int d = BASE - im.@base;    // the array behind b is changed below
        long e = b.U32(0x3c);
        var (rva, size) = (b.U32(e + 24 + 112 + 5 * 8), b.U32(e + 24 + 112 + 5 * 8 + 4));
        long o = rva != 0 ? im.off(rva) : 0;
        long end = rva != 0 ? o + size : 0;
        while (o < end) {
            var (page, blk) = (b.U32(o), b.U32(o + 4));
            if (blk < 8) break;
            foreach (var i in range(fdiv(blk - 8, 2))) {
                long x = b.U16(o + 8 + 2 * i);
                if (x >> 12 == 10) {
                    long q = im.off(page + (x & 0xfff));
                    U64((b.U64(q) + d) & mask(64)).b.CopyTo(b.b, q);
                }
            }
            o += blk;
        }
        // the test project probe3 has a symbol __ImageBase of its own at RC_IMGBASE: `lea r,[__ImageBase]` leads there, while the displacements behind it (ADDR32NB) count from the real base
        if (env("RC_IMGBASE") is { Length: > 0 } own)
            foreach (var (nm, r, vsz, raw, rsz) in im.secs)
                for (long i = raw, z = raw + min(vsz, rsz) - 7; nm == ".text" && i <= z; i++)
                    if ((b.b[i] & 0xfb) == 0x48 && b.b[i + 1] == 0x8d && (b.b[i + 2] & 0xc7) == 5 && i - raw + r + 7 + BitConverter.ToInt32(b.b, (int)i + 3) is var g && g == Convert.ToInt64(own, 16) - BASE)
                        BitConverter.GetBytes((int)-(i - raw + r + 7)).CopyTo(b.b, i + 3);
        U64(BASE).b.CopyTo(b.b, e + 24 + 24);
        (im.b, im.@base) = (b, BASE);
        return im;
    }

    /// <summary>without layouts: the reader does not read them</summary>
    sealed class Types(pdbfull.MSF msf) : pdbfull.Types(msf) {
        public override Lst<long> referenced(long ti, Lst<long> @out, long depth = 1) => @out;
    }

    /// <summary>a folder with the links above it followed (Path.resolve)</summary>
    static string resolved(string p) {
        string r = Path.GetPathRoot(p)!;
        foreach (string part in p[r.Length..].Split('\\')) {
            var d = new DirectoryInfo(Path.Combine(r, part));
            r = (d.ResolveLinkTarget(true) ?? d).FullName;
        }
        return r;
    }

    /// <summary>index of a project: functions with sizes, names, files, debug records, prototypes; public symbols</summary>
    // rcext.py:189
    public static void build(string project, bool log = true) {
        string d = winpath.P(BUILD, project, "link", project);
        if (!File.Exists(d + ".pdb")) { bare(project, log); return; }
        var msf = new pdbfull.MSF(d + ".pdb");
        Dict<long, pdbfull.Proc> procs;
        using (new _Lines()) procs = pdbfull.scan(msf);
        var T = new Types(msf);
        var pub = _publics(msf);
        var im = _image(project);
        string root = env("RCEXT_DIR") is { Length: > 0 } ? "" : resolved(extbuild.trees()[project].root).ToLowerInvariant().Replace("/", "\\");
        Directory.CreateDirectory(DB);
        string tmp = winpath.P(DB, project + ".tmp");
        File.Delete(tmp);
        var c = new Sql(tmp);
        c.execute("create table fn(addr integer primary key, size, name, deco, kind, file, line, obj, sk, sig)");
        c.execute("create table kv(k primary key, v)");
        foreach (var (rva, p) in sorted(procs.Items, q => q.k)) {
            var rows = p.lines ?? [];
            string path = on(rows) ? here(rows[0].file.Replace((char)_SEP, '\\')) : "";
            long line = on(rows) ? rows[0].line : 0;
            foreach (var i in range(rows.Count)) rows[i] = (rows[i].at, rows[i].file.RSplitBy("\x01", 1)[-1], rows[i].line);
            var sk = pdbfull.skeleton(T, p);
            (sk["tier"], sk["dev_rva"]) = ("high", hex(rva));
            Obj sig;
            try { sig = devcalls._sig(T, p.type) ?? new(); }
            catch (Exception) { sig = new(); }
            (sig["name"], sig["len"]) = (p.name, p.len);
            c.execute("insert into fn values(?,?,?,?,?,?,?,?,?,?)", BASE + rva, p.len, p.name, pub.Get(rva) is { Count: > 0 } L ? L[0] : null,
                _kind(p.name, path, root), path, line, p.obj, Val.Of(compress(Json.dumps(sk).Encode())), Json.dumps(sig));
        }
        var text = next(im.secs.Where(s => s.Item1.StartsWith(".text")));
        Dict<string, long> syms = new(); Lst<long> imports = []; Dict<long, string> stubs = new();
        Bytes int3 = new([.. Enumerable.Repeat((byte)0xcc, 16)]);
        foreach (var (rva, names) in pub.Items) {
            foreach (var n in names) {
                syms[n] = BASE + rva;
                if (n.StartsWith("__imp_")) imports.Add(BASE + rva);
            }
            if (text.Item2 <= rva && rva < text.Item2 + text.Item3 && !procs.Has(rva) && im.read(BASE + rva, 16) == int3) stubs[BASE + rva] = names[0];
        }
        Lst<(string, object)> kv = [("version", VERSION), ("symbols", syms), ("imports", sorted(imports)), ("stubs", stubs), ("types", devcalls.sizes(T))];
        foreach (var (k, v) in kv) c.execute("insert into kv values(?,?)", k, Json.dumps(v));
        c.commit();
        c.close();
        File.Move(tmp, winpath.P(DB, project + ".db"), true);
        if (log)
            warn($"{project} {procs.Count} procs {syms.Count} symbols {stubs.Count} undefined functions {imports.Count} undefined imports");
    }

    /// <summary>index of a program without a debug file: the functions are those of the exception directory (parts of one function that follow each other
    /// are joined), the only names are those of the import table: `__imp_NAME` for the slot, NAME for the jump through it. To be used without records (RCEXT_REC=0)</summary>
    static void bare(string project, bool log) {
        var im = _image(project); var b = im.b;
        Dict<long, long> fn = new(); long open = 0;
        foreach (var (at, end, rec) in im.rf) {
            if (at == 0) continue;
            bool part = (rec & 1) != 0 || (b.U8(im.off(rec)) >> 3 & 4) != 0;              // chained to the record of another part
            if (!part) fn[open = at] = end - at;
            else if (open != 0 && open + fn[open] == at) fn[open] = end - open;
        }
        string text(long rva) { long o = im.off(rva), n = o; while (b.U8(n) != 0) n++; return b.Cut(o, n).Latin1(); }
        Dict<string, long> syms = new(); Lst<long> imports = []; Dict<long, string> slot = new();
        long dir = b.U32(b.U32(0x3c) + 24 + 112 + 8);
        for (long e = dir != 0 ? im.off(dir) : 0; e != 0 && b.U32(e + 12) != 0; e += 20)
            for (long k = 0, names = b.U32(e) != 0 ? b.U32(e) : b.U32(e + 16); ; k++) {
                ulong v = (ulong)b.U64(im.off(names + 8 * k)); long at = BASE + b.U32(e + 16) + 8 * k;
                if (v == 0) break;
                imports.Add(at);
                if (v >> 63 == 0) syms["__imp_" + (slot[at] = text((long)v + 2))] = at;
            }
        foreach (var (_, rva, vsz, raw, rsz) in im.secs.Where(q => q.Item1.StartsWith(".text")))
            for (long i = 0; i + 6 <= Math.Min(vsz, rsz); i++)
                if (b.U8(raw + i) == 0xff && b.U8(raw + i + 1) == 0x25 && slot.TryGet(BASE + rva + i + 6 + unchecked((int)b.U32(raw + i + 2)), out var n)) syms[n] = BASE + rva + i;
        // pieces of a function that the exception tables call (unwind actions, catch blocks, __finally and filters) are no functions of their own
        Dict<long, long> cxx = new(); long pieces = fn.Count, seh = syms.TryGet("__C_specific_handler", out long h) ? h - BASE : -1;
        foreach (var (_, _, rec) in im.rf) {
            if ((rec & 1) != 0 || rec == 0) continue;
            long o = im.off(rec); if ((b.U8(o) >> 3 & 3) == 0 || (b.U8(o) >> 3 & 4) != 0) continue;
            long q = o + 4 + (b.U8(o + 2) + 1 & ~1L) * 2;
            if (b.U32(q) == seh) { foreach (var i in range(b.U32(q + 4))) fn.Pop(b.U32(q + 8 + 16 * i + 8), 0); continue; }
            long f; try { f = im.off(b.U32(q + 4)); } catch (ValueError) { continue; }
            if (b.U32(f) is < 0x19930520 or > 0x19930522) continue;
            cxx[b.U32(q)] = cxx.Get(b.U32(q), 0) + 1;
            if (b.U32(f + 8) != 0) { long m = im.off(b.U32(f + 8)); foreach (var i in range(b.U32(f + 4))) fn.Pop(b.U32(m + 8 * i + 4), 0); }
            if (b.U32(f + 16) != 0) {
                long m = im.off(b.U32(f + 16));
                foreach (var i in range(b.U32(f + 12))) {
                    long H = im.off(b.U32(m + 20 * i + 16));
                    foreach (var j in range(b.U32(m + 20 * i + 12))) fn.Pop(b.U32(H + 20 * j + 12), 0);
                }
            }
        }
        pieces -= fn.Count;
        // a runtime library inside the program has no names: the handlers are the routines that the C++ exception records name
        foreach (var (at, n) in sorted(cxx.Items, q => -q.v).Zip(new[] { "__CxxFrameHandler3", "__GSHandlerCheck_EH" }, (q, n) => (q.k, n)))
            if (!syms.Values.Contains(BASE + at)) syms[n] = BASE + at;
        Directory.CreateDirectory(DB);
        string tmp = winpath.P(DB, project + ".tmp");
        File.Delete(tmp);
        var c = new Sql(tmp);
        c.execute("create table fn(addr integer primary key, size, name, deco, kind, file, line, obj, sk, sig)");
        c.execute("create table kv(k primary key, v)");
        foreach (var (rva, n) in sorted(fn.Items, q => q.k)) c.execute("insert into fn values(?,?,?,?,?,?,?,?,?,?)", BASE + rva, n, "", "", "", "", 0L, "", "", "{}");
        Lst<(string, object)> kv = [("version", VERSION), ("symbols", syms), ("imports", sorted(imports)), ("stubs", new Dict<long, string>()), ("types", new Obj())];
        foreach (var (k, v) in kv) c.execute("insert into kv values(?,?)", k, Json.dumps(v));
        c.commit();
        c.close();
        File.Move(tmp, winpath.P(DB, project + ".db"), true);
        if (log) warn($"{project} no debug file: {fn.Count} functions from the exception directory ({pieces} pieces for exceptions left out), {syms.Count} names from the import table");
    }

    // rcext.py:243
    public partial class Project {
        public Sql c;
        public Dict<long, long> sizes;
        public Dict<string, long> symbols;
        /// <summary>the names of the runtime functions the compiler calls by itself were not looked for yet (rcpe.runtime)</summary>
        public bool nameless = true;
        public Lst<long> imports;
        public (long, long) iat; public Set<long> slots = new();
        public Dict<long, string> stubs;
        public rcpe.Image? _im;
        public Dict<long, long>? _var;
        public Dict<long, Obj?> _sk;
        public string name;
        public bool rec;
        public Lst<string> flags;
        /// <summary>undefined C++ functions: address -> {name, params, static, cls, ret, hidden}</summary>
        public Dict<long, Obj> protos;

        // rcext.py:244
        public Project(string name, bool rec = true) {
            (this.name, this.rec, flags) = (name, rec, env("RCEXT_FLAGS") is { Length: > 0 } f ? new(f.Split(' ')) : FLAGS.Copy());     // RCEXT_FLAGS: another command line
            string p = winpath.P(DB, name + ".db");
            static DateTime mtime(string f) => File.Exists(f) ? File.GetLastWriteTimeUtc(f) : throw new FileNotFoundException("no such file: " + f);
            if (!File.Exists(p) || mtime(p) < mtime(winpath.P(BUILD, name, "link", name + (File.Exists(winpath.P(BUILD, name, "link", name + ".pdb")) ? ".pdb" : ".dll")))) build(name);
            c = new Sql(p, ro: true);
            if (kv("version") != VERSION) {
                c.close();
                build(name);
                c = new Sql(p, ro: true);
            }
            sizes = new(c.rows("select addr, size from fn").Select(r => ((long)r[0], (long)r[1])));
            symbols = new(kv("symbols").As<Obj>()!.Items.Select(q => (q.k, (long)q.v)));
            imports = new(kv("imports").As<Lst<Val>>()!.Select(v => (long)v));
            iat = on(imports) ? (imports[0], imports[-1] + 8) : (0, 0); slots = new(imports);
            stubs = new(kv("stubs").As<Obj>()!.Items.Select(q => (int64(q.k), (string)q.v)));
            protos = new(); var T = kv("types").As<Obj>()!;
            foreach (var (a, n) in stubs.Items)
                if (!n.Contains("@std@@") && !n.StartsWith("??2@", "??3@", "??_U@", "??_V@", "??_L@", "??_M@")) {
                    var q = prototype(n);
                    if (q is not null) {
                        long? z = T.Opt(q.Str("ret"));           // a class by value comes back through a hidden pointer
                        q["hidden"] = z is not null && (!q["cls"].IsNone || !(z is 1 or 2 or 4 or 8));
                        protos[a] = q;
                    }
                }
            _im = null; _var = null;
            _sk = new();
        }

        // rcext.py:270
        public Val kv(string k) {
            var r = c.one("select v from kv where k=?", k);
            return r is not null ? Json.loads((string)r[0]) : default;
        }

        // ---- what the switched places ask for
        // rcext.py:275
        public rcpe.Image image() {
            if (_im is null) {
                var im = _image(name);
                foreach (var a in stubs)
                    if (!protos.Has(a)) {
                        long o = im.off(a - BASE);
                        new byte[] { 0xff, 0x25, 0, 0, 0, 0 }.CopyTo(im.b.b, o);   // jmp qword ptr [slot]: an import jump
                    }
                _im = im;
            }
            return _im;
        }

        // rcext.py:287
        public Set<long> handlers => new(new[] { "__CxxFrameHandler3", "__GSHandlerCheck_EH" }.Where(symbols.Has).Select(n => symbols[n] - BASE));

        // rcext.py:290
        public long? size(Val addr) {
            long a = addr.IsStr ? int64((string)addr, 16) : (long)addr;
            return sizes.TryGet(a, out long n) ? n : leaf(a);
        }
        readonly Dict<long, long?> _leaf = new(); Lst<long>? _starts;
        /// <summary>length of a function the program has no record of.  Without debug information the sizes come from the unwind records, and a function that neither moves the stack pointer nor
        /// saves a register nor calls has none (x64 calling convention): small destructors, `jmp` to another function, getters.  Its code is followed from the start: it ends at the first `ret` or
        /// jump to another function no branch leads past.  Null when the place lies in a function with a record or the code runs into the next one.  RC_LEAF=0: off</summary>
        long? leaf(long a) {
            if (env("RC_LEAF") == "0" || !on(symbols) && !on(sizes)) return null;
            lock (_leaf) {
                if (_leaf.TryGet(a, out var known)) return known;
                _starts ??= sorted(sizes.Keys);
                int i = _starts.BinarySearch(a); i = ~i;                         // the first function behind a
                long? got = null; long end = i < _starts.Count ? _starts[i] : a;
                if (i > 0 && _starts[i - 1] + sizes[_starts[i - 1]] <= a && end > a && !stubs.Has(a)) {
                    long far = a; end = min(end, a + 0x400);
                    foreach (var y in rcfn.MD.disasm(image().read(a, end - a), a)) {
                        long next = y.address + y.size; string mn = y.mnemonic;
                        long? to = mn[0] == 'j' && y.op_str.StartsWith("0x") ? int64(y.op_str, 16) : null;
                        if (mn is "int3" or "push" or "call" || mn[0] == 'j' && mn != "jmp" && !(to >= a && to < end)) break;
                        if (mn != "jmp" && to is long t && t > far) far = t;
                        if (mn == "jmp" && to is long u && u > next && u < end && u - next < 0x80) { far = max(far, u); continue; }
                        if ((mn is "ret" or "jmp") && next > far) { got = next - a; break; }
                    }
                }
                return _leaf[a] = got;
            }
        }

        /// <summary>debug record in the form of pdbfull.get</summary>
        // rcext.py:293
        public Obj? get(Val addr) {
            long a;
            try { a = addr.IsInt ? (long)addr : int64(str(addr), 16); }
            catch (Exception e) when (isValue(e)) { return null; }
            if (!rec) return null;
            if (protos.TryGet(a, out var q))
                return new([("name", q["name"]), ("params", q["params"]), ("return", q["ret"]), ("class", q["cls"]), ("locals", Val.Of(new Lst<Val>())), ("static", q["static"]),
                    ("nothis", q["static"]), ("hidden", q["hidden"])]);
            if (!_sk.Has(a)) {
                var r = c.one("select sk from fn where addr=?", a);
                if (_sk.Count > 4096) _sk.Clear();
                _sk[a] = r is not null ? Json.loads(decompress(r[0].As<Bytes>()!).b).As<Obj>() : null;
            }
            return _sk[a];
        }

        // rcext.py:312
        public Obj? sig(long a) {
            var r = c.one("select sig from fn where addr=?", a);
            return r is not null ? Json.loads((string)r[0]).As<Obj>() : null;
        }

        // rcext.py:316
        public bool static_member(Obj sk) {
            if (sk.TryGet("nothis", out var nothis)) return on(nothis);
            var d = sk.Get("dev_rva");
            var s = on(d) ? sig(BASE + int64((string)d, 16)) : null;
            return on(s) && on(s!.Get("cls")) && on(s.Get("static"));
        }

        /// <summary>{callee address: signature} of the direct calls and tail jumps (devcalls.callees)</summary>
        // rcext.py:323
        public Dict<long, Obj> callees(Val addr) {
            Dict<long, Obj> @out = new();
            if (!rec) return @out;
            long a = addr.IsStr ? int64((string)addr, 16) : (long)addr;
            foreach (var g in rccmp.game(a, sizes[a]))
                if (g.kind == "ext" && g.target is long t && !@out.Has(t)) {
                    var s = sig(t);
                    if (on(s) && on(s!.Get("name"))) @out[t] = s;
                }
            return @out;
        }

        // rcext.py:337
        public Dict<long, long> variadic() {
            if (_var is null) {
                _var = rcsig.variadic();
                foreach (var (a, q) in protos.Items) {
                    var ps = q.List("params");
                    if (on(ps) && ps[-1] == "void") _var[a] = ps.Count - 1 + int64(!q["cls"].IsNone && !on(q["static"]));
                }
            }
            return _var;
        }
    }

    /// <summary>put the project in the place of the game (None: the game again) -> the Project.
    /// pdbfull.get, pdbfull._static_member, devcalls.procs and devcalls.callees ask rcpe.EXT themselves</summary>
    // rcext.py:359
    public static Project? use(string? project, bool? rec = null) {
        bool r = rec ?? env("RCEXT_REC", "1") != "0";
        // what was kept from the image in use before (Python forgot _FVARS, _BODY and rcdtor.WHY)
        (rcdec._VARIADIC, rclow._IAT, rccmp._KIT) = (null, null, null);
        rclow._TLS.Clear(); rclow.FITS.Clear(); rceh._ROWS.Clear(); rceh._CELLS.Clear(); rceh._PAR.Clear(); rcsig._LIVE.Clear(); rcbatch._G.Clear(); rcdec._KIT_SIZE.Clear(); rcobj.WHY.Clear();
        rclow._FVARS = null; rcdtor._BODY.Clear(); rcdtor.WHY.Clear();
        devcalls._P.Pop("z", null!);
        if (project is null) {
            rcpe.EXT = null;
            Environment.SetEnvironmentVariable("RCEXT", null);
            return null;
        }
        var P = rcpe.EXT = new Project(project, r);
        Environment.SetEnvironmentVariable("RCEXT", project); Environment.SetEnvironmentVariable("RCEXT_REC", r ? "1" : "0");
        devcalls._P["z"] = P.kv("types").As<Obj>()!;
        return P;
    }

    /// <summary>a process whose environment names a project (the worker of a program that uses one) uses it from its start on</summary>
    // rcext.py:589
    [ModuleInitializer]
    internal static void inherited() {
        if (on(env("RCEXT")) && rcpe.EXT is null) use(env("RCEXT"));
    }

    // rcext.py:390
    public static Project? current(string? project = null) {
        if (project is not null && (rcpe.EXT is null || rcpe.EXT.name != project)) use(project);
        return rcpe.EXT;
    }

    /// <summary>argument registers of undefined C++ functions, in the form rcsig.live_in keeps them (the game has a body there)</summary>
    // rcext.py:396
    public static void seed_live(rcsig.Live L) {
        foreach (var (a, q) in rcpe.EXT!.protos.Items) {
            Lst<string> ks = new(rcsig.from_pdb(new([("params", Val.Of(new Lst<Val>(q.List("params").Where(p => p != "void")))), ("hidden", q["hidden"])]),
                !q["cls"].IsNone && !on(q["static"])).Select(k => k.Item1));
            foreach (var d in range(3))
                L[(a, d)] = L[(a, ~d)] = (new(enumerate(ks.Cut(null, 4)).Select(k => (k.x == "r" ? rcfn.ARG_G : rcfn.ARG_X)[k.i])), max(0, ks.Count - 4), true);
        }
    }

    // ---------------------------------------------------------------------------------------------------- the test set
    /// <summary>kinds: own, lib, gen when nothing is given</summary>
    // rcext.py:407
    public static Lst<(long, long, string)> functions(string project, IEnumerable<string>? kinds = null) {
        var P = current(project)!; Set<string> K = new(kinds ?? ["own", "lib", "gen"]);
        return new(P.c.rows("select addr, size, name, kind from fn order by addr").Where(r => K.Has((string)r[3])).Select(r => ((long)r[0], (long)r[1], (string)r[2])));
    }

    /// <summary>a row of the index: deco the public symbol (null: a static function), kind own, lib, gen or funclet, file and line of the definition, obj the object file</summary>
    public sealed record Info(long addr, long size, string name, string? deco, string kind, string file, long line, string obj) : IRepr {
        public string Repr() => $"{{'addr': {addr}, 'size': {size}, 'name': {repr(name)}, 'deco': {repr(deco)}, 'kind': {repr(kind)}, 'file': {repr(file)}, 'line': {line}, 'obj': {repr(obj)}}}";
    }

    // rcext.py:412
    public static Info? info(Val a) {
        a = a.IsStr ? int64((string)a, 16) : a;
        var r = rcpe.EXT!.c.one("select addr, size, name, deco, kind, file, line, obj from fn where addr=?", a);
        return r is not null ? new((long)r[0], (long)r[1], (string)r[2], r[3].As<string>(), (string)r[4], (string)r[5], (long)r[6], (string)r[7]) : null;
    }

    /// <summary>(file, first line, last line, text) of the definition, from the line table; None when the compiler wrote the function
    /// itself or the file is not here</summary>
    // rcext.py:418
    public static (string file, long first, long last, string text)? source(string project, Val address) {
        current(project);
        var x = info(address);
        if (x is null || !on(x.file) || x.kind is "gen" or "funclet") return null;
        string f = here(x.file);
        if (!Path.Exists(f)) return null;
        var end = extbuild.span_end(f, x.line);
        var ls = extbuild._SRC.Get(f);
        if (end is null || !on(ls)) return null;
        var d = extbuild.decl_start(ls!, x.line, x.name);
        if (d is null) return null;
        var (br, semi) = extbuild.opening(ls!, d.Value);
        if (br is null || br < x.line && br != d || semi) return null;
        return (f, d.Value, end.Value, "\n".Join(ls!.Cut(d - 1, end).Select(s => s.RStrip("\r"))));
    }

    /// <summary>(source file, command-line flags) of the object the linker took the function from</summary>
    // rcext.py:442
    public static (string src, Lst<string> flags)? unit(string project, Val address) {
        current(project);
        var x = info(address)!;
        var t = extbuild.trees()[project];
        string root = t.root, want = re.split(@"[\\/]", x.obj)[-1]!.ToLowerInvariant();
        string? src = next(t.dirs.SelectMany(d => winpath.order(winpath.below(winpath.P(root, d)))).Where(p => winpath.suffix(p) is ".c" or ".cpp" &&
            winpath.name(extbuild.obj_path(project, root, p)).ToLowerInvariant() == want), null);
        if (src is null) return null;
        Lst<string> inc = [winpath.parent(src), .. t.inc];
        foreach (var u in t.units ?? [])
            if (winpath.relative(src, root).StartsWith(u + "/"))
                inc.Extend(winpath.order(winpath.below(winpath.P(root, u)).Where(p => Directory.Exists(p) && winpath.name(p).ToLowerInvariant() == "include" &&
                    !extbuild.bundled(winpath.relative(p, root) + "/x"))) + [winpath.P(root, u, "include"), winpath.P(root, u, "src")]);
        return (src, [.. FLAGS, winpath.suffix(src) == ".c" ? "/TC" : "/TP", .. inc.Select(p => "/I" + p), .. t.defs.Select(d => "/D" + d)]);
    }

    public static readonly Rx _ANON = re.compile(@"\?A0x[0-9a-f]{8}");

    /// <summary>decorated name: the public symbol, for a static function the symbol of the object file with its first line and size</summary>
    // rcext.py:464
    public static string? decorated(string project, Val address) {
        current(project);
        var x = info(address)!;
        if (on(x.deco)) return x.deco;
        string o = x.obj;
        if (!Path.Exists(o)) o = winpath.P(BUILD, project, re.split(@"[\\/]", x.obj)[-1]!);
        Lst<string> c = new(extbuild.parse_obj(readBytes(o)).Where(q => q.line == x.line && abs(q.size - x.size) < 16).Select(q => q.name));
        string w = re.sub("<.*", "", x.name).SplitBy("::")[-1];
        return next(c.Where(n => n.Contains(w)), on(c) ? c[0] : null);
    }

    /// <summary>what truth gives: name, flags, text (the file handed to the compiler, one #include), src (the source file), first and opt (instruction lists at the points asked for),
    /// rows = differing rows of that compile against the project's image (0: the lists belong to the bytes the reader reads), err</summary>
    public sealed class Truth {
        public string? name, text, src;
        public Lst<string>? flags;
        public rcil.Fun? first, opt;
        public long? rows;
        public string err = "";
    }

    /// <summary>truth() of many functions, every source file compiled once -> {address: record}.  points: GlobalOptimize:enter and GlobalOptimize:leave when nothing is given</summary>
    // rcext.py:479
    public static Dict<long, Truth> truths(string project, IEnumerable<Val> addresses, Lst<string>? points = null, bool check = true, long timeout = 900) {
        points ??= ["GlobalOptimize:enter", "GlobalOptimize:leave"];
        var P = current(project)!;
        Dict<long, Truth> @out = new(); Dict<string, Lst<long>> files = new(() => []);
        foreach (var address in addresses) {
            long a = address.IsStr ? int64((string)address, 16) : (long)address;
            @out[a] = new Truth { name = decorated(project, a) };
            files[info(a)!.obj].Add(a);
        }
        foreach (var B in files.Values) {
            var u = unit(project, B[0]);
            Lst<long> A = new(B.Where(a => on(@out[a].name)));
            if (u is null || !on(A)) {
                foreach (var a in A) @out[a].err = "no source file";
                continue;
            }
            var (src, flags) = u.Value;
            string text = $"#include \"{src.Replace('\\', '/')}\"\n";
            var plain = A.ToDict(a => _ANON.sub("?A0x", @out[a].name!), a => a);   // the hash of an unnamed namespace depends on the main file
            var r = rcil0.capture(text, flags, points: points, timeout: timeout, only: n => plain.Has(_ANON.sub("?A0x", n)));
            foreach (var a in A) (@out[a].flags, @out[a].text, @out[a].src, @out[a].err) = (flags, text, src, r.rc != 0 ? r.@out.Cut(-600) : "");
            foreach (var ((n, pt), F) in r.at.Items) {
                long a = plain[_ANON.sub("?A0x", n)];
                @out[a].name = n;
                if (points.Index(pt) == 0) @out[a].first = F; else @out[a].opt = F;
            }
            if (check && r.rc == 0)
                foreach (var (a, k) in _rows(P, A.ToDict(a => a, a => @out[a].name!), src, flags).Items) @out[a].rows = k;
        }
        foreach (var x in @out.Values)
            if (!on(x.name)) x.err = "no decorated name";
        return @out;
    }

    /// <summary>compile the function's source file as the project does and take the function's instruction lists on the way
    /// -> {"name", "flags", "text", "src", "first", "opt", "rows", "err"}; text = the file handed to the compiler (one #include);
    /// rows = differing rows of that compile against the project's image (0: the lists belong to the bytes the reader reads)</summary>
    // rcext.py:514
    public static Truth truth(string project, Val address, Lst<string>? points = null, bool check = true, long timeout = 900) {
        long a = address.IsStr ? int64((string)address, 16) : (long)address;
        return truths(project, [a], points, check, timeout)[a];
    }

    // rcext.py:522
    public static Dict<long, long?> _rows(Project P, Dict<long, string> names, string src, Lst<string> flags) {
        var (_, _, obj) = rcbatch.compile_file($"#include \"{src.Replace('\\', '/')}\"\n", flags);
        var o = obj is not null ? new rccoff.Obj(obj) : null;
        Dict<long, long?> @out = new();
        foreach (var (a, name) in names.Items) {
            var O = o is not null ? rcbatch.code(o, name, a) : null;
            if (O is null) {
                @out[a] = null;
                continue;
            }
            var r = rccmp.compare(rccmp.game(a, P.sizes[a]), O, o);
            long bad = 0;
            foreach (var (tag, gs, os_) in r.diff) {
                Lst<string> S = new(os_.SelectMany(x => x.relocs).Where(q => q.Item4 is not null).Select(q => q.Item4!.name));
                if (tag == "target" && any(S, n => !P.symbols.Has(n))) continue;   // a static object: no public symbol to compare its address with
                bad += max(gs.Count, os_.Count);
            }
            @out[a] = bad;
        }
        return @out;
    }

    /// <summary>rcprint.truth_cap for the current project (list at GlobalOptimize:enter; `ins` = the compiled instructions)</summary>
    // rcext.py:545
    public static rcprint.Cap? truth_cap(string addr) {
        var t = truth(rcpe.EXT!.name, addr, points: ["GlobalOptimize:enter"], check: false);
        if (t.first is null) return null;
        var fl = t.flags! + ["/w"];
        var (ins, err) = rcprint.instrs(t.text!, fl, t.name!);
        return new() { addr = addr, flags = fl, name = t.name, F = t.first, ins = ins, text = t.text!, err = ins is null ? err : "" };
    }

    // rcext.py:556
    public static void main(Lst<string> argv) {
        if (argv.Count > 0 && argv[0] == "build") {
            foreach (var p in argv.Count > 1 ? argv.Cut(1) : PROJECTS) build(p);
            return;
        }
        string cmd = argv[0], project = argv[1];
        var P = use(project)!;
        if (cmd == "list") {
            var (lo, hi) = argv.Count > 3 ? (int64(argv[2]), int64(argv[3])) : (0, 1L << 30);
            foreach (var (at, n, nm) in functions(project))
                if (lo <= n && n < hi) print(F("0x%x %5d %-8s %s", at, n, info(at)!.kind, nm));
            return;
        }
        long a = int64(argv[2], 16);
        if (cmd == "show") {
            print(info(a));
            var s = source(project, a);
            print(s is var (file, first, last, text) ? $"{file} {first}-{last}\n{text}" : "no source text");
            foreach (var g in rccmp.game(a, P.sizes[a])) print(g);
        }
        else if (cmd == "truth") {
            var t = truth(project, a);
            print(t.name, "rows", t.rows, t.err);
            var F = (argv.Count > 3 ? argv[3] : "first") switch { "first" => t.first, "opt" => t.opt, var k => throw new KeyError(repr(k)) };
            if (F is not null) print("\n".Join(new rcil0.Stmts(F).text()));
        }
    }
}

/// <summary>paths with backslashes, as Python's pathlib writes and orders them on Windows</summary>
public static class winpath {
    /// <summary>a path from its parts, with backslashes (what str(Path) gives)</summary>
    public static string P(params string[] parts) => string.Join('\\', parts).Replace('/', '\\');
    /// <summary>paths in the order of Python's Path objects: part by part, without regard to case</summary>
    public static Lst<string> order(IEnumerable<string> paths) => sorted(paths, p => new Lst<string>(p.ToLowerInvariant().Split('\\')));
    /// <summary>everything below a folder (rglob("*")), nothing when it is not there</summary>
    public static IEnumerable<string> below(string dir) => Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories) : [];
    /// <summary>Path.name, Path.suffix, Path.parent</summary>
    public static string name(string p) => p[(p.LastIndexOf('\\') + 1)..];
    public static string suffix(string p) { var n = name(p); int i = n.LastIndexOf('.'); return 0 < i && i < n.Length - 1 ? n[i..] : ""; }
    public static string parent(string p) => p[..p.LastIndexOf('\\')];
    /// <summary>p.relative_to(root).as_posix()</summary>
    public static string relative(string p, string root) => p[(root.Length + 1)..].Replace('\\', '/');
}
