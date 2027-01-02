namespace scripts;

/// <summary>readown FILE.cpp [NAME ..] [whole=SECS] [show=1] [out=NAME] [k=v ..]: the reader on own probes.  The functions of the file are compiled, linked to an
/// image of their own (rcext; the environment variable RCEXT_DIR names the folder) and read back from the bytes as a function of the game is, without debug
/// records: rows of the first text, with whole= of the search as well; show=1 prints code, text and differing rows; k=v are options of the first text</summary>
public static class readown {
    static string g(Lst<rccmp.GI> I) => "; ".Join(I.Select(i => str(i).Cut(null, 70)));

    /// <summary>the image of the file, made when it is older than the file</summary>
    public static string made(string file) {
        string name = winpath.name(file).RSplitBy(".", 1)[0], d = winpath.P(extbuild.BUILD, name), obj = d + "\\" + name + ".obj";
        var (cl, cenv) = extbuild.env();
        bool old = !File.Exists(obj) || File.GetLastWriteTimeUtc(obj) <= File.GetLastWriteTimeUtc(file);
        // the image is made anew when the command line changed (review 21: a reused RCEXT_DIR kept the image of the earlier flags)
        string stamp = d + "\\flags.txt", now = Environment.GetEnvironmentVariable("RCEXT_FLAGS") ?? "";
        if (!File.Exists(stamp) || File.ReadAllText(stamp) != now) { if (File.Exists(obj)) File.Delete(obj); old = true; Directory.CreateDirectory(d); File.WriteAllText(stamp, now); }
        if (extbuild.compile_one(cl, cenv, file, [], [], obj) is null) {
            print((rccl.compile_text(read(file), new(rcext.FLAGS)).@out ?? "").Cut(-1500));
            throw new SystemExit(1);
        }
        if (old || !File.Exists(winpath.P(d, "link", name + ".pdb"))) extbuild.link(name, cl, cenv);
        return name;
    }

    public static void main(Lst<string> argv) {
        if (!on(env("RCEXT_DIR"))) throw new ValueError("RCEXT_DIR is not set: the folder for the image");
        var O = dict(argv.Cut(1).Where(x => x.Contains('=')).Select(x => x.SplitBy("=", 1)).Select(x => (x[0], x[1])));
        var W = argv.Cut(1).Where(x => !x.Contains('=')).ToLst();
        string name = made(Path.GetFullPath(argv[0]));
        string? take(string k) => O.Has(k) ? O.Pop(k) : null;
        string? whole = take("whole"), show = take("show"), @out = take("out");
        var opts = new Obj(O.Items.Select(q => (q.k, (Val)q.v)));
        rcext.use(name, false);
        var All = rcext.functions(name, ["own"]).Where(f => W.Count == 0 || W.Any(w => f.Item3.Contains(w))).ToLst();
        var fl = rcext.FLAGS.Copy(); var R = new Lst<(string nm, string a, long size, long? rows, string t, string why, rccmp.Res? x)>();
        foreach (var (va, size, nm) in All) {
            string a = hex(va), t = "";
            try {
                t = rcread.start(a, opts);
                // the reader's own choice of the command line (the program's, /GS where the function tests the cookie): before, every text was compiled with the default line
                var fa = rclow.cpp(rcbench.flag_sets_of(a, rccmp.game(va, size)))[0];
                var x = rcbatch.run([(0, t, va, size)], fa)[0];
                R.Add((nm, a, size, rcread.dist(x), t, x.err ?? "", x));
            }
            catch (Exception e) { R.Add((nm, a, size, null, t, $"{errname(e)}: {e.Message.Cut(0, 160)}", null)); }
        }
        var B = new Dict<string, Obj>();
        if (whole is not null) {
            var o = new Obj { { "secs", float64(whole) }, { "tops", 2 } };
            foreach (var z in Pool.map("rcread.job", R.Where(r => r.rows != 0).Select(r => (object?)new Tup(r.a, Val.Of(o))), 2)) { var r = z.As<Obj>()!; B[r.Str("addr")] = r; }
        }
        foreach (var r in R) {
            var b = B.Get(r.a);
            print(F("%-26s %4d B  first %-6s %s", r.nm, r.size, r.rows is null ? "none" : r.rows >= 1 << 20 ? "error" : str(r.rows),
                (b is null ? "" : "whole " + (b.Has("rows") ? str(b["rows"]) : "none") + " ") + (r.rows is null || r.rows >= 1 << 20 ? r.why.Replace("\n", " ").Cut(-150) : "")));
            if (show is null) continue;
            print("   " + " | ".Join(rccmp.game(int64(r.a, 16), r.size).Select(i => str(i))));
            string t = b is not null && b.Has("text") ? b.Str("text") : r.t;
            if (t.Contains("rt_fn(")) print(t.Cut(t.RIndex("\n", 0, t.Index("rt_fn(")) + 1));
            if (show == "2" && b is null) print("-- compiled (objects):\n" + rcname.expand(rcobj.raised(r.t, int64(r.a, 16))));       // the text rcbatch compiles: with the objects of the exception tables
            foreach (var d in r.x?.diff ?? []) print(F("   %s | %s | %s", d.tag, g(d.G), g(d.O)));
        }
        print(F("%d functions, first text exact %d", R.Count, R.Count(r => r.rows == 0)), whole is null ? "" : F("whole reader %d", R.Count(r => r.rows == 0 || B.Get(r.a)?.Get("rows") == 0)));
        if (@out is not null) Json.dump(R.Select(r => new Tup(r.nm, r.a, r.size, r.rows, r.t, B.Get(r.a)?.Get("rows") ?? Val.None, B.Get(r.a)?.Get("text") ?? Val.None)).ToLst(), rcpath.in_project($"runs/low/{@out}.json"));
    }
}
