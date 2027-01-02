/// <summary>rctab: the exception side of a function compared, where rccmp compares its code: the unwind records, the C++ tables (FuncInfo of __CxxFrameHandler3)
/// or the scope table of __try blocks, and the code of every piece the tables name (unwind actions, catch blocks, filters, __finally).
///
/// A text that calls a destructor by hand gives the same bytes as one with an object; only the tables tell them apart. The comparison of rccmp / rcbatch is not
/// touched: this one is asked for a function whose own code is equal already, because every place in the tables is an offset into that code.
///
///     of(obj, name, va, size) -> Tab      obj, name: the compiled function (Res.obj, Res.name of rcbatch.run)
///     Tab.same                             nothing differs; Tab.diff = [(part, game, ours)]
///
/// Parts: "unwind" (range, prologue, codes, frame register of every record), "handler" (none / C++ / other), "info" (magic, flags, place of the help slot), "states",
/// "ip" (place in the code -> state), "tries", "catch", "type" (the name in the type descriptor), "scope" (the __try table), "piece" (code of a piece).
/// Not told apart: __CxxFrameHandler3 from its /GS form, and other handlers from each other unless ours is __C_specific_handler.</summary>
public static partial class rctab {
    public sealed class Tab {
        public Lst<(string part, string game, string ours)> diff = [];
        /// <summary>pieces whose code was compared; has: the game's function has a handler</summary>
        public long pieces; public bool has;
        public bool same => diff.Count == 0;
        public void eq(string part, object? g, object? o) { string a = str(g), b = str(o); if (a != b) diff.Add((part, a, b)); }
    }

    /// <summary>a place in an object: section and offset; sym: the symbol that names it</summary>
    sealed record At(rccoff.Sec sec, long o, rccoff.Sym sym);

    /// <summary>the place the 4-byte field at s+o refers to, or None (no relocation there, or a symbol of another object)</summary>
    static At? to(rccoff.Obj obj, rccoff.Sec s, long o) {
        foreach (var (r, i, _) in s.relocs)
            if (r == o) { var q = obj.syms[i]; return q.sec > 0 ? new(obj.secs[q.sec - 1], q.value + s.data.I32(o), q) : null; }
        return null;
    }
    static string? named(rccoff.Obj obj, rccoff.Sec s, long o) { foreach (var (r, i, _) in s.relocs) if (r == o) return obj.syms[i].name; return null; }

    /// <summary>a record of the exception directory: its range from the start of the function or piece, the bytes of the unwind record in front of the handler
    /// (flags, prologue, codes, frame register), and what it is chained to</summary>
    sealed record Rec(long lo, long hi, string head, long? chain);
    static Lst<Rec> game_recs(long va, long size) {
        var im = rcpe.image(); long b = va - im.@base; Lst<Rec> R = [];
        foreach (var (lo, hi, u) in im.chunks(va, size)) {
            var h = im.read(im.@base + u, 4); long n = (h.U8(2) + 1) & ~1L;
            R.Add(new(lo - b, hi - b, str(im.read(im.@base + u, 4 + 2 * h.U8(2))), (h.U8(0) >> 3 & 4) != 0 ? im.read(im.@base + u + 4 + 2 * n, 4).U32(0) - b : null));
        }
        return R;
    }
    /// <summary>the records of an object that start in [o, o+size) of the section, with the place of each unwind record</summary>
    static Lst<(Rec r, At u)> our_recs(rccoff.Obj obj, rccoff.Sec sec, long o, long size) {
        Lst<(Rec r, At u)> R = [];
        foreach (var z in obj.secs) {
            if (!z.name.StartsWith(".pdata")) continue;
            foreach (var k in range(0, z.data.Count - 11, 12)) {
                if (to(obj, z, k) is not { } a || to(obj, z, k + 4) is not { } e || to(obj, z, k + 8) is not { } u || a.sec != sec || a.o < o || a.o >= o + size) continue;
                var d = u.sec.data; long c = d.U8(u.o + 2), n = (c + 1) & ~1L;
                R.Add((new(a.o - o, e.o - o, str(d.Cut(u.o, u.o + 4 + 2 * c)), (d.U8(u.o) >> 3 & 4) != 0 ? to(obj, u.sec, u.o + 4 + 2 * n)?.o - o : null), u));
            }
        }
        return new(R.OrderBy(q => q.r.lo));
    }
    static string say(IEnumerable<Rec> R) => " ".Join(R.Select(r => F("%x-%x %s%s", r.lo, r.hi, r.head, r.chain is { } c ? F(" chained to %x", c) : "")));

    /// <summary>a piece on both sides; key: what the tables call it ("state 2", "try 0 catch 1", "scope 0")</summary>
    sealed record Piece(string key, long g, long gsize, At o, long osize);

    static long game_size(long va) {
        var im = rcpe.image();
        if (im.runtime_function(va) is { } f && im.@base + f.Item1 == va) return f.Item2 - f.Item1;
        var R = rceh.funclet(va).Item4; return on(R) ? R[-1].addr + R[-1].raw.Count - va : 1;
    }

    public static Tab of(rccoff.Obj obj, string name, long va, long size) {
        var T = new Tab(); var im = rcpe.image();
        var (sec, b0) = obj.func(name) ?? throw new ValueError("function not in the object: " + name);
        var P = new Lst<Piece>();
        void piece(string key, long g, At? o) {
            if ((g == 0) != (o is null)) { T.eq("piece", key + (g == 0 ? " none" : " there"), key + (o is null ? " none" : " there")); return; }
            if (o is not null && !any(P, p => p.g == g && p.o.sec == o.sec && p.o.o == o.o)) P.Add(new(key, g, game_size(g), o, rcbatch.extent(obj, o.sym)));
        }
        // places in the code: an offset into the function, or the piece it lies in
        string gp(long a) { if (va <= a && a <= va + size) return F("%x", a - va); foreach (var p in P) if (p.g <= a && a < p.g + p.gsize) return F("%s+%x", p.key, a - p.g); return "? " + hex(a); }
        string op(At? a) { if (a is null) return "none"; if (a.sec == sec && b0 <= a.o && a.o <= b0 + size) return F("%x", a.o - b0); foreach (var p in P) if (p.o.sec == a.sec && p.o.o <= a.o && a.o < p.o.o + p.osize) return F("%s+%x", p.key, a.o - p.o.o); return "? " + a.sym.name; }

        var O = our_recs(obj, sec, b0, size);
        T.eq("unwind", say(game_recs(va, size)), say(O.Select(q => q.r)));

        var gu = im.unwind(va); if (gu is not null && im.@base + gu.begin != va) gu = null;
        var main = O.Where(q => q.r.lo == 0).ToLst(); At? u = on(main) ? main[0].u : null;
        long tail = u is null ? 0 : u.o + 4 + 2 * ((u.sec.data.U8(u.o + 2) + 1) & ~1L);
        string? hn = u is not null && (u.sec.data.U8(u.o) >> 3 & 3) != 0 ? named(obj, u.sec, tail) : null;
        bool gcxx = gu?.handler_rva is { } hr && rcpe.cxx_handlers().Has(hr), ocxx = hn is "__CxxFrameHandler3" or "__GSHandlerCheck_EH";
        string gk = gu?.handler_rva is null ? "none" : gcxx ? "C++" : "other", ok = hn is null ? "none" : ocxx ? "C++" : "other";
        T.has = gk != "none"; T.eq("handler", gk, ok);
        if (gk != ok || gk == "none") return T;
        if (gk == "other") { if (hn == "__C_specific_handler") scopes(); code(); return T; }

        // ---- C++: FuncInfo
        var x = rceh.info(va)!; var gi = im.read(im.@base + im.read(im.@base + gu!.lsda_rva!.Value, 4).U32(0), 40);
        var fi = to(obj, u!.sec, tail + 4); if (fi is null) { T.eq("info", "there", "none"); return T; }
        long w(At a, long o) => a.sec.data.I32(a.o + o);
        At? p_(At a, long o) => to(obj, a.sec, a.o + o);
        long magic = gi.U32(0) & 0x1fffffff;
        T.eq("info", F("%x help %d types %d flags %d", magic, x.help, magic >= 0x19930521 && gi.U32(32) != 0 ? 1 : 0, magic >= 0x19930522 ? gi.I32(36) : 0),
             F("%x help %d types %d flags %d", w(fi, 0) & 0x1fffffff, w(fi, 28), p_(fi, 32) is null ? 0 : 1, w(fi, 36)));
        // states: where each goes on to and whether it has an action
        long n = w(fi, 4); var um = p_(fi, 8);
        var acts = new Lst<(long to, At? act)>(range(um is null ? 0 : n).Select(i => (w(um!, 8 * i), p_(um!, 8 * i + 4))));
        T.eq("states", " ".Join(x.states.Select(s => F("%d%s", s.to, s.act != 0 ? "!" : ""))), " ".Join(acts.Select(s => F("%d%s", s.to, s.act is not null ? "!" : ""))));
        if (acts.Count == x.states.Count) foreach (var (i, s) in enumerate(acts)) if ((x.states[i].act != 0) == (s.act is not null)) piece(F("state %d", i), x.states[i].act, s.act);
        // try blocks and their handlers
        long nt = w(fi, 12); var tm = p_(fi, 16);
        T.eq("tries", " ".Join(x.tries.Select(t => F("%d-%d-%d:%d", t.Item1, t.Item2, t.Item3, t.Item4.Count))),
             " ".Join(range(tm is null ? 0 : nt).Select(i => F("%d-%d-%d:%d", w(tm!, 20 * i), w(tm!, 20 * i + 4), w(tm!, 20 * i + 8), w(tm!, 20 * i + 12)))));
        if (tm is not null && nt == x.tries.Count)
            foreach (var (i, t) in enumerate(x.tries)) {
                var hs = p_(tm, 20 * i + 16); if (hs is null || w(tm, 20 * i + 12) != t.Item4.Count) continue;
                foreach (var (j, h) in enumerate(t.Item4)) {
                    string key = F("try %d catch %d", i, j);
                    T.eq("catch", F("%s: %x object %d frame %d", key, h.Item1, h.Item3, h.Item5), F("%s: %x object %d frame %d", key, w(hs, 20 * j) & 0xffffffff, w(hs, 20 * j + 8), w(hs, 20 * j + 16)));
                    T.eq("type", key + ": " + (h.Item2 == 0 ? "any" : cstr(im.read(h.Item2 + 16, 256))), key + ": " + (named(obj, hs.sec, hs.o + 20 * j + 4) is not { } tn ? "any" : p_(hs, 20 * j + 4) is { } td ? cstr(td.sec.data.Cut(td.o + 16)) : tn));
                    piece(key, h.Item4, p_(hs, 20 * j + 12));
                }
            }
        // place in the code -> state
        long ni = w(fi, 20); var ipm = p_(fi, 24);
        T.eq("ip", " ".Join(x.ip.Select(q => gp(q.va) + ":" + q.st)), " ".Join(range(ipm is null ? 0 : ni).Select(i => op(p_(ipm!, 8 * i)) + ":" + w(ipm!, 8 * i + 4))));
        code();
        return T;

        // the table of __try blocks: count, then (from, to, filter or 1 or __finally, place behind __except or 0)
        void scopes() {
            long at = im.@base + gu!.lsda_rva!.Value, n = im.read(at, 4).U32(0), m = u!.sec.data.I32(tail + 4);
            T.eq("scope", F("%d blocks", n), F("%d blocks", m)); if (n != m) return;
            foreach (var i in range(n)) {
                var q = im.read(at + 4 + 16 * i, 16); long o = tail + 8 + 16 * i; long f = q.U32(8);
                var of = to(obj, u.sec, o + 8);
                if (f > 1) piece(F("scope %d", i), im.@base + f, of);
                T.eq("scope", F("%s-%s %s %s", gp(im.@base + q.U32(0)), gp(im.@base + q.U32(4)), f > 1 ? "piece" : str(f), q.U32(12) == 0 ? "0" : gp(im.@base + q.U32(12))),
                     F("%s-%s %s %s", op(to(obj, u.sec, o)), op(to(obj, u.sec, o + 4)), of is not null ? "piece" : str((long)u.sec.data.I32(o + 8)), to(obj, u.sec, o + 12) is { } e ? op(e) : str((long)u.sec.data.I32(o + 12))));
            }
        }
        // a catch block hands back the place where its function goes on (`lea rax, [rip + ..]`): for rccmp a label of another function, here a place on both sides
        bool back(rccmp.GI g, rccmp.GI o) {
            if (g.raw.Count != o.raw.Count || o.relocs.Count != 1 || o.relocs[0].Item3 is < 4 or > 9 || o.relocs[0].Item4 is not { sec: > 0 } s) return false;
            long k = o.relocs[0].Item1; if (g.raw.Cut(0, k) != o.raw.Cut(0, k) || g.raw.Cut(k + 4) != o.raw.Cut(k + 4)) return false;
            string a = gp(g.addr + g.raw.Count + g.raw.I32(k));
            return !a.StartsWith("?") && a == op(new(obj.secs[s.sec - 1], s.value + o.relocs[0].Item5, s));
        }
        // the code of the pieces, and their own unwind records
        void code() {
            foreach (var p in P) {
                T.pieces++;
                var r = rccmp.compare(rcbatch.game(p.g, p.gsize), rcbatch.code(obj, p.o.sym.name, p.g, p.osize)!, obj);
                var D = new Lst<(string tag, Lst<rccmp.GI> G, Lst<rccmp.GI> O)>(r.diff.Where(d => d.G.Count != d.O.Count || !all(zip(d.G, d.O), q => back(q.a, q.b))));
                if (on(D)) T.diff.Add(("piece", F("%s: %d of %d rows", p.key, D.Sum(d => max(d.G.Count, d.O.Count)), rcbatch.game(p.g, p.gsize).Count), " ; ".Join(D.Cut(0, 4).Select(d => " , ".Join(d.G.Select(i => str(i))) + " / " + " , ".Join(d.O.Select(i => i.mn + " " + i.ops))))));
                T.eq("unwind", p.key + " " + say(game_recs(p.g, p.gsize)), p.key + " " + say(our_recs(obj, p.o.sec, p.o.o, p.osize).Select(q => q.r)));
            }
        }
    }
    static string cstr(Bytes b) { long e = b.Index([0], 0); return b.Cut(0, e).Latin1(); }
}
