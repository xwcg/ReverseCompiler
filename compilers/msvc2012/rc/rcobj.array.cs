/// <summary>rcobj, arrays of objects.  The front end builds and destroys an array through two helpers of the library, `__ehvec_ctor(place, size, count, constructor, destructor)` and `__ehvec_dtor(place, size, count,
/// destructor)`; the cleanup code calls the second one in the same way as the destructor of a single object.  So helper, size, count and destructor together are one destructor (one constructor) with a single
/// argument: the text gets a name of its own for each such call, the rules for single objects do the rest, and the arguments are written back at the end.  Front end, not verified in the code (records: the
/// cleanup functions of 11 functions of three programs).  Option RCOBJ_array</summary>
public static partial class rcobj {
    static readonly Rx SETC = re.compile(@"^mov (edx|r8d|r8), (0x[0-9a-f]+|\d+)$"), SETR = re.compile(@"^lea (r8d|edx), \[(rdx|r8)(?: ([+-]) (0x[0-9a-f]+|\d+))?\]$"), SAME = re.compile(@"^mov (r8d|edx), (edx|r8d)$"),
        FRAMED = re.compile(@"^(lea rcx,|mov rcx, qword ptr) \[r(?:bp|dx)(?: \+ (0x[0-9a-f]+|\d+))?\]$"), NINTH = re.compile(@"^lea r9, \[rip ([+-]) (0x[0-9a-f]+)\]$");
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> ARRAYS = new();
    /// <summary>the name in the text for a helper with these arguments: nine digits no program has as an address</summary>
    static string vname(string helper, long size, long count, long dtor) => F("7e%07x", ARRAYS.GetOrAdd($"{helper} {size} {count} {dtor:x}", _ => ARRAYS.Count + 1));

    /// <summary>the cleanup code that destroys an array: (kind obj or ptr, cell of the frame, name, what is added to the pointer), null for any other code</summary>
    static (string, long, string, long)? vector(Lst<string> T, Lst<rccmp.GI> rows) {
        if (!rcdtor.on("array") || T.Count < 5 || !T[-1].StartsWith("call 0x", "jmp 0x")) return null;
        long size = -1, count = -1, dtor = 0, add = 0, cell = 0; string kind = "";
        foreach (string t in T.Cut(null, -1)) {
            if (SETC.match(t) is { } c) { if (c[1] == "edx") size = int64(c.g(2), 0); else count = int64(c.g(2), 0); }
            else if (SETR.match(t) is { } l) { long d = on(l[4]) ? int64(l.g(4), 0) * (l[3] == "-" ? -1 : 1) : 0; if (l[1] == "r8d" && l[2] == "rdx" && size >= 0) count = size + d; else if (l[1] == "edx" && l[2] == "r8" && count >= 0) size = count + d; else return null; }
            else if (SAME.match(t) is { } e) { if (e[1] == "r8d") count = size; else size = count; }
            else if (FRAMED.match(t) is { } f) { kind = f.g(1).StartsWith("lea") ? "obj" : "ptr"; cell = on(f[2]) ? int64(f.g(2), 0) : 0; }
            else if (t.StartsWith("add rcx, ") && kind != "") add = int64(t.Cut(9), 0);
            else if (NINTH.match(t) is { } n) { var r = next(rows.Where(r => str(r).Contains("lea r9, [rip"))); dtor = r.addr + r.raw.Count + int64(n.g(2), 16) * (n[1] == "+" ? 1 : -1); }
            else return null;
        }
        if (kind == "" || size <= 0 || count <= 0 || dtor == 0) return null;
        if (kind == "obj" && add != 0) { cell += add; add = 0; }
        return (kind, cell, vname(T[-1].Words()[-1].Cut(2), size, count, dtor), add);
    }

    [ThreadStatic] static bool FOLDED;
    /// <summary>the text with one name for each helper and its fixed arguments; back: name -> (the helper, its fixed arguments as the text had them).  Null when the function has no such state</summary>
    static string? folded(string text, rceh.Info x, long va, Dict<string, (string f, string rest)> back) {
        var A = new Dict<string, (string helper, long size, long count, string dtor)>();
        foreach (var s in x.states) if (new State(s.to, s.act, rceh.depth(va)) is { call: { } c } && c.StartsWith("0x7e")) {
            var p = ARRAYS.First(q => F("7e%07x", q.Value) == c.Cut(2)).Key.Split(' '); A[c.Cut(2)] = (p[0], int64(p[1]), int64(p[2]), p[3]);
        }
        if (A.Count == 0) return null;
        var need = new Set<string>();
        foreach (var (n, a) in A.Items) {
            var rx = re.compile(@"\bFUN_([0-9a-f]{8,})\("); long at = 0; string made = n[..2] + "8" + n[3..];
            while (rx.search(text, at) is { } m) {
                at = m.end(); long z = rcalt.match(text, m.end() - 1); if (z < 0 || text.Cut(max(0, m.start() - 14), m.start()).Contains("extern ")) continue;
                var P = arguments(text.Cut(m.end(), z)); bool ctor = P.Count == 5; if (!(P.Count == 4 && m[1] == a.helper || ctor)) continue;
                if (number(P[1]) != a.size || number(P[2]) != a.count || !P[-1].EndsWith("&FUN_" + a.dtor) || ctor && !P[3].Contains("&FUN_")) continue;
                string w = ctor ? made : n; back[w] = (m.g(1), ", ".Join(P.Cut(1))); need.Add(w);
                text = text.Cut(null, m.start()) + $"FUN_{w}({P[0]})" + text.Cut(z + 1);
            }
            if (!back.Has(n)) { back[n] = (a.helper, $"{a.size}, {a.count}, (s8)&FUN_{a.dtor}"); need.Add(n); }
        }
        // declared in front of the first declaration of a function
        long i = text.Index("extern \"C\" "); if (i < 0) return null;
        string D = "".Join(sorted(need).Select(w => $"extern \"C\" void FUN_{w}(s8);\n").ToLst());
        foreach (var (w, b) in back.Items) {
            string dt = "FUN_" + re.search(@"&FUN_([0-9a-f]+)$", b.rest)!.g(1);
            if (!re.search($@"(?m)^extern .*\bFUN_{b.f}\(", text).ok()) D += $"extern \"C\" void FUN_{b.f}(s8, s8, s4, s8);\n";
            if (!re.search($@"(?m)^extern .*\b{dt}\b", text).ok()) D += $"extern \"C\" void {dt}();\n";
        }
        return text.Cut(null, i) + D + text.Cut(i);
    }
    static bool ok(this M? m) => m is not null;
    static long number(string s) => re.match(@"^(?:\(\w+\))*(\d+)(?:u?i64|u)?$", s.Strip()) is { } m ? int64(m.g(1)) : -1;

    /// <summary>the names of folded() replaced by the helpers again</summary>
    static string unfolded(string text, Dict<string, (string f, string rest)> back) {
        text = arrays(text, back);
        foreach (var (w, b) in back.Items) {
            text = re.compile($@"(?m)^extern .*\bFUN_{w}\(.*\n").sub("", text); var rx = re.compile($@"\bFUN_{w}\(");
            while (rx.search(text) is { } m) { long z = rcalt.match(text, m.end() - 1); text = text.Cut(null, m.start()) + $"FUN_{b.f}({text.Cut(m.end(), z)}, {b.rest})" + text.Cut(z + 1); }
        }
        return text;
    }
}
