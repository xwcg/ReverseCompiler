/// <summary>a loop the source entered twice: a `goto` into its body.  LgFindLoops 10072360 (06.8) gives such a loop flag 1, and the loop optimizations of layer 11 leave it
/// alone (no stepped pointer, no counted form).  A later pass copies the body's tail, where the `goto` came in, into the way of the `goto`, with the start value folded in:
/// the bytes show one entry, a block in front of the loop that repeats the body's last statements, and a loop body that was not optimized.  Which pass copies is not read
/// (FgEarlyTailDup 1016b3f0 copies only the block in front of the exit, 14.24): not verified in the code.  The step writes the `goto` back: an `if` block in front of the loop whose last statement is `v = K;`, a loop body that ends with `v = v + d;` and as
/// many plain statements as the block: the block becomes `v = K - d; goto L;`, the loop body gets `L: ;` in front of those statements.  The compiled text decides.
/// Probe runs/low/claude/leafold/te.cpp te3</summary>
public static class rcloopgoto {
    static readonly Rx LAST = re.compile(@"^(v\d+) = (-?\d+)(i64)?;$");
    /// <summary>a line with its integer casts and the terms a constant 0 makes empty taken out, for comparing a copy with the start folded in</summary>
    static string norm(string l) {
        string y = l.Trim();
        for (int r = 0; r < 4; r++) {
            y = re.compile(@"\((?:s|u)[1248]\)").sub("", y);
            y = re.compile(@"\b0(?:i64)? \* \d+(?:i64)?\b").sub("0", y);
            y = re.compile(@" \+ 0(?:i64)?\b").sub("", y);
            y = re.compile(@"\((\w+)\)").sub(@"\1", y);
            y = re.compile(@"(\d+)i64\b").sub(@"\1", y);
        }
        return y;
    }
    public static Lst<(string, string, Alt)> alternatives(rcread.Src s) {
        Lst<(string, string, Alt)> M = [];
        var B = s.body;
        for (int i = 0; i + 1 < B.Count; i++) {
            if (re.match(@"^if \(.*\) \{$", B[i].Trim()) is null) continue;
            int e = i + 1; int d = 1;
            for (; e < B.Count; e++) { string y = B[e].Trim(); d += y.Count(c => c == '{') - y.Count(c => c == '}'); if (d == 0) break; }
            // not a `do` loop: a way into its body that the text does not write as the loop's head changes when its test runs (review 25, lg5 n3)
            if (e + 1 >= B.Count || re.match(@"^(while \(.*\) \{|for \(.*\) \{)$", B[e + 1].Trim()) is null) continue;
            var P = B.GetRange(i + 1, e - i - 1); if (P.Count == 0 || P.Any(l => l.Contains('{') || l.Contains('}') || l.Trim().StartsWith("goto") || l.Trim().StartsWith("return"))) continue;
            if (LAST.match(P[^1].Trim()) is not { } lm) continue;
            string v = lm.g(1); long K = long.Parse(lm.g(2)); string wide = P[^1].Trim().EndsWith("i64;") ? "i64" : "";          // an 8-byte counter keeps its i64 (review 25, lg4 q2)
            int h = e + 1, z = h + 1; d = 1;
            for (; z < B.Count; z++) { string y = B[z].Trim(); d += y.Count(c => c == '{') - y.Count(c => c == '}'); if (d == 0) break; }
            if (z >= B.Count || z - P.Count <= h) continue;
            var T = B.GetRange(z - P.Count, P.Count);
            if (T.Any(l => l.Contains('{') || l.Contains('}') || re.match(@"^L\d+: ;$", l.Trim()) is not null)) continue;
            if (re.match($@"^{v} = {v} \+ (-?\d+)(i64)?;$", T[^1].Trim()) is not { } tm) continue;
            long step = long.Parse(tm.g(1));
            int at = z - P.Count, ii = i, ee = e; string vv = v; long start = K - step, n = P.Count;
            // every line of the block is the loop line it stands for, with the start put in for v (review 25: a block of its own, `f1(99)`, was replaced by the loop's `f1(i)`)
            bool copy = true;
            for (int j = 0; j + 1 < P.Count && copy; j++) copy = norm(P[j]) == norm(re.compile($@"\b{v}\b").sub(start.ToString(), T[j]));
            if (!copy) continue;
            M.Add(("loop", $"goto into the loop at {at} ({v} = {start})", src => {
                var q = src.copy(); var L = q.body;
                string lab = "LG" + at, ind = L[ii][..(L[ii].Length - L[ii].TrimStart().Length)];
                L.Insert(at, ind + lab + ": ;");
                L.RemoveRange(ii + 1, (int)n); L.InsertRange(ii + 1, new[] { $"{ind}{vv} = {start}{wide};", $"{ind}goto {lab};" });
                return q;
            }));
        }
        return M;
    }
}
