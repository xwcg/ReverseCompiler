/// <summary>rcobj, destructors the source only declares.  The function that runs a destructor while unwinding is finished at once, without the optimizer (EhMdGenFunclet 100989d0: Lower, NColor, FgDoLateFlowOpts, LoFinalLower,
/// LoFinalRunAtEnd): nothing is expanded in it, so it holds the very call the front end wrote.  `__forceinline ~S() { FUN((s8)this); }` leaves a jump to `~S` there.  For a plain function that is told apart by the name alone (the class
/// carries the address of the destructor), but not where the call itself is another one:
///   - an imported destructor is called through its slot: the class declares it `__declspec(dllimport)`
///   - an array is destroyed by `__ehvec_dtor(place, size, count, destructor)`: the class is the element, the member or variable an array of it (front end, not verified in the code: shown on probes)
/// Option RCOBJ_declared</summary>
public static partial class rcobj {
    static readonly Rx WRAPPED = re.compile(@"__forceinline ~(\w+)\(\) \{ FUN_([0-9a-f]{8,})\(\(s8\)this\); \}"), ENDING = re.compile(@"&FUN_([0-9a-f]+)$"), DEAD = re.compile(@"^\w+ (v\d+); \1 = -?\d+(?:i64)?;$"),
        VMEMBER = re.compile(@"(?m)^struct (\w+) \{ char b\[(\d+)\]; (?:__forceinline \1\((.*?)\) \{ (.*) \} )?__forceinline ~\1\(\) \{ FUN_(7e[0-9a-f]{7})\(\(s8\)this\); \} \};$"),
        VFRAME = re.compile(@"(?m)^struct (\w+) \{ B(\d+) o0; (?:__forceinline \1\(\) \{\s*\}|(\1\(\);)) __forceinline ~\1\(\) \{ FUN_(7e[0-9a-f]{7})\(\(s8\)this\); \} \};$"), LASTONE = re.compile(@"(?: char b\d*\[\d+\];)? (?:__forceinline )?~?\w+\(");

    /// <summary>the text with imported destructors declared</summary>
    static string imported(string text) => !rcdtor.on("declared") ? text : WRAPPED.sub(m => rclow.iat(int64(m.g(2), 16)) && m.g(1).Contains(m.g(2)) ? $"__declspec(dllimport) ~{m.g(1)}();" : m.g(0), text);

    /// <summary>the class of an array's element.  One for each size and destructor: two classes would be two destructors, and the compiler keeps the address of one it reads twice</summary>
    sealed class Element { public long size; public string dtor = "", name = ""; public string? ctor; public bool bare, words; }

    /// <summary>the text with the arrays of folded() as arrays of the element's class; an array whose class is used in another way than as one member or one variable, or has no room in its class, stays as it is</summary>
    static string arrays(string text, Dict<string, (string f, string rest)> back) {
        if (!rcdtor.on("declared")) return text;
        List<Element> E = [];
        // ctor: the address of the element's constructor, null where the text builds nothing; bare: a variable, where a constructor would be called
        Element element(long size, string dtor, string? ctor, bool bare) {
            var e = E.FirstOrDefault(q => q.size == size && q.dtor == dtor && (ctor is null ? !bare || q.ctor is null : q.ctor == ctor || q.ctor is null && !q.bare));
            if (e is null) E.Add(e = new Element { size = size, dtor = dtor, name = $"A{E.Count}__" });
            e.ctor ??= ctor; e.bare |= bare; return e;
        }
        string? built(string n) => back.TryGet(n[..2] + "8" + n[3..], out var b) ? ENDING.search(arguments(b.rest)[2])?.g(1) : null;
        (long size, long count, string dtor) of(string n) { var P = arguments(back[n].rest); return (number(P[0]), number(P[1]), ENDING.search(P[2])!.g(1)); }
        // the one place that names the class besides its own line: `C v;`, or null
        string? only(M m, string c) { string rest = text.Cut(null, m.start()) + text.Cut(m.end()); return re.compile($@"\b{c}\b").findall(rest).Count == 1 && re.search($@"\b{c} (\w+);", rest) is { } u ? u.g(1) : null; }

        for (long at = 0; VMEMBER.search(text, at) is { } m;) {
            at = m.end(); string c = m.g(1), id = c.Split('_')[0], made = ""; var (size, count, dtor) = of(m.g(5)); long room = int64(m.g(2));
            if (only(m, c) is not { } v || !re.search($@"(?m)^struct .*\b{c} {v};", text).ok()) continue;
            string front = $"{c} {v};"; bool last = LASTONE.match(text.Cut(text.Index(front) + front.Length)).ok();          // behind the array nothing may move; a last member is as long as it is
            if (size * count > room && !last) continue;
            string pad = size * count < room ? $" char y{v}[{room - size * count}];" : "", before = ""; string? ctor = null; M? gap = null;
            if (on(m[4])) {                                   // a constructor: the helper's call comes last in it, what stands in front belongs to a member of one byte in front of the array
                string n = m.g(5), call = $"FUN_{n[..2] + "8" + n[3..]}((s8)this);"; ctor = built(n);
                if (ctor is null || !m.g(4).EndsWith(call)) continue;
                before = m.g(4).Cut(null, m.g(4).Length - call.Length).Trim(); if (DEAD.Is(before)) before = "";              // a variable of this body alone, set to a constant nobody reads
                if (before.Contains("return") || before.Contains("goto ")) continue;
                if (before != "" && (gap = re.search($@" char (p\d+)\[(\d+)\]; {c} {v};", text)) is null) continue;
                if (before == "" && on(m[3])) continue;
            }
            var e = element(size, dtor, ctor, false); string array = $"{e.name} {v}[{count}];{pad}"; text = text.Cut(null, m.start()) + "\x01" + text.Cut(m.end());
            if (gap is not null) {
                string h = $"H{id}"; long left = int64(gap.g(2)) - 1;
                made = $"struct {h} {{ char b; __forceinline {h}({m[3]}) {{ {before.Replace("(s8)this", "((s8)this + 1i64)")} }} }};";
                text = re.compile($@"\b{v}\(").sub($"h{v}(", text.Replace(gap.g(0), (left > 0 ? $" char {gap.g(1)}[{left}];" : "") + $" {h} h{v}; {array}"));
            }
            else {
                text = text.Replace(front, array);
                if (ctor is not null) text = re.compile($@" : {v}\(\)(?=\s*\{{)|\b{v}\(\), |, {v}\(\)").sub("", text);
            }
            text = made == "" ? re.compile("\x01\n?").sub("", text) : text.Replace("\x01", made); at = 0;
        }
        for (long at = 0; VFRAME.search(text, at) is { } m;) {
            at = m.end(); string c = m.g(1); var (size, count, dtor) = of(m.g(4)); string? ctor = on(m[3]) ? built(m.g(4)) : null;
            if (size * count != int64(m.g(2)) || on(m[3]) && ctor is null || only(m, c) is not { } v || !re.search($@"(?m)^\s*{c} {v};$", text).ok() || re.search($@"\b{v}\.", text).ok()) continue;
            var e = element(size, dtor, ctor, ctor is null); e.words |= size % 8 == 0;
            text = (text.Cut(null, m.start()) + text.Cut(m.end()).TrimStart('\n')).Replace($"{c} {v};", $"{e.name} {v}[{count}];"); at = 0;
        }
        if (E.Count == 0) return text;
        string D = ""; foreach (var e in E) {
            string name = e.name.TrimEnd('_') + (e.ctor is null ? "" : "_FUN_" + e.ctor) + "_D" + e.dtor; text = text.Replace(e.name, name);
            D += $"struct {name} {{ {(e.words ? $"s8 b[{e.size / 8}]" : $"char b[{e.size}]")}; {(e.ctor is null ? "" : name + "(); ")}~{name}(); }};\n";
        }
        long i = re.search(@"(?m)^struct (?!P_|T_|VB)|^extern ""C"" .*\brt_fn\(", text) is { } s0 ? s0.start() : 0;
        return text.Cut(null, i) + D + text.Cut(i);
    }
}
