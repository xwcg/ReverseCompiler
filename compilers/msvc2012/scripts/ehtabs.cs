namespace scripts;

/// <summary>ehtabs N SEED OUT [LO HI] [all=1]: first texts of N random functions with exception tables (all=1: of any functions), and of those whose code is exact the
/// exception side as well (rctab) -> runs/low/OUT.json: [address, size, rows | None, [[part, game, ours], ..] | None]
/// ehtabs own FILE.cpp [TEXT.cpp]: control on own probes (RCEXT_DIR names the folder of the image): the functions of the image against the same file compiled
/// again, where nothing may differ, or against TEXT.cpp with functions of the same names
/// ehtabs at OUT ADDR..: the functions at these addresses
/// ehtabs text ADDR FILE.cpp ..: the same for texts written by hand, each a text of the function at ADDR
/// ehtabs own FILE.cpp read: the same image against the reader's first texts of its functions</summary>
public static class ehtabs {
    static Lst<object?> judged(rccoff.Obj o, string name, long va, long size) {
        var T = rctab.of(o, name, va, size);
        return new(T.diff.Select(d => (object?)new Tup(d.part, d.game.Cut(0, 400), d.ours.Cut(0, 400))));
    }

    /// <summary>[[address, size], ..] -> [[address, size, rows, differences], ..]</summary>
    public static object? f(Val H) {
        var R = new Lst<Tup>();
        foreach (var h in H.As<Lst<Val>>()!) {
            long va = (long)h[0], size = (long)h[1]; string a = hex(va);
            try {
                var r = rcbatch.run([(0, first.text0(a), va, size)], game.flags(a))[0];
                R.Add(new Tup(a, size, rcread.dist(r) is { } k ? (Val)k : Val.None, r.ok == true && r.rows == 0 ? Val.Of(judged(r.obj!, r.name!, va, size)) : Val.None));
            }
            catch (Exception e) { warn($"ehtabs {a}: {errname(e)}: {e.Message.Cut(0, 160)}"); R.Add(new Tup(a, size, Val.None, Val.None)); }
        }
        return R;
    }

    static void tell(string nm, long size, rctab.Tab T) {
        print(F("%-22s %4d B  %d pieces  %s", nm, size, T.pieces, T.same ? "same" : "differs: " + " ".Join(T.diff.Select(x => x.part).Distinct())));
        foreach (var x in T.diff) print("    " + x.part, "| game", x.game.Cut(0, 300), "| ours", x.ours.Cut(0, 300));
    }

    static void readback(string name) {
        long all = 0, body = 0, same = 0;
        foreach (var (va, size, nm) in rcext.functions(name, ["own"])) {
            all++; rccmp.Res r;
            try { r = rcbatch.run([(0, first.text0(hex(va)), va, size)], rcext.FLAGS.Copy())[0]; }
            catch (Exception e) { print(F("%-22s no text: %s", nm, e.Message.Cut(0, 100))); continue; }
            if (r.ok != true || r.rows != 0) { print(F("%-22s %s", nm, r.ok == true ? F("code differs: %d rows", r.rows) : "error: " + (r.err ?? "").Cut(0, 100))); continue; }
            body++; var T = rctab.of(r.obj!, r.name!, va, size); if (T.same) same++; tell(nm, size, T);
        }
        print(F("%d functions, code equal %d, tables equal too %d", all, body, same));
    }

    static void own(Lst<string> argv) {
        string file = Path.GetFullPath(argv[0]), name = readown.made(file); rcext.use(name, false);
        if (argv.Contains("read")) { readback(name); return; }
        var c = rccl.compile_text(read(argv.Count > 1 ? argv[1] : file), [.. rcext.FLAGS, "/w"], want_obj: true);
        if (!on(c.obj)) throw new ValueError((c.@out ?? "").Cut(-600));
        var o = new rccoff.Obj(c.obj!); long all = 0, body = 0, same = 0;
        foreach (var (va, size, nm) in rcext.functions(name, ["own"])) {
            string? d = rcext.decorated(name, va); if (d is null || o.func(d) is null) { print(nm, "not in the text"); continue; }
            all++; var r = rcbatch.judge(o, d, va, size);
            if (r.rows != 0) { print(F("%-22s code differs: %d rows", nm, r.rows)); continue; }
            body++; var T = rctab.of(o, d, va, size); if (T.same) same++;
            tell(nm, size, T);
        }
        print(F("%d functions, code equal %d, tables equal too %d", all, body, same));
    }

    /// <summary>N random functions of LO to HI bytes</summary>
    static Lst<(long va, long size)> drawn(Lst<string> argv, bool any_) {
        long n = int64(argv[0]), seed = int64(argv[1]), lo = argv.Count > 3 ? int64(argv[3]) : 24, hi = argv.Count > 4 ? int64(argv[4]) : 900;
        var W = set(rceh.pieces().Values.Select(p => p.Item1));
        var L = game.functions().Where(q => lo <= q.size && q.size <= hi && (any_ || W.Has(q.va)) && rceh.parent(q.va) is null).ToLst();
        L.Sort(); new Rand(seed).shuffle(L); return L.Cut(0, n).Select(q => ((long)q.va, (long)q.size)).ToLst();
    }

    public static void main(Lst<string> argv) {
        if (argv[0] == "own") { own(argv.Cut(1)); return; }
        if (argv[0] == "text") {
            long at = int64(argv[1], 16), n_ = game.functions().First(q => q.va == at).size;
            foreach (var p in argv.Cut(2)) {
                var r = rcbatch.run([(0, read(p), at, n_)], game.flags(hex(at)))[0];
                if (r.ok != true || r.rows != 0) print(winpath.name(p), r.ok == true ? F("code differs: %d rows", r.rows) + "\n" + rccmp.show(r) : "error: " + (r.err ?? "").Cut(0, 300)); else tell(winpath.name(p), n_, rctab.of(r.obj!, r.name!, at, n_));
            }
            return;
        }
        heavy.turn();
        bool any_ = argv.Contains("all=1"), at_ = argv[0] == "at"; argv = argv.Where(a => a != "all=1").ToLst();
        Lst<(long va, long size)> L; string file = argv[at_ ? 1 : 2];
        if (at_) { var A = set(argv.Cut(2).Select(a => int64(a, 16))); L = game.functions().Where(q => A.Has(q.va)).Select(q => ((long)q.va, (long)q.size)).ToLst(); }
        else L = drawn(argv, any_);
        var R = flat(Pool.map("scripts.ehtabs.f", game.chunks(L, 5), game.procs).Select(c => c.As<Lst<Val>>()!));
        Json.dump(R, rcpath.in_project($"runs/low/{file}.json"));
        var E = R.Where(r => !r[2].IsNone && (long)r[2] == 0 && !r[3].IsNone).ToLst(); var C = new Counter<string>();
        foreach (var r in E) foreach (var p in r[3].As<Lst<Val>>()!.Select(d => (string)d[0]).Distinct()) C[p] += 1;
        long same = E.Count(r => r[3].As<Lst<Val>>()!.Count == 0);
        print(F("%d functions: code exact %d, exception side exact too %d", R.Count, E.Count, same)); print("  functions in which a part differs:", C.MostCommon());
        print("  not the same:", E.Where(r => r[3].As<Lst<Val>>()!.Count > 0).Select(r => (string)r[0]).ToLst().Cut(0, 20));
    }
}
