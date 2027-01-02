file static class LiftB {
    /// <summary>`a, b = x.ops`: the operands of an instruction that has two</summary>
    public static (rcfn.Op, rcfn.Op) Two(this rcfn.Ins x) => x.ops.Count == 2 ? (x.ops[0], x.ops[1])
        : throw new ValueError(x.ops.Count < 2 ? $"not enough values to unpack (expected 2, got {x.ops.Count})" : "too many values to unpack (expected 2)");
    /// <summary>the value of a key, null when it is missing</summary>
    public static long? Opt(this Dict<long, long> d, long k) => d.TryGet(k, out long v) ? v : null;
    /// <summary>a copy of an operand with another width</summary>
    public static rcfn.Op Sized(this rcfn.Op o, long w) =>
        new(o.k) { reg = o.reg, @base = o.@base, index = o.index, seg = o.seg, target = o.target, w = w, hi = o.hi, val = o.val, disp = o.disp, scale = o.scale };
}

public static partial class rclow {
    public partial class Lift {
        /// <summary>the scratch registers a call destroys: for a direct call of a function of this binary only those its code writes (LoAddCallScratchRegs 100be5f0, ch13 13.53), rax always</summary>
        /// <summary>an intrinsic that is a call of the library in the code: `_setjmp` destroys the scratch registers as a call does (rclow.b.cs i_call)</summary>
        static bool calls(N e) => e.op == "in" && e.s is "_setjmp" or "_setjmpex";
        IEnumerable<string> killed(N e) => e.call is { } c && rcfn.kept(ins, c.k, c.t) is { } KP ? rcfn.VOLATILE.Where(r => !KP.Contains(r)) : rcfn.VOLATILE;
        // integer
        // rclow.py:2044
        public void i_nop(rcfn.Ins x, long k) { }
        public void i_int3(rcfn.Ins x, long k) => hint(x, k, "__debugbreak");
        public void i_ud2(rcfn.Ins x, long k) => i_nop(x, k);

        // rclow.py:2049
        /// <summary>does instruction k load the 8-byte constant 0xffffffff (see i_mov)?</summary>
        bool umax(long k) => ins[k] is { mn: "mov" } x && x.ops[0] is { k: "r", w: 32 } && x.ops[1] is { k: "i" } c && (c.val & 0xffffffff) == 0xffffffff && opts.Get("umax") != "0" && readers(k).Count == 0;
        public rclow.St? i_mov(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            if (d.k == "r" && d.reg == "rsp") return null;
            long n = fdiv(d.w, 8);
            if (d.k == "r" && isframe(d, k + 1) && s.k == "r")
                return wr(d.reg, n, new N("sa", null, (1, 8), s.reg == "rsp" ? fn.rsp[k] : fr[k][s.reg!]), k);
            if (d.k == "m" && n == 2 && inreg(s, k)) u2c.Add(k);
            if (d.k == "m" && n == 4 && s.k == "i" && s.val == 0 && floatzero(k)) { put(d, n, new N("f", null, (5, 4), 0.0), k, (5, 4)); return null; }
            if (d.k == "m" && n == 4 && s.k == "i" && opts.Get("fbits") != "0" && soff(d, k) is null && (d.@base != "rip" || candidate(s.val, k)) && floatbits(s.val) is double fv) { put(d, n, new N("f", null, (5, 4), fv), k, (5, 4)); return null; }
            // `mov r32,0FFFFFFFFh` with no reader of the flags behind it: PpSsaMovMinusOne 100762b0 writes a 4-byte constant with these bits, and an 8-byte -1, as `or r,-1`; only the 8-byte 0xffffffff stays a mov (option umax)
            if (umax(k)) return wr(d.reg, 8, C(0xffffffff, 8), k);
            put(d, n, val(s, k, (0, n)), k);
            return null;
        }
        /// <summary>is a float constant stored in a named variable at k still a register candidate at the end of Globregs?  GrgAvoidFpConstantLoads 1016ad10 (step 15) writes only such a one as whole number; NColHandleWorthlessCandidates 10055f10 (step 14)
        /// drops it when it brings nothing: a load costs 2, every use brings 2, times the loop (with /O1 loops do not count).  So it takes two uses in the function, by any instruction that reads the same float, or with /O2 a loop around the store.
        /// Not covered: 10055f10 also keeps a value that brings nothing when its load stands in another block than its use; the bytes do not show where the load stood.  1016ad10 itself has no such test, it takes every float constant left over</summary>
        bool candidate(Int bits, long k) {
            uint v = (uint)(bits & 0xffffffff); int n = 0;
            foreach (var y in ins) {
                if (y.mn == "mov" && y.ops.Count == 2 && y.ops[0].k == "m" && y.ops[0].@base == "rip" && y.ops[1].k == "i" && (uint)(y.ops[1].val & 0xffffffff) == v) n++;
                else if (y.mn.EndsWith("ss") && y.ops.Count > 1 && y.ops[^1] is { k: "m", @base: "rip", target: long t } && dec.sem.in_rdata(t) && fn.im.read(t, 4) is var raw && BitConverter.SingleToUInt32Bits((float)raw.F32(0)) == v) n++;
            }
            return n > 1 || speed && circled(blk[k]);
        }
        /// <summary>does a way lead from basic block i back to it?</summary>
        bool circled(long i) { var seen = new HashSet<long>(); var T = new Stack<long>(B0[i].succ); while (T.Count > 0) { long j = T.Pop(); if (j == i) return true; if (seen.Add(j)) foreach (long n in B0[j].succ) T.Push(n); } return false; }
        /// <summary>the number whose bits a stored constant holds.  Through a pointer LoTurnFloatIntoInt 1014dfb0 makes every copy of a float constant a copy of the whole number with the same bits, in front of the lowering, and every float copied from
        /// memory to memory; from then on the constant may stand in a register like any other.  Into a named variable GrgAvoidFpConstantLoads 1016ad10 does it (candidate).  The type is gone from the instruction, not from the
        /// code around it: a float store does not end what is known about a pointer in memory (ItfPasInterf 100de4f0), and the optimizer keeps the constant for other readers (floatkin).  Doubles are not read back.
        /// Read as a float when the bits are a short decimal number of ordinary size.  Probes pr/e_ptr1.cpp a1 .. a3, e_ptr2.cpp.  Option fbits</summary>
        public static double? floatbits(Int bits) {
            float f = BitConverter.UInt32BitsToSingle((uint)(bits & 0xffffffff)); double a = Math.Abs((double)f);
            if (!(a >= 1e-6 && a <= 1e7)) return null;
            string d = a.ToString("E5", System.Globalization.CultureInfo.InvariantCulture);
            return (float)double.Parse(d, System.Globalization.CultureInfo.InvariantCulture) == (float)a ? f : null;
        }
        public rclow.St? i_movabs(rcfn.Ins x, long k) => i_mov(x, k);

        // rclow.py:2062
        public bool isframe(rcfn.Op o, long k) => fr.Has(k) && blk.Opt(k) == blk.Opt(k - 1) && o.reg is not null && fr[k].Has(o.reg);

        // rclow.py:2065
        public void i_movzx(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            long n = fdiv(d.w, 8);
            wr(d.reg, n, cv((2, n), val(s, k, (2, fdiv(s.w, 8)))), k);
        }

        // rclow.py:2070
        public void i_movsx(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            long n = fdiv(d.w, 8);
            wr(d.reg, n, cv((1, n), val(s, k, (1, fdiv(s.w, 8)))), k);
        }
        public void i_movsxd(rcfn.Ins x, long k) => i_movsx(x, k);

        // rclow.py:2077
        public void i_cdqe(rcfn.Ins x, long k) => wr("rax", 8, cv((1, 8), rd("rax", 4, 1)), k);

        // rclow.py:2080
        public void i_cwde(rcfn.Ins x, long k) => wr("rax", 4, cv((1, 4), rd("rax", 2, 1)), k);

        // rclow.py:2083
        public void i_cdq(rcfn.Ins x, long k) => wr("rdx", 4, B(SHR, rd("rax", 4, 1), C(31, 4), 4, 1), k);

        // rclow.py:2086
        public void i_cqo(rcfn.Ins x, long k) => wr("rdx", 8, B(SHR, rd("rax", 8, 1), C(63, 4), 8, 1), k);

        // rclow.py:2089
        public rclow.St? i_lea(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            long n = fdiv(d.w, 8);
            if (d.reg == "rsp") return null;
            long? off = soff(s, k);
            if (s.@base == "rip") {
                long t0 = s.target!.Value;
                return wr(d.reg, 8, new N(iscode(t0) ? "fn" : "ga", null, (1, 8), t0), k);
            }
            if (off is not null && !Py.on(s.index)) return wr(d.reg, 8, new N("sa", null, (1, 8), arrend.TryGet(k, out long lo) && walks.ToList().FindIndex(w => w.lo == lo) is >= 0 and var at ? off + BEHIND * (at + 1) : off), k);
            var m = mem(s, (1, 8), k);
            if (n == 8) return wr(d.reg, 8, address(new N("ea", m.a, (0, 8), m.x)), k);
            N? t = null;                                           // a 32-bit sum
            foreach (var (p0, sh) in new (N?, long)[] { (m.a[0], 0), (m.a[1], m.mem.s) })
                if (p0 is not null) {
                    var p = new N("r", null, (0, n), p0.x);
                    p = sh != 0 ? B(SHL, p, C(sh, 4), n) : p;
                    t = t is null ? p : B(ADD, t, p, n);
                }
            if (m.mem.d != 0) t = B(ADD, t!, C(m.mem.d, n), n);
            wr(d.reg, n, t!, k);
            return null;
        }

        // rclow.py:2113
        public bool iscode(long va) {
            var im = fn.im;
            if (rcext.OWNBASE && rcpe.EXT!.stubs.Has(va)) return false;    // the test project probe3: the variables its files only declare stand in the code section
            return any(im.secs, x => x.Item1 == ".text" && x.Item2 <= va - im.@base && va - im.@base < x.Item2 + x.Item3);
        }

        // rclow.py:2117
        public rclow.St? arith(rcfn.Ins x, long k, long op, rclow.N? b = null) {
            var d = x.ops[0];
            long n = fdiv(d.w, 8);
            if (d.k == "r" && d.reg == "rsp") return null;
            if ((op == XOR || op == SUB) && b is null && x.ops[1].k == "r" && d.k == "r" && d.reg == x.ops[1].reg)
                return wr(d.reg, n, C(0, n), k);
            if (d.k == "r" && fr[k].Has(d.reg!) && isframe(d, k + 1) && (op == ADD || op == SUB))
                return wr(d.reg, n, new N("sa", null, (1, 8), fr[k + 1][d.reg!]), k);
            var a = val(d, k); b ??= val(x.ops[1], k, (0, n));
            if (op == OR && b.op == "c" && b.x == -1 && d.k == "r") return wr(d.reg, n, C(-1, n), k);
            var need = readers(k);
            var full = need - ["e", "ne", "s", "ns"];
            if (op == ADD && n == 8 && b.op == "c" && need.Count == 1 && need.Has("b") && cookie(k)) { wr("sat", 8, new N("in", [a.copy(), b.copy(), C(0x52c, 4)], (2, 8), "sat"), k); full = need = []; }
            if (Py.on(full) && (op == ADD || op == SUB)) {
                if (op == ADD && (b.op != "c" || Py.on(full & ["b", "ae", "a", "be"]))) throw new rcfn.Unsupported("carry of an addition");
                flags("cmp", [a.copy(), op == SUB ? b.copy() : C(-(Int)b.x, n)], (0, n), k);
                need = [];
            }
            var e = B(op, a, b, n, op == ADD && b.op == "c" && n == 4 && (Int)b.x < -0x8000000 || n == 2 &&
                x.ops.Count > 1 && inreg(x.ops[1], k) ? 2 : 0);
            if (Py.on(need) && d.k == "m") {
                wr(new Tup("t", k), n, e, k);
                e = rd(new Tup("t", k), n);
                put(d, n, e, k);
                flags("res", [rd(new Tup("t", k), n)], (0, n), k);
                return null;
            }
            put(d, n, e, k);
            if (Py.on(need)) flags("res", [rd(d.reg, n)], (0, n), k);
            return null;
        }

        /// <summary>a 2-byte constant in a register (a 2-byte immediate is never written) with the upper half clear and bit 15 set:
        /// the constant of an unsigned operation; a signed one has the upper half set, or is a short immediate</summary>
        // rclow.py:2147
        public bool inreg(rcfn.Op o, long k) {
            if (o.k != "r") return false;
            var b = next(fn.blocks.Where(b => b.start <= k && k < b.end));
            foreach (long j in range(k - 1, b.start - 1, -1))
                if (written(ins[j]).Contains(o.reg!)) {
                    var y = ins[j];
                    return y.mn == "mov" && y.ops[1].k == "i" && y.ops[0].w == 32 && 0x8000 <= (y.ops[1].val & 0xffffffff) && (y.ops[1].val & 0xffffffff) <= 0xffff;
                }
            return false;
        }

        // rclow.py:2159
        public void i_add(rcfn.Ins x, long k) => arith(x, k, ADD);

        // rclow.py:2162
        public void i_sub(rcfn.Ins x, long k) => arith(x, k, SUB);

        // rclow.py:2165
        public void i_and(rcfn.Ins x, long k) => arith(x, k, AND);

        // rclow.py:2168
        public void i_or(rcfn.Ins x, long k) => arith(x, k, OR);

        // rclow.py:2171
        public void i_xor(rcfn.Ins x, long k) => arith(x, k, XOR);

        // rclow.py:2174
        public void i_inc(rcfn.Ins x, long k) => arith(x, k, ADD, C(1, fdiv(x.ops[0].w, 8)));

        // rclow.py:2177
        public void i_dec(rcfn.Ins x, long k) => arith(x, k, SUB, C(1, fdiv(x.ops[0].w, 8)));

        // rclow.py:2180
        public void shift(rcfn.Ins x, long k, long op, long cls) {
            var d = x.ops[0];
            long n = fdiv(d.w, 8);
            var c = x.ops.Count > 1 ? x.ops[1] : null;
            var b = c is null ? C(1, 4) : c.k == "i" ? C(c.val, 4) : rd(c.reg, -4);      // the count: cl of an int
            var need = readers(k);
            put(d, n, B(op, val(d, k, (cls, n)), b, n, cls), k);
            if (Py.on(need)) {
                if (d.k != "r") throw new rcfn.Unsupported("flags of a shift in memory");
                flags("res", [rd(d.reg, n)], (0, n), k);
            }
        }

        // rclow.py:2192
        public void i_shl(rcfn.Ins x, long k) => shift(x, k, SHL, 0);
        public void i_sal(rcfn.Ins x, long k) => i_shl(x, k);

        // rclow.py:2197
        public void i_shr(rcfn.Ins x, long k) => shift(x, k, SHR, 2);

        // rclow.py:2200
        public void i_sar(rcfn.Ins x, long k) => shift(x, k, SHR, 1);

        // rclow.py:2203
        public void i_neg(rcfn.Ins x, long k) {
            var d = x.ops[0];
            long n = fdiv(d.w, 8);
            var need = readers(k);
            if (need.Has("b") && need.Count == 1 && range(k + 1, B0[blk[k]].end).Any(j => negof(j) == k)) { flags("res", [val(d, k)], (0, n), k); need = []; }
            // neg x / sbb y,y: carry = x != 0.  QuesTrySBBPattern 10045180 makes the pair for == and != only (of two values: `sub` in front of it); an unsigned relation,
            // `0 < x` too, makes cmp / sbb.  Reached with sbbq = 0 only: `negof` reads the pair before (0 of 59,838 functions come here)
            if (need.Has("b")) flags("bt", [val(d, k)], (0, n), k);
            put(d, n, new N("u", [val(d, k)], (0, n), NEG), k);
            if (Py.on(need - ["b"])) flags("res", [rd(d.reg, n)], (0, n), k);
        }

        // rclow.py:2213
        public void i_not(rcfn.Ins x, long k) {
            var d = x.ops[0];
            put(d, fdiv(d.w, 8), new N("u", [val(d, k)], (0, fdiv(d.w, 8)), NOT), k);
        }

        // rclow.py:2217
        public rclow.St? i_imul(rcfn.Ins x, long k) {
            var o = x.ops;
            long n = fdiv(o[0].w, 8);
            if (o.Count == 1) return wide(x, k, 1);
            var (a, b) = o.Count == 2 ? (val(o[0], k), val(o[1], k)) : (val(o[1], k), C(o[2].val, n));
            wr(o[0].reg, n, B(MUL, a, b, n), k);
            return null;
        }

        /// <summary>rep stos / rep movs</summary>
        // rclow.py:2225
        public void filled(rcfn.Ins x, long k) {
            string mn = x.mn.Words()[-1];
            long n = mn.At(-1) switch { 'b' => 1, 'w' => 2, 'd' => 4, 'q' => 8, _ => 0 };
            if (mn.Cut(null, -1) is not ("stos" or "movs") || n == 0) throw new rcfn.Unsupported(x.mn);
            var (d, c) = (rd("rdi", 8), rd("rcx", 8));
            var v = mn[0] == 's' ? rd("rax", n) : rd("rsi", 8);
            if (mn[0] == 's') fillsign.Add(widened(k));
            S.Add(new St("eff", default, new N("in", [d, v, c], (8, 0), "__" + mn), k));
            wr("rcx", 8, C(0, 8), k);
        }

        /// <summary>for every `rep stos` how its value was made as wide as the register: "s" with the sign, "u" without it, "" not to be seen (see rcloop.blocks)</summary>
        public Lst<string> fillsign = [];
        string widened(long k) {
            for (long j = k - 1; j >= B0[blk[k]].start; j--) {
                var y = ins[j];
                if (y.ops.Count == 0 ? y.mn is "cdqe" or "cwde" : y.ops[0].k == "r" && y.ops[0].reg == "rax") {
                    if (y.mn is "movsx" or "movsxd" or "cdqe" or "cwde") return "s";
                    if (y.mn == "movzx" || y.mn == "mov" && y.ops[0].w == 32 && y.ops[1].k != "i") return "u";
                    return y.mn is "or" or "mov" && y.ops[0].w == 64 && y.ops[1].k == "i" && y.ops[1].val < 0 ? "s" : "";
                }
            }
            return "";
        }

        // rclow.py:2236
        public void i_rdtsc(rcfn.Ins x, long k) {
            wr("rax", 8, new N("in", [], (2, 8), "__rdtsc"), k);
            wr("rdx", 8, B(SHR, rd("rax", 8, 2), C(32, 4), 8, 2), k);
        }

        // rclow.py:2240
        public void i_rol(rcfn.Ins x, long k) {
            var o = x.ops[0]; long n = fdiv(x.ops[0].w, 8);
            if (n == 2 && x.ops.Count == 2 && x.ops[1].k == "i" && x.ops[1].val == 8) {          // _byteswap_ushort is a rotation by 8
                put(o, n, new N("in", [val(o, k, (2, n))], (2, n), "_byteswap_ushort"), k);
                return;
            }
            if (n < 4 || x.ops.Count < 2) throw new rcfn.Unsupported(x.mn);
            var c = x.ops[1].k == "i" ? C(x.ops[1].val, 4) : rd("rcx", 1);
            var e = new N("in", [val(o, k, (2, n)), c.op == "c" ? c : cv((1, 4), c)], (2, n), "_rot" + x.mn.At(2) + (n == 8 ? "64" : ""));
            put(o, n, e, k);
        }
        public void i_ror(rcfn.Ins x, long k) => i_rol(x, k);
        public void i_bswap(rcfn.Ins x, long k) {
            var o = x.ops[0]; long n = fdiv(o.w, 8);
            put(o, n, new N("in", [val(o, k, (2, n))], (2, n), n == 8 ? "_byteswap_uint64" : "_byteswap_ulong"), k);
        }

        // rclow.py:2250
        public void i_maxss(rcfn.Ins x, long k) => wr(x.ops[0].reg, 4, new N("in", [rd(x.ops[0].reg, 4, 5), xval(x.ops[1], k, 4)], (5, 4), x.mn), k);
        public void i_minss(rcfn.Ins x, long k) => i_maxss(x, k);

        /// <summary>behind unpcklps x, x: the sign of one float (floor, ceil)</summary>
        // rclow.py:2255
        public rclow.St? i_movmskps(rcfn.Ins x, long k) {
            string? q = x.ops[1].reg;
            foreach (long j in range(k - 1, B0[blk[k]].start - 1, -1)) {
                var y = ins[j];
                if (Py.on(y.ops) && y.ops[0].k == "r" && y.ops[0].reg == q) {
                    if (y.mn is "unpcklps" or "unpcklpd" && y.ops[1].k == "r" && y.ops[1].reg == q) {
                        long n = y.mn[^1] == 's' ? 4 : 8;
                        return wr(x.ops[0].reg, 4, new N("in", [rd(q, n, 5)], (1, 4), "sign"), k);
                    }
                    break;
                }
            }
            if (!vecop(x, k)) throw new rcfn.Unsupported(x.mn);
            return null;
        }
        public rclow.St? i_movmskpd(rcfn.Ins x, long k) => i_movmskps(x, k);

        /// <summary>floor and ceil written out by the compiler: i = (int)x; if (i != 0x80000000 &amp;&amp; (float)i != x)
        /// x = (float)(i - (x &lt; 0)), ceil: i + !(x &lt; 0)</summary>
        // rclow.py:2270
        public void rounds() {
            static bool sign(N e, Val w) => e.op == "b" && e.x == AND && e.a[1]!.op == "c" && e.a[1]!.x == 1 && e.a[0]!.op == "in" &&
                e.a[0]!.x == "sign" && e.a[0]!.a[0]!.op == "r" && e.a[0]!.a[0]!.x == w;

            static N bare(N e) {
                while (e.op is "bits" or "unbits" || e.op == "cv" && e.T.c != 5 && e.a[0]!.T.c != 5 && e.T.n >= e.a[0]!.T.n) e = e.a[0]!;
                return e;
            }

            foreach (long c in order.Copy()) {
                var b = B.Get(c);
                if (b is null || !Py.on(b.S) || b.pred.Count != 1) continue;
                var s = b.S[-1];
                if (s.kind != "def" || s.e!.op != "cv" || s.e.T.c != 5 || bare(s.e.a[0]!).op != "b" || b.S.Count != 1) continue;
                Val w = s.d; var e = bare(s.e.a[0]!);
                var (i, q) = (bare(e.a[0]!), bare(e.a[1]!));
                string nm;
                if (e.x == SUB && sign(q, w)) nm = "floor";
                else if (e.x == ADD && q.op == "b" && q.x == XOR && q.a[1]!.op == "c" && q.a[1]!.x == 1 && sign(bare(q.a[0]!), w)) nm = "ceil";
                else continue;
                var p1 = B[b.pred[0]];
                if (i.op != "r" || p1.pred.Count != 1 || p1.S.Count != 1 || p1.succ.Count != 2) continue;
                var p0 = B[p1.pred[0]];
                Lst<long> J = new(p1.succ.Where(x => x != c));
                if (p0.succ.Count != 2 || J != new Lst<long>(p0.succ.Where(x => x != p1.id)) || b.succ != J) continue;
                Lst<St> D = new(p0.S.Where(t => t.kind == "def" && t.d == i.x));
                if (D.Count != 1 || D[0].e!.op != "cv" || D[0].e!.a[0]!.op != "r" || D[0].e!.a[0]!.x != w || p0.S[-1].kind != "br") continue;
                long n = s.e.T.n;
                (D[0].d, D[0].e) = (w, new N("in", [D[0].e!.a[0]], (5, n), nm + (n == 4 ? "f" : "")));
                p0.S.Pop();
                (p0.succ, p0.term, p0.next) = (J, "jmp", J[0]);
                var j = B[J[0]];
                j.pred = new(j.pred.Where(x => x != c && x != p1.id));
                foreach (long x in new[] { c, p1.id }) {
                    order.Remove(x);
                    B.Del(x);
                }
            }
        }

        // rclow.py:2317
        public void i_mul(rcfn.Ins x, long k) => wide(x, k, 2);

        /// <summary>`add size,8; cmovb size,-1`: the place for the number of elements in front of a new T[n] whose T has a destructor (the front end's size node 0xbb6 with an addition, lower.md); is k this addition, or the cmovb behind it (back)</summary>
        bool cookie(long k, bool back = false) {
            for (long j = back ? k - 1 : k + 1; 0 <= j && j < ins.Count; j += back ? -1 : 1) {
                var q = ins[j]; if (back ? q.mn == "add" : q.mn == "cmovb") return back ? q.ops[0].w == 64 && q.ops[1].k == "i" : q.ops[0].w == 64;
                if (!(q.mn.StartsWith("mov") || q.mn is "lea" or "nop")) return false;
            }
            return false;
        }

        /// <summary>one-operand multiplication: low half and high half</summary>
        // rclow.py:2320
        public rclow.St? wide(rcfn.Ins x, long k, long cls) {
            long n = fdiv(x.ops[0].w, 8);
            var (a, b) = (rd("rax", n, cls), val(x.ops[0], k, (cls, n)));
            if (n < 4) return wr("rax", n, B(MUL, a, b, n), k);
            if (cls == 2 && n == 8)                                // size of new T[n]
                wr("sat", 8, new N("in", [a.copy(), b.copy(), C(0x52e, 4)], (2, 8), "sat"), k);
            wr(new Tup("t", k), n, new N("in", [a.copy(), b.copy()], (cls, n), "mulhi"), k);
            wr("rax", n, B(MUL, a, b, n), k);
            wr("rdx", n, rd(new Tup("t", k), n, cls), k);
            return null;
        }

        // rclow.py:2332
        public void division(rcfn.Ins x, long k, long cls) {
            long n = fdiv(x.ops[0].w, 8);
            if (n < 4) throw new rcfn.Unsupported(x.mn + " byte");
            var (a, b) = (rd("rax", n, cls), val(x.ops[0], k, (cls, n)));
            wr(new Tup("t", k), n, B(DIV, a, b, n, cls), k);
            wr("rdx", n, B(REM, a.copy(), b.copy(), n, cls), k);
            wr("rax", n, rd(new Tup("t", k), n, cls), k);
        }

        // rclow.py:2341
        public void i_idiv(rcfn.Ins x, long k) => division(x, k, 1);

        // rclow.py:2344
        public void i_div(rcfn.Ins x, long k) => division(x, k, 2);

        // rclow.py:2347
        public void i_cmp(rcfn.Ins x, long k) {
            long n = fdiv(max(x.ops[0].w, 8), 8);
            if (n == 2 && x.ops[1].k == "i" && !(-128 <= x.ops[1].val && x.ops[1].val <= 127) && on("imm16")) {
                // a constant of a 2-byte compare is loaded into a register first (SmdWidenImmediate 10146a90); one that stands in the
                // instruction was the constant of a 4-byte compare, made narrow by SzoResizeCmp 10142bc0: (x & 65535) == K
                var o = x.ops[0].Sized(32);
                flags("cmp", [B(AND, val(o, k), C(65535, 4), 4), C(x.ops[1].val & 65535, 4)], (0, 4), k);
                return;
            }
            bool u = n == 2 && on("word") && inreg(x.ops[1], k);    // SmdWidenImmediate: the constant of an unsigned compare
            flags("cmp", [val(x.ops[0], k), val(x.ops[1], k, (0, n))], (u ? 2 : 0, n), k);
        }

        // rclow.py:2359
        public void i_test(rcfn.Ins x, long k) {
            var (a, b) = x.Two();
            long n = fdiv(a.w, 8);
            if (a.k == b.k && b.k == "r" && a.reg == b.reg) {
                flags("res", [val(a, k)], (0, n), k);
                return;
            }
            flags("res", [B(AND, val(a, k), val(b, k, (0, n)), n)], (0, n), k);
        }

        // rclow.py:2366
        public void i_bt(rcfn.Ins x, long k) {
            var (a, b) = x.Two();
            long n = fdiv(a.w, 8);
            if (a.k != "r") throw new rcfn.Unsupported("bt in memory");
            if (b.k == "i") {
                Int v = shl(1, b.val & (8 * n - 1));
                long c = n == 4 && shr(v, 31) != 0 ? 2 : 0;
                flags("bt", [B(AND, val(a, k, (c, n)), new N("c", null, (c, n), sx(v, n)), n, c)], (c, n), k);
                return;
            }
            // `bt r,r` comes from PpGenBitTest 10080fb0 out of `x & (1 << n)` only (PpIs1ShiftLeft 1019f650, same width, x no constant); `(x >> n) & 1` stays
            // `shr r,cl; test r,1`.  A constant x of 32 bits is a set of values (BtCodeGen 10043d60);
            // one of 64 bits stands in a register in any case
            if (opts.Get("btv") != "0" && !constant(a.reg!, k)) {
                bitv += 1;
                flags("bt", [B(AND, val(a, k, (2, n)), B(SHL, C(1, n), rd(b.reg, -4), n, 2), n, 2)], (0, n), k);
                return;
            }
            flags("bt", [B(AND, B(SHR, val(a, k, (2, n)), rd(b.reg, -4), n, 2), C(1, n), n)], (0, n), k);
        }
        /// <summary>was the register last set by `mov r,C` in front of instruction k (in its block or on the only way to it)?</summary>
        bool constant(string r, long k) {
            var b = B0[blk[k]];
            for (long hops = 0; hops < 4; hops++) {
                for (long j = k - 1; j >= b.start; j--)
                    if (written(ins[j]).Contains(r)) return ins[j].mn == "mov" && ins[j].ops[1].k == "i";
                if (b.pred.Count != 1) return false;
                b = B0[b.pred[0]];
                k = b.end;
            }
            return false;
        }

        // rclow.py:2377
        public void bits(rcfn.Ins x, long k, long op) {
            var (d, s) = x.Two();
            long n = fdiv(d.w, 8);
            if (s.k != "i" || Py.on(readers(k))) throw new rcfn.Unsupported(x.mn);
            Int v = shl(1, s.val & (8 * n - 1));
            // bit 31: the constant of a signed operation fits an immediate (or / test r, 0x80000000), the one of an unsigned
            // operation is 0x0000000080000000 and does not, which leaves the single-bit instruction
            long c = n == 4 && shr(v, 31) != 0 && op != AND ? 2 : 0;
            put(d, n, B(op, val(d, k, (c, n)), new N("c", null, (c, n), sx(op != AND ? v : ~v, n)), n, c), k);
        }

        // rclow.py:2388
        public void i_bts(rcfn.Ins x, long k) => bits(x, k, OR);

        // rclow.py:2391
        public void i_btr(rcfn.Ins x, long k) => bits(x, k, AND);

        // rclow.py:2394
        public void i_btc(rcfn.Ins x, long k) => bits(x, k, XOR);

        // rclow.py:2397
        public void i_sbb(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            long n = fdiv(d.w, 8);
            if (d.k != "r" || s.k != "r" || d.reg != s.reg) throw new rcfn.Unsupported("sbb");
            var (one, zero) = opts.Get("sbbq") == "0" ? (C(-1, n), C(0, n)) : carried(d.reg!, n, k);
            wr(d.reg, n, new N("sel", [cond(negof(k) is null ? "b" : "ne"), one, zero], (0, n)), k);
        }

        /// <summary>the `neg` whose carry the `sbb r,r` at k takes.  QuesTrySBBPattern 10045180 l.43-56 and 188-203 of the decompiled file: the test of
        /// the question was an equality test of a whole number (`x != y` with a `sub` in front of the `neg`, none when y is 0); an unsigned
        /// order compare (l.57-74) stays a `cmp`</summary>
        long? negof(long k) {
            if (opts.Get("sbbq") == "0" || ins[k].mn != "sbb") return null;
            for (long j = k - 1; j >= B0[blk[k]].start; j--)
                if (SETS.Has(ins[j].mn)) return ins[j].mn == "neg" ? j : null;
            return null;
        }

        /// <summary>sbbq: the arms of the question that ends in the `sbb r,r` at k: (value with the carry, value without).  QuesTrySBBPattern
        /// 10045180: r is -1 or 0 and is made into two arms (A, B) by nothing (-1, 0), `neg` (1, 0), `add 1` (0, 1), `neg; sub 1` (0, -1), `add B` (B - 1, B),
        /// `neg; add B` (B + 1, B), `and A - B; add B` (two other constants), `and A` (A, 0) and `not; and B` (0, B), the last two with any operand.
        /// QuestionLower 10046840 takes the cheapest of the three patterns, the first one when they are equal (costs at 10006114 .. 1000614a, the first byte of
        /// each pair is for speed).  Built for speed two constants cost 6 as a conditional move, one arm 0 and the other no constant 4, and 1 / 0 less than
        /// 4 as a setcc.  So only four forms are a question's own: (-1, 0) 4, (0, -1), (B - 1, B) and (A, 0) 5 each; a compare with anything but 0 needs a
        /// `sub` for 2 more and leaves (-1, 0) alone, which wins the tie.  `and` with a variable, `not` and the longer runs were operations of the source
        /// (probe: `(x ? 0 : -1) &amp; y` keeps `neg; dec; and`, `x ? 0 : y` is a conditional move).
        /// The instructions taken in are left out of the walk (`folded`).  sbbq=1 = old form: every run of such steps is taken in</summary>
        (N, N) carried(string r, long n, long k) {
            if (opts.Get("sbbq") == "1") return carriedold(r, n, k);
            var none = (C(-1, n), C(0, n));
            if (negof(k) is { } g && ins[g].ops[0].reg is { } t) {                          // the pattern's own `sub` in front of the `neg`
                long q = g - 1;
                while (q >= B0[blk[k]].start && !written(ins[q]).Contains(t)) q--;
                if (q >= B0[blk[k]].start && ins[q].mn == "sub" && ins[q].ops[0].k == "r" && ins[q].ops[0].reg == t) return none;
            }
            Lst<(long j, string mn, Int c)> Y = [];
            foreach (var j in range(k + 1, B0[blk[k]].end)) {
                var y = ins[j];
                if (!touches(y, r) && !written(y).Contains(r)) continue;
                var o = y.ops.Count > 1 ? y.ops[1] : null;
                long w = Py.on(y.ops) ? fdiv(y.ops[0].w, 8) : 0;
                if (Y.Count == 2 || !(y.mn is "neg" or "inc" or "dec" or "add" or "sub" or "and") || y.ops[0].k != "r" || y.ops[0].reg != r || Py.on(readers(j)) ||
                    o is not null && o.k != "i" || w != n && !(y.mn == "and" && w == 4 && n == 8 && o!.val >= 0)) break;
                Y.Add((j, y.mn == "and" ? "and" : y.mn == "neg" ? "neg" : "add", y.mn switch { "neg" => 0, "inc" => 1, "dec" => -1, "sub" => -o!.val, _ => o!.val }));
            }
            (N, N) took(long m, Int a, Int b) {
                foreach (var y in Y.Cut(0, m)) folded.Add(y.j);
                return (C(sx(a, n), n), C(sx(b, n), n));
            }
            if (Y.Count > 1 && Y[0].mn == "neg" && Y[1].mn == "add" && Y[1].c == -1) return took(2, 0, -1);
            if (Y.Count > 0 && Y[0].mn == "add" && Y[0].c != 1) return took(1, Y[0].c - 1, Y[0].c);
            if (Y.Count > 0 && Y[0].mn == "and" && Y[0].c != 1) return took(1, Y[0].c, 0);
            return none;
        }
        (N, N) carriedold(string r, long n, long k) {
            var (a, b, V, W) = ((Int)(-1), (Int)0, C(-1, n), C(0, n));
            var skipped = new Set<string>(); bool store = false;
            foreach (var j in range(k + 1, B0[blk[k]].end)) {
                var y = ins[j]; bool reads = touches(y, r), writes = written(y).Contains(r);
                if (!reads && !writes) {
                    skipped |= set(written(y));
                    store |= y.mn == "call" || Py.on(y.ops) && y.ops[0].k == "m" && !(y.mn is "cmp" or "test");
                    continue;
                }
                if (!(y.mn is "neg" or "not" or "inc" or "dec" or "add" or "sub" or "and") || y.ops[0].k != "r" || y.ops[0].reg != r || Py.on(readers(j))) break;
                long w = fdiv(y.ops[0].w, 8); var o = y.ops.Count > 1 ? y.ops[1] : null;
                if (w != n && !(y.mn == "and" && w == 4 && n == 8 && o!.k == "i" && o.val >= 0)) break;
                if (o is not null && o.k != "i") {                                    // `and` with an operand that is no constant: the last step
                    if (y.mn != "and" || o.k == "r" && (o.reg == r || skipped.Contains(o.reg!)) || !(a == -1 && b == 0 || a == 0 && b == -1)) break;
                    if (o.k == "m" && (store || skipped.Contains(o.@base ?? "") || skipped.Contains(o.index ?? ""))) break;
                    folded.Add(j);
                    return a == 0 ? (C(0, n), val(o, k, (0, n))) : (val(o, k, (0, n)), C(0, n));
                }
                Int step(Int v) => sx(y.mn switch { "neg" => -v, "not" => ~v, "inc" => v + 1, "dec" => v - 1, "add" => v + o!.val, "sub" => v - o!.val, _ => v & o!.val }, n);
                (a, b) = (step(a), step(b));
                folded.Add(j);
            }
            return (C(a, n), C(b, n));
        }
        readonly Set<long> folded = [];

        // rclow.py:2404
        public void i_push(rcfn.Ins x, long k) {
            var o = x.ops[0];
            long r = fn.rsp[k] ?? throw new TypeError("unsupported operand type(s) for -: 'NoneType' and 'int'");
            wr(new Tup("s", r - 8), 8, o.k == "r" ? rd(o.reg, 8) : val(o, k, (0, 8)), k);
        }

        // rclow.py:2408
        public void i_pop(rcfn.Ins x, long k) {
            long? r = fn.rsp.Get(k);
            if (r is not null) wr(x.ops[0].reg, 8, rd(new Tup("s", r), 8), k);
        }

        // rclow.py:2413
        public void i_xchg(rcfn.Ins x, long k) {
            var (a, b) = x.Two();
            if (a.reg == b.reg) return;
            throw new rcfn.Unsupported("xchg");
        }

        // rclow.py:2419
        public rclow.St? locked(rcfn.Ins x, long k) {
            string mn = x.mn; var o = x.ops;
            long n = fdiv(o[0].w, 8);
            var p = addrof(o[0], k);
            string suf = n switch { 4 => "", 8 => "64", 2 => "16", 1 => "8", _ => throw new KeyError(repr(n)) };
            var need = readers(k);

            N op(string nm, params N[] a) => new("in", [p, .. a], (1, n), "_Interlocked" + nm + suf);
            if (mn is "xadd" or "xchg" && o[1].k == "r") {
                if (Py.on(need) && mn == "xadd") throw new rcfn.Unsupported("flags of lock xadd");
                return wr(o[1].reg, n, op(mn == "xadd" ? "ExchangeAdd" : "Exchange", rd(o[1].reg, n)), k);
            }
            if (mn == "cmpxchg") {
                wr(new Tup("t", k), n, rd("rax", n), k);
                wr("rax", n, op("CompareExchange", rd(o[1].reg, n), rd(new Tup("t", k), n)), k);
                if (Py.on(need)) flags("cmp", [rd("rax", n), rd(new Tup("t", k), n)], (0, n), k);
                return null;
            }
            if (mn is "inc" or "dec") {
                var e = op(mn == "inc" ? "Increment" : "Decrement");
                if (!Py.on(need)) {
                    S.Add(new St("eff", default, e, k));
                    return null;
                }
                wr(new Tup("t", k), n, e, k);
                flags("res", [rd(new Tup("t", k), n)], (0, n), k);
                return null;
            }
            if (mn is "bts" or "btr" && o[1].k == "i" && n is 4 or 8) {                             // the bit as it was: the carry flag
                var e = new N("in", [p, val(o[1], k, (1, n))], (2, 1), "_interlockedbittestand" + (mn == "bts" ? "set" : "reset") + (n == 8 ? "64" : ""));
                if (!Py.on(need)) {
                    S.Add(new St("eff", default, e, k));
                    return null;
                }
                wr(new Tup("t", k), 1, e, k);
                flags("bt", [rd(new Tup("t", k), 1)], (0, 1), k);
                return null;
            }
            string? nm = mn switch { "add" => "ExchangeAdd", "or" => "Or", "and" => "And", "xor" => "Xor", _ => null };
            // `lock xor [p], v` whose zero flag is read: `_InterlockedXor(p, v) == v` (or !=), the form MscLockXorPeep 101a9410 (ch13 13.11) gives when the result, also through one copy, is only compared with v itself.  Probe runs/low/claude/leafold/k1.cpp lx1, lx2
            int fr = 0; for (long j = k + 1; j < B0[blk[k]].end; j++) { if (cc(ins[j]) is not null) fr++; if (SETS.Has(ins[j].mn)) break; }       // the intrinsic stands in the condition: one reader only (review 8)
            if (mn == "xor" && Py.on(need) && fr == 1 && need.All(c => c is "e" or "ne") && o[1].k is "r" or "i") { var v = val(o[1], k, (0, n)); flags("cmp", [op(nm!, v), v.copy()], (0, n), k); return null; }
            if (nm is null || Py.on(need)) throw new rcfn.Unsupported("lock " + mn);
            S.Add(new St("eff", default, op(nm, val(o[1], k, (0, n))), k));
            return null;
        }

        // rclow.py:2449
        public void hint(rcfn.Ins x, long k, string nm, params rclow.N[] a) {
            Lst<N> p = Py.on(x.ops) ? [addrof(x.ops[0], k)] : [];
            S.Add(new St("eff", default, new N("in", [.. p, .. a], (8, 0), nm), k));
        }

        // rclow.py:2453
        public void i_mfence(rcfn.Ins x, long k) => hint(x, k, "_mm_mfence");

        // rclow.py:2456
        public void i_pause(rcfn.Ins x, long k) => hint(x, k, "_mm_pause");

        // rclow.py:2459
        public void i_prefetchnta(rcfn.Ins x, long k) => hint(x, k, "_mm_prefetch", C(0, 4));

        // rclow.py:2462
        public void i_prefetcht0(rcfn.Ins x, long k) => hint(x, k, "_mm_prefetch", C(1, 4));
        public void i_prefetcht1(rcfn.Ins x, long k) => hint(x, k, "_mm_prefetch", C(2, 4));
        public void i_prefetcht2(rcfn.Ins x, long k) => hint(x, k, "_mm_prefetch", C(3, 4));
        public void i_popcnt(rcfn.Ins x, long k) { long n = fdiv(x.ops[0].w, 8); put(x.ops[0], n, new N("in", [val(x.ops[1], k, (2, n))], (2, n), n == 8 ? "__popcnt64" : n == 2 ? "__popcnt16" : "__popcnt"), k); }

        // rclow.py:2465
        public void i_prefetchw(rcfn.Ins x, long k) => hint(x, k, "_m_prefetchw");

        // control
        // rclow.py:2469
        public void i_jmp(rcfn.Ins x, long k) {
            string t = B0[blk[k]].term;
            if (t == "jmp") return;
            if (t == "switch") {
                var f = fn.switches[k];
                Lst<Val> T = new(f.targets.Select(j => (Val)blk[j]));
                long? d = f.@default is null ? null : blk[f.@default.Value];
                S.Add(new St("sw", default, rd(f.reg, 4), k, new Tup(Val.Of(T), d)));
                return;
            }
            i_call(x, k, tail: true);
        }

        /// <summary>cells of the outgoing area that are written on every way to the call k, behind the last call before it</summary>
        // rclow.py:2481
        public Lst<rclow.N> given(long k) {
            Lst<N> @out = []; long? r = fn.rsp.Get(k);
            if (r is null) return @out;
            while (true) {
                long off = r.Value + 0x20 + 8 * @out.Count;
                if (off >= 0 || !slots.Has(off) || opts.Get("area16") != "0" && lowest < 0 && !inarea(off, r.Value)) return @out;
                Lst<(long, long)> todo = [(blk[k], k - 1)]; Set<long> seen = [];
                while (todo.Count > 0) {
                    var (bi, j) = todo.Pop();
                    var b = B0[bi];
                    bool put = false;
                    while (j >= b.start) {
                        var x = ins[j];
                        if (x.mn == "call") return @out;
                        if (Py.on(x.ops) && x.ops[0].k == "m" && x.mn.StartsWith("mov") && soff(x.ops[0], j) == off) {
                            if (flagged.Has(j) && opts.Get("hid") == "1") return @out;
                            taken.Add(j);
                            put = true;
                            break;
                        }
                        j -= 1;
                    }
                    if (!put) {
                        if (!Py.on(b.pred)) return @out;
                        foreach (long q in b.pred)
                            if (!seen.Has(q)) {
                                seen.Add(q);
                                todo.Add((q, B0[q].end - 1));
                            }
                    }
                }
                @out.Add(rd(new Tup("s", off), max(acc[off])));
            }
        }

        // rclow.py:2513
        public void i_call(rcfn.Ins x, long k, bool tail = false) {
            var o = x.ops[0];
            if (!args.Has(k)) throw new rcfn.Unsupported("call without a record");
            long? t = o.k == "i" ? (long)(o.val & Py.mask(64)) : null;
            Lst<N> a = t is not null ? [] : [val(o, k, (1, 8))];
            var L = args[k];
            a.Extend(L.Select(q => rd(q.Item1, q.Item2.Item2, q.Item2.Item1)));
            Lst<N> m = loose.Has(k) || scanned.Has(k) ? new(range(L.Count, 4).Select(i => rd(rcfn.ARG_G[i], 8))) : [];
            if (loose.Has(k) && L.Count <= 4 && !tail) m.Extend(given(k));
            // `_setjmp(jb)`: the front end's intrinsic (0xdb; 05.4.9), which the code generator gives the frame as a second argument (`mov rdx, rsp`): back to the intrinsic with its one argument,
            // so the compiler makes its own choices for the locals wanted behind it (GetFuncSetjmpInterf 101a59b0).  Known by name only (the debug file, the imports).  Probe runs/low/claude/leafold/sj.cpp sj3
            if (opts.Get("sjmp") != "0" && (t is long tt ? rcpe.setjmps().Get(tt) : o.k == "m" && o.@base == "rip" && o.target is long ts ? rcpe.setjmps().Get(ts) : null) is string sjn) {
                // the buffer: the first argument, also when it was in rcx already (review 22, sjf.cpp h2)
                var sj = new N("in", [L.Count >= 1 ? rd(L[0].Item1, 8, L[0].Item2.Item1) : rd("rcx", 8)], (1, 4), sjn);
                var ss = wr("rax", 4, sj, k);
                ss.alt = Val.Of(new Def("xmm0", 16, ss));                     // as behind a call: the scratch registers are the callee's
                return;
            }
            var c = new N("call", a + m, (0, 8), new Call(t, k, new(L.Select(q => (Ty)q.Item2)), m.Count));
            var tg = tagged(k, L);
            if (Py.on(tg)) c.call.tags = new(tg.Items.Select(q => ((long)q.k, (long)q.v)));
            if (sigs.Get(k)?.var == true) c.call.var = sigs[k]!.args.Count;
            foreach (var (i, (loc, ty)) in enumerate(c.call.var is null ? L.Cut(null, 4) : []))    // `movq r9, xmm3`: an argument behind the `...`
                if ((loc == $"xmm{i}" || loc == rcfn.ARG_G[i]) && twice_(k, i)) {
                    c.call.var = i;
                    break;
                }
            var s = wr("rax", 8, c, k);
            s.alt = Val.Of(new Def("xmm0", 16, s));
            if (tail) i_ret(x, k);
        }

        /// <summary>a double argument in xmm&lt;i> is passed in the integer register of its place too: the callee takes `...`</summary>
        // rclow.py:2539
        public bool twice_(long k, long i) {
            while (k > 0) {
                k -= 1;
                var y = ins[k];
                if (y.mn == "call" || y.mn[0] == 'j' || y.mn == "ret") return false;
                if (Py.on(y.ops) && y.ops[0].k == "r" && y.ops[0].reg == rcfn.ARG_G[i]) return y.mn == "movq" && y.ops[1].k == "r" && y.ops[1].reg == $"xmm{i}";
            }
            return false;
        }

        // rclow.py:2550
        public void i_ret(rcfn.Ins x, long k) {
            var r = ret;
            var e = r is null ? null : r.Value.Item1 is 5 or 12 ? rd("xmm0", r.Value.Item2, r.Value.Item1) : rd("rax", r.Value.Item2, r.Value.Item1);
            if (dec.own_ret == new Tup("?") && (r is null || r.Value.Item1 is not (5 or 12)))
                e = new N("pair", [e ?? rd("rax", 8), rd("xmm0", 4, 5)], (0, 0), r is not null);
            S.Add(new St("ret", default, e, k));
        }

        // scalar floating point
        // rclow.py:2558
        public rclow.N xval(rcfn.Op o, long k, long n) => o.k == "r" ? rd(o.reg, n, 5) : fload(o, k, n);

        /// <summary>a float operand in memory; from read-only data it is a literal, unless an object of the source lies there (static or
        /// extern const float): that one is a place in memory to the compiler, loaded again behind every store and call</summary>
        // rclow.py:2561
        public rclow.N fload(rcfn.Op o, long k, long n) {
            if (o.@base == "rip" && dec.sem.in_rdata(o.target!.Value) && (opts.Get("flit") == "0" || !fvars().Has(o.target.Value))) {
                var raw = fn.im.read(o.target.Value, n);
                double v = n == 4 ? raw.F32(0) : raw.F64(0);
                if (!double.IsNaN(v) && Py.abs(v) != double.PositiveInfinity) return new N("f", null, (5, n), v);
            }
            return mem(o, (5, n), k);
        }

        // rclow.py:2571
        public void fmove(rcfn.Ins x, long k, long n) {
            var (d, s) = x.Two();
            if (n == 4 && d.k == "r" && s.k == "r" && splatted(k)) {
                if (_live.Has(k)) wr(d.reg, n, new N("in", [xval(s, k, n)], (5, 4), "s1r"), k);
                return;
            }
            if (merges(k)) { var T = new Ty(n == 4 ? 12 : 13, 16); wr(d.reg, 16, new N("in", [rd(d.reg, 16, T.c), rd(s.reg, 16, T.c)], T, n == 4 ? "_mm_move_ss" : "_mm_move_sd"), k); }
            else if (d.k == "r") wr(d.reg, n, xval(s, k, n), k);
            else put(d, n, n == 4 && splats.Has(k) ? new N("in", [rd(s.reg, n, 5)], (5, 4), "s1r") : rd(s.reg, n, 5), k, (5, n));
        }

        static readonly bool MERGE = env("RC_MERGE") != "0";
        /// <summary>`movss a,b` between registers sets the lowest element of a and keeps the others: `_mm_move_ss(a, b)`.  A plain copy of a float is `movaps` (no copy for MscIsTupCopy 10067fe0), so this form comes from
        /// the intrinsic, or it is the first half of `_mm_set_ss` (behind `xorps a,a`) and `_mm_set1_ps` (in front of `shufps a,a,0`), where the old elements do not matter.  True when a held a vector and an
        /// instruction on whole vectors reads it afterwards.  Probe: runs/low/claude/mv1.cpp f1 to f3</summary>
        bool merges(long k) {
            var x = ins[k]; if (!MERGE || x.ops.Count != 2 || x.ops[0].k != "r" || x.ops[1].k != "r" || x.ops[0].reg == x.ops[1].reg) return false;
            string r0 = x.ops[0].reg!; var D = arriving(r0, [], k);
            bool same(rcfn.Ins y) => y.ops.Count > 1 && y.ops[0].k == "r" && y.ops[1].k == "r" && y.ops[0].reg == y.ops[1].reg;
            bool empty(long d) => d < 0 || ins[d].mn is "xorps" or "xorpd" or "pxor" && same(ins[d]) || ins[d].mn is "movss" or "movsd" or "movd" or "movq" && ins[d].ops[1].k == "m";
            if (D.Count == 0 || D.All(empty)) return false;
            HashSet<(long, string)> seen = []; var W = new Stack<(long, string)>([(k + 1, r0)]);
            while (W.Count > 0) {
                var (j, r) = W.Pop(); if (j >= ins.Count || !blk.Has(j) || !seen.Add((j, r))) continue;
                var y = ins[j]; bool stop = false, reads = y.ops.Any(o => o.k == "r" && o.reg == r);
                if (y.mn is "ret" or "call" or "jmp" && y.ops.Count > 0 && y.ops[0].k != "i") continue;
                if (reads) {
                    bool to = y.ops[0].k == "r" && y.ops[0].reg == r, twin = same(y), copy = y.mn is "movaps" or "movapd" or "movdqa";
                    if (copy && !to) { if (y.ops[0].k != "r") return true; W.Push((j + 1, y.ops[0].reg!)); }
                    else if (copy || y.mn is "xorps" or "xorpd" or "pxor" && twin || y.mn is "movss" or "movsd" or "movd" or "movq" && y.ops[1].k == "m") stop = true;
                    else if (y.mn is "shufps" && twin && y.ops[2].val == 0 || y.mn is "unpcklps" or "unpcklpd" or "movlhps" or "cvtps2pd" or "cvtpd2ps") stop = true;
                    else if (y.mn.EndsWith("ps") || y.mn.EndsWith("pd") || y.mn.StartsWith("p")) return true;
                    if (!stop && !to && y.mn is "cvtss2sd" or "cvtsd2ss") stop = false;
                }
                if (stop) continue;
                var q = B0[blk[j]]; if (j + 1 < q.end) W.Push((j + 1, r)); else foreach (long t in q.succ) if (B0.Has(t)) W.Push((B0[t].start, r));
            }
            return false;
        }

        /// <summary>`movss a,b` between registers whose result nobody reads: what is left of `t = _mm_set1_ps(x); .. *(float*)&t`.  The intrinsic is expanded to `movss t,x; shufps t,t,0`; only the lowest
        /// element is read, so the shuffle goes and the reader takes x itself (PpSsaRegCopy 10074ed0), but a `movss` between registers keeps the upper elements of its target, is no plain
        /// copy (MscIsTupCopy 10067fe0) and stays.  When a store still reads the target, the target holds that value.  Plain reads of an element or of a float never leave one.  Option set1; probes A8.cpp f2, s1_, s2_ against f1, f3, f4_, r1, r2; A6.cpp, A7.cpp</summary>
        bool splatted(long k) {
            if (_splat is null) {
                _splat = []; splats.Clear(); _live.Clear();
                if (opts.Get("set1") != "0")
                    foreach (var b in fn.blocks)
                        for (long j = b.start; j < b.end; j++) {
                            var x = ins[j];
                            if (x.mn != "movss" || x.ops[0].k != "r" || x.ops[1].k != "r" || x.ops[0].reg == x.ops[1].reg) continue;
                            string a = x.ops[0].reg!, v = x.ops[1].reg!;
                            bool over(rcfn.Ins y) => y.ops.Count == 2 && y.ops[0].k == "r" && y.ops[0].reg == a && y.mn.StartsWith("mov") && !(y.ops[1].k == "r" && y.ops[1].reg == a);
                            bool one(rcfn.Ins y) => y.mn == "movss" && y.ops[0].k == "m" && y.ops[1].reg == a;
                            long q = j + 1, used = 0;
                            for (; q < b.end && ins[q].mn != "ret" && !over(ins[q]); q++)
                                if (one(ins[q])) used++;
                                else if (ins[q].mn == "call" || ins[q].ops.Any(o => o.k == "r" && o.reg == a)) { used = -1; break; }
                            if (used < 0 || q >= b.end) continue;
                            if (used > 0) { _splat.Add(j); _live.Add(j); continue; }
                            // the store of the same value, in front of the move or behind it
                            long lo = lastwrite(v, j, b.start) ?? b.start - 1, hi = j + 1;
                            while (hi < b.end && !written(ins[hi]).Contains(v)) hi++;
                            var U = range(lo + 1, min(hi + 1, b.end)).Where(p => ins[p] is { mn: "movss" } y && y.ops[0].k == "m" && y.ops[1].k == "r" && y.ops[1].reg == v).ToLst();
                            if (U.Count != 1) continue;
                            _splat.Add(j); splats.Add(U[0]);
                        }
            }
            return _splat.Has(k);
        }
        Set<long>? _splat; readonly Set<long> splats = [], _live = [];

        // rclow.py:2578
        public void i_movss(rcfn.Ins x, long k) => fmove(x, k, 4);

        // rclow.py:2581
        public void i_movsd(rcfn.Ins x, long k) => fmove(x, k, 8);

        // rclow.py:2584
        public rclow.St? i_movaps(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            long c = x.mn.At(3) == 'd' ? 14 : x.mn.At(-1) == 'd' ? 13 : 12;
            var T = new Ty(c, 16) { any = x.mn.At(3) == 'u' || x.mn.At(-1) == 'u' };
            if (d.k == s.k && s.k == "r") return wr(d.reg, 16, rd(s.reg, 16), k);
            if (d.k == "r") return wr(d.reg, 16, mem(s, T, k), k);
            put(d, 16, rd(s.reg, 16), k, T);
            return null;
        }
        public rclow.St? i_movups(rcfn.Ins x, long k) => i_movaps(x, k);
        public rclow.St? i_movapd(rcfn.Ins x, long k) => i_movaps(x, k);
        public rclow.St? i_movupd(rcfn.Ins x, long k) => i_movaps(x, k);
        public rclow.St? i_movdqa(rcfn.Ins x, long k) => i_movaps(x, k);
        public rclow.St? i_movdqu(rcfn.Ins x, long k) => i_movaps(x, k);

        // rclow.py:2596
        public void fbin(rcfn.Ins x, long k, long op, long n) {
            var (d, s) = x.Two();
            wr(d.reg, n, B(op, rd(d.reg, n, 5), xval(s, k, n), n, 5), k);
        }

        // rclow.py:2600
        /// <summary>A relation of two floats is `comis`, == and != are `ucomis` (LoCmp 101860b0).  `ucomis` whose flags answer <, <=, > or >=, and `comis` whose flags answer == or !=, come from the
        /// intrinsics _mm_ucomi.._ss and _mm_comi.._ss on whole vectors: CgiLowerIntrin gives each its instruction and never exchanges the operands, CgiXmmCmpPeep 101a93e0 lets the jump or the
        /// choice read the flags of the instruction itself, turned round for `!` (option vcmp)</summary>
        // probe: runs/low/claude/uc/uc.cpp
        public void fcmp(rcfn.Ins x, long k, long n) {
            var (a, b) = x.Two();
            if (opts.Get("vcmp") != "0" && readers(k) is { Count: > 0 } R && R.All(c => x.mn.StartsWith("u") ? c is "a" or "ae" or "b" or "be" : c is "e" or "ne")) {
                var T = VT[n == 4 ? "__m128" : "__m128d"]; bool whole = (b.@base == "rip" ? b.target ?? 0 : b.disp) % 16 == 0;
                var q = b.k == "r" ? rd(b.reg, 16, T.Item1) : whole ? mem(b, T, k) : new N("in", [xval(b, k, n)], T, n == 4 ? "_mm_set_ss" : "_mm_set_sd");
                flags(x.mn.StartsWith("u") ? "vu" : "vc", [rd(a.reg, 16, T.Item1), q], T, k); return;
            }
            flags("f", [rd(a.reg, n, 5), xval(b, k, n)], (5, n), k);
        }

        // rclow.py:2604
        public rclow.St? i_xorps(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            if (s.k == "r" && s.reg == d.reg) return wr(d.reg, 16, new N("f", null, (5, 0), 0.0), k);
            wr(d.reg, 16, new N("in", [rd(d.reg, 16), mask(s, k)], (12, 16), "xorps"), k);
            return null;
        }
        public rclow.St? i_xorpd(rcfn.Ins x, long k) => i_xorps(x, k);
        public rclow.St? i_pxor(rcfn.Ins x, long k) => i_xorps(x, k);

        // rclow.py:2612
        public rclow.N mask(rcfn.Op o, long k) => o.k == "r" ? rd(o.reg, 16) : mem(o, (12, 16), k);

        /// <summary>a packed instruction is one _mm_* intrinsic (rcvec asked the compiler which)</summary>
        // rclow.py:2617
        public bool vecop(rcfn.Ins x, long k) {
            var O = x.ops;
            bool imm = Py.on(O) && O[-1].k == "i";
            foreach (var d in vecops().Get(x.mn) ?? []) {
                string ret = d.Str("ret");
                if (Py.on(d.List("imm")) != imm || ret != "void" && !VT.Has(ret)) continue;
                Lst<N> a = []; bool fits = true;
                foreach (var (q, (t0, j)) in enumerate(zip(d.List("args"), d.List("order")))) {
                    string t = (string)t0;
                    if (j.IsNone || j >= O.Count) { fits = false; break; }
                    var o = O[(long)j];
                    if (d.List("imm").Contains(q)) a.Add(C(o.val & 255, 4));
                    else if (t.EndsWith("*")) {
                        if (o.k != "m") { fits = false; break; }
                        a.Add(addrof(o, k));
                    } else if (!VT.Has(t)) { fits = false; break; }
                    else if (VT[t].Item2 == 16) a.Add(o.k == "r" ? rd(o.reg, 16, VT[t].Item1) : mem(o, VT[t], k));
                    else if (o.k == "m" && fdiv(o.w, 8) < 4) a.Add(cv(VT[t], mem(o, (2, fdiv(o.w, 8)), k)));
                    else a.Add(val(o, k, VT[t]));
                }
                if (fits) {
                    if (ret == "void") S.Add(new St("eff", default, new N("in", a, (8, 0), d.Str("name")), k));
                    else {
                        var T = VT[ret];
                        wr(O[0].reg, T.Item2, new N("in", a, T, d.Str("name")), k);
                    }
                    return true;
                }
            }
            return false;
        }

        // rclow.py:2652
        public void i_andps(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            wr(d.reg, 16, new N("in", [rd(d.reg, 16), mask(s, k)], (12, 16), "andps"), k);
        }
        public void i_andpd(rcfn.Ins x, long k) => i_andps(x, k);

        // rclow.py:2658
        public void i_sqrtps(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            wr(d.reg, 16, new N("in", [mask(s, k)], (12, 16), "sqrtps"), k);
        }

        /// <summary>packed logic on one float: the sign flipped or cleared; packed square root of one float</summary>
        // rclow.py:2662
        public void bitops() {
            Lst<N> defs(N n, Set<long> seen) {
                if (n.op != "r") return [n];
                Lst<N> @out = [];
                foreach (var d in n.d ?? []) {
                    if (seen.Has(d.id)) continue;
                    seen.Add(d.id);
                    if (d.st is null) @out.Add(d.entry != -1 ? new N("f", null, @params[d.entry ?? throw new TypeError("list indices must be integers or slices, not NoneType")].Item2 ?? (12, 16)) : new N("?"));
                    else if (d.st.e!.op == "r" && d.st.e.T.n == 16) @out.Extend(defs(d.st.e, seen));
                    else @out.Add(ReferenceEquals(d.st.d.Obj, d) ? d.st.e : new N("f", null, (5, 0)));
                }
                return @out;
            }

            long width(Lst<N> b, bool neg) {
                long n = 0, m;
                foreach (var e in b) {
                    if (e.op == "f" && e.T.n is 4 or 8 && neg && e.x == 0 && str(e.x)[0] == '-') m = e.T.n;
                    else if (e.op == "m" && Py.on(e.mem.va) && dec.sem.in_rdata(e.mem.va!.Value)) {
                        var (f, d) = neg ? (0x80000000L, shl(1, 63)) : (0x7fffffffL, shl(1, 63) - 1);
                        var v = fn.im.read(e.mem.va.Value, 16);
                        m = v == U32(f) + U32(f) + U32(f) + U32(f) ? 4 : v == U64(d) + U64(d) ? 8 : 0;
                    } else m = 0;
                    if (m == 0 || n != 0 && m != n) return 0;
                    n = m;
                }
                return n;
            }

            foreach (long i in order)
                foreach (var s in B[i].S) {
                    var e = s.e!;
                    if (s.kind != "def" || e.op != "in" || e.s is not ("xorps" or "andps" or "sqrtps")) continue;
                    var D = defs(e.a[0]!, []);
                    bool packed = any(D, x => VCL.Contains(x.T.c) && x.op != "call");
                    if (e.x == "sqrtps") {
                        var t = set(D.Where(x => x.T.c == 5 && x.T.n != 0).Select(x => x.T.n));
                        if (packed || t != new Set<long> { 4 }) e.x = "_mm_sqrt_ps";
                        else (e.a[0]!.T, e.T, e.x, s.dd.size) = ((5, 4), (5, 4), "sqrtf", 4);
                        continue;
                    }
                    long n = packed ? 0 : width(defs(e.a[1]!, []), e.x == "xorps");
                    if (n == 0) {
                        e.x = e.x == "xorps" ? "_mm_xor_ps" : "_mm_and_ps";
                        continue;
                    }
                    var r = e.a[0]!;
                    (r.T, s.dd.size) = ((5, n), n);
                    if (e.x == "xorps") s.e = new N("u", [r], (5, n), NEG);
                    else if (n == 4 && opts.Get("fabs") != "0" && !fast)
                        // /fp:precise: every library form (fabsf, fabs, abs) goes through double (cvtss2sd, andpd, cvtpd2ps);
                        // the mask on the float itself is `x < 0 ? -x : x` of one variable (MscQuestionToAbs 1018ed30)
                        s.e = new N("sel", [new N("cmp", [r, new N("f", null, (5, 4), 0.0)], (5, 4), 3), new N("u", [r.copy()], (5, 4), NEG), r.copy()], (5, 4));
                    else {
                        var x = n == 8 ? r : new N("cv", [r], (5, 8));
                        x = new N("in", [x], (5, 8), "fabs");
                        s.e = n == 8 ? x : new N("cv", [x], (5, 4));
                    }
                }
        }

        // rclow.py:2727
        public void i_sqrtss(rcfn.Ins x, long k) => wr(x.ops[0].reg, 4, new N("in", [xval(x.ops[1], k, 4)], (5, 4), "sqrtf"), k);

        // rclow.py:2730
        public void i_sqrtsd(rcfn.Ins x, long k) => wr(x.ops[0].reg, 8, new N("in", [xval(x.ops[1], k, 8)], (5, 8), "sqrt"), k);

        // rclow.py:2733
        public void i_cvtsi2ss(rcfn.Ins x, long k, long n = 4) {
            var (d, s) = x.Two();
            wr(d.reg, n, new N("cv", [val(s, k, (1, fdiv(s.w, 8)))], (5, n), s.w == 32 ? "signed" : null), k);
        }

        // rclow.py:2737
        public void i_cvtsi2sd(rcfn.Ins x, long k) => i_cvtsi2ss(x, k, 8);

        // rclow.py:2740
        public void i_cvttss2si(rcfn.Ins x, long k, long n = 4) {
            var (d, s) = x.Two();
            wr(d.reg, fdiv(d.w, 8), cv((1, fdiv(d.w, 8)), xval(s, k, n)), k);
        }

        // rclow.py:2744
        public void i_cvttsd2si(rcfn.Ins x, long k) => i_cvttss2si(x, k, 8);

        // rclow.py:2747
        public void i_cvtss2sd(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            wr(d.reg, 8, cv((5, 8), xval(s, k, 4)), k);
        }
        public void i_cvtps2pd(rcfn.Ins x, long k) => i_cvtss2sd(x, k);

        // rclow.py:2753
        public void i_cvtsd2ss(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            wr(d.reg, 4, cv((5, 4), xval(s, k, 8)), k);
        }
        public void i_cvtpd2ps(rcfn.Ins x, long k) => i_cvtsd2ss(x, k);

        // rclow.py:2759
        public rclow.St? i_movd(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            long n = fdiv((d.k == "r" && d.reg!.StartsWith("xmm") ? s : d).w, 8);
            n = x.rexw ? 8 : n == 16 ? 4 : n;
            if (d.k == "r" && d.reg!.StartsWith("xmm")) return wr(d.reg, n, new N("bits", [val(s, k, (0, n))], (0, n)), k);
            put(d, n, new N("bits", [rd(s.reg, n)], (0, n)), k);
            return null;
        }
        public rclow.St? i_movq(rcfn.Ins x, long k) => i_movd(x, k);

        // rclow.py:2769
        public void i_cvtdq2ps(rcfn.Ins x, long k, long n = 4) {
            var (d, s) = x.Two();
            wr(d.reg, n, new N("cv", [new N("unbits", [rd(s.reg, 4)], (1, 4))], (5, n), "signed"), k);
        }

        // rclow.py:2773
        public void i_cvtdq2pd(rcfn.Ins x, long k) => i_cvtdq2ps(x, k, 8);

        // rclow.py:2776
        public void i_unpcklps(rcfn.Ins x, long k) {
            var (d, s) = x.Two();
            if (d.k == s.k && s.k == "r" && d.reg == s.reg) return;                                                 // float -> double: the pair is made for cvtps2pd
            if (!vecop(x, k)) throw new rcfn.Unsupported(x.mn);
        }
        public void i_unpcklpd(rcfn.Ins x, long k) => i_unpcklps(x, k);

        // ---- webs
        /// <summary>On the way out of a test where r == C holds, the compiler takes r for the constant C (assertions of
        /// GoptFindCopyValue), and `x = C;` there leaves no instruction when x gets the same register.  Inverse: where the
        /// assignment separates the tested value from the values read behind the join, it is written out.
        /// mode: "" only where a reader takes fewer bytes than the tested value has, "all" everywhere, "0" never</summary>
        // rclow.py:2794
        public void edges(string mode) {
            edged = 0;
            if (mode == "0") return;
            Dict<long, (string, long, Val, long)> cand = new(); long more = 0;
            foreach (long i in order) {                                // block -> (register, bytes tested, constant, way out)
                var b = B[i];
                var t = Py.on(b.S) ? b.S[-1] : null;
                if (t is null || t.kind != "br" || t.e!.op != "cc" || t.e.x != "e" && t.e.x != "ne" || t.x == b.next || set(b.succ).Count != 2) continue;
                long? f0 = next(range(b.S.Count - 2, -1, -1).Where(k => b.S[k].kind == "def" && b.S[k].dd.loc == "fl").Select(k => (long?)k), null);
                if (f0 is not long f || b.S[f].e!.op != "fl" || b.S[f].e!.x != "res" && b.S[f].e!.x != "cmp") continue;
                var a = b.S[f].e!.a;
                if (a[0]!.op != "r" || !a[0]!.x.IsStr || a.Count > 1 && a[1]!.op != "c" ||
                    any(b.S.Cut(f), q => q.kind == "def" && (q.dd.loc == a[0]!.x || q.e!.op == "call"))) continue;
                Val @out = t.e.x == "e" ? t.x : b.next;
                if (!@out.IsNone && B.Has((long)@out)) cand[i] = (a[0]!.s, Py.abs(b.S[f].e!.T.n), a.Count > 1 ? a[1]!.x : 0, (long)@out);
            }
            Dict<long, (string, long, Val, long)>? used = null;
            while (Py.on(cand)) {
                Dict<long, Def> V = new();
                foreach (var (i, c) in cand.Items) V[i] = new Def(c.Item1, c.Item2, null);
                Dict<long, Set<Def>> pre = new(); Dict<long, long> up = new(); Dict<long, Lst<long>> reads = new(); Set<long> bad = [];

                long find(long x) {
                    while (up.SetDefault(x, x) != x) {
                        up[x] = up[up[x]];
                        x = up[x];
                    }
                    return x;
                }

                Dict<Val, Set<Def>> run(Blk b, Dict<Val, Set<Def>> st, bool rec) {
                    foreach (var s in b.S) {
                        if (rec)
                            foreach (var n in s.nodes())
                                if (n.op == "r") {
                                    var D = st.Get(n.x);
                                    foreach (var d in D ?? []) {
                                        long h = find(D!.First().id);
                                        up[find(d.id)] = h;
                                        reads.SetDefault(d.id, () => []).Add(n.T.n != 0 ? Py.abs(n.T.n) : 8);
                                    }
                                }
                        if (s.kind == "def") {
                            if (s.e!.op == "call" || calls(s.e))
                                foreach (string r in killed(s.e)) st.Pop(r, null!);
                            st[s.dd.loc] = [s.dd];
                        }
                    }
                    return st;
                }
                Dict<Val, Set<Def>> ent = new();
                foreach (var (loc, _) in @params) ent[loc] = [new Def(loc, 8, null)];
                foreach (string r in rcfn.SAVED) ent.SetDefault(r, new Set<Def> { new Def(r, 8, null) });
                Dict<long, Dict<Val, Set<Def>>> IN = new() { [order[0]] = ent }; Lst<long> work = [order[0]];
                while (Py.on(work)) {
                    long i = work.Pop();
                    var st = run(B[i], IN[i].Copy(), false);
                    foreach (long q in B[i].succ) {
                        var m = st.Copy();
                        if (cand.Has(i) && cand[i].Item4 == q) {
                            pre[i] = st.Get(cand[i].Item1) ?? [];
                            m[cand[i].Item1] = [V[i]];
                        }
                        var o = IN.Get(q);
                        if (o is not null) m = new(o.Keys.Where(l => m.Has(l)).Select(l => (l, o[l] | m[l])).ToLst());
                        if (m != o) {
                            IN[q] = m;
                            if (!work.Contains(q)) work.Add(q);
                        }
                    }
                }
                foreach (long i in order)
                    if (IN.Has(i)) run(B[i], IN[i].Copy(), true);
                foreach (var (i, v) in V.Items) {
                    var R = reads.Get(v.id);
                    if (!Py.on(R) || !Py.on(pre.Get(i)) || any(pre[i], d => find(d.id) == find(v.id))) bad.Add(i);              // nobody reads it, or it is still the tested variable
                    else if (max(R!) > cand[i].Item2 && !(cand[i].Item2 == 4 && all(pre[i], d => d.size <= 4))) bad.Add(i);      // more is read than was tested
                    else if (mode != "all" && !(max(R!) < 8 && any(pre[i], d => d.size == 8) &&
                                                max(pre[i].Select(d => reads.Has(d.id) ? reads[d.id][0] : 0)) == 8)) {
                        bad.Add(i);
                        more += 1;
                    }
                }
                if (!Py.on(bad)) {
                    used = cand;
                    break;
                }
                foreach (long i in bad) cand.Del(i);
            }
            foreach (var (i, (loc, n, c, q)) in (used ?? new()).Items) {
                var (b, t) = (B[i], B[q]);
                var w = new St("def", default, new N("c", null, (0, n), c), b.S[-1].k);
                w.d = Val.Of(new Def(loc, n, w));
                if (t.pred.Count == 1) {
                    t.S.Insert(0, w);
                    continue;
                }
                var E = new Blk(nid);
                nid += 1;
                (E.S, E.succ, E.pred, E.term, E.next) = ([w], [q], [i], "fall", q);
                B[E.id] = E;
                order.Insert(order.Index(i) + 1, E.id);
                t.pred = new(t.pred.Select(p => p == i ? E.id : p));
                b.succ = new(b.succ.Select(p => p == q ? E.id : p));
                if (b.S[-1].x == q) b.S[-1].x = E.id;
                if (b.next == q) b.next = E.id;
            }
            edged = (used?.Count ?? 0) + more;                         // choices, taken or not
        }

        /// <summary>reaching definitions, joined through the reads they reach</summary>
        // rclow.py:2901
        public void webs() {
            var UND = new Def("?", 0, null);
            Dict<Val, Set<Def>> ent = new();
            pdef = [];
            foreach (var (loc, T) in @params) {
                var d = new Def(loc, 8, null, entry: pdef.Count);
                ent[loc] = [d];
                pdef.Add(d);
            }
            foreach (string r in rcfn.SAVED) ent.SetDefault(r, new Set<Def> { new Def(r, 8, null, entry: -1) });
            Set<Def> U = [UND];

            var carried = new HashSet<Def>();                   // definitions in scratch registers that a call of a function of this binary left standing
            Dict<Val, Set<Def>> run(Blk b, Dict<Val, Set<Def>> st, bool rec, List<Dict<Val, Set<Def>>>? snaps = null) {
                var via = new Dictionary<string, long>();       // scratch registers a call of a function of this binary left standing, by its target
                foreach (var s in b.S) {
                    if (snaps is not null && s.kind == "def" && (s.e!.op == "call" || calls(s.e))) snaps.Add(st.Copy());      // what a call that raises an exception leaves
                    if (rec)
                        foreach (var n in s.nodes())
                            if (n.op == "r") { n.d = st.Get(n.x, U); if (n.x.IsStr && via.TryGetValue((string)n.x, out long vt) && !n.d.Has(UND)) rcfn.knownby(fn.va, vt); }
                    if (s.kind == "def") {
                        HashSet<string>? KC = null;
                        if (s.e!.op == "call" || calls(s.e)) {
                            var K = KC = killed(s.e).ToHashSet();
                            foreach (string r in K) st[r] = U;
                            if (s.e.call is { } cc && cc.t is long ct && ct > 0xffff) {
                                // the code behind the call relies on the callee's own register set (rcfn.kept, on every way on): the compiler knew the callee (review 13, finding 6: a read in another block)
                                if (K.Count < rcfn.VOLATILE.Count) rcfn.knownby(fn.va, ct);
                                foreach (string r in rcfn.VOLATILE) if (!K.Contains(r) && st.Has(r)) { via[r] = ct; foreach (var dd0 in st[r]) carried.Add(dd0); }
                            }
                            st["fl"] = U;
                            if (K.Contains("xmm0")) st["xmm0"] = [s.altd!];
                        }
                        // what a partial write leaves standing; the rest of a register a call only left alone is of no meaning (`setbe r8b` behind the call does not read r8's old value)
                        if (rec) s.x = Val.Of(st.Get(s.dd.loc, U) is var sd && sd.Any(carried.Contains) ? U : sd);
                        // a callee that does not write rax has no result: rax keeps the value in front of the call (review 13)
                        if (KC is null || !(s.dd.loc.IsStr && (string)s.dd.loc is "rax" or "xmm0" && !KC.Contains((string)s.dd.loc))) { st[s.dd.loc] = [s.dd]; if (s.dd.loc.IsStr) via.Remove((string)s.dd.loc); }
                    }
                }
                return st;
            }

            long first = order[0];
            Dict<long, Dict<Val, Set<Def>>> IN = new() { [first] = ent };
            Lst<long> work = [first];
            // the body behind `__except` is entered from every call of the `__try` body (an exception), not only from the way in front of the body the lifter gave it (rcfn sehbr):
            // what the body's blocks hold at their start, at each call and at their end reaches it as well (RC_SEH; runs/low/review23/vj.cpp t3, vv.cpp t1)
            var exc = new Dict<long, Lst<long>>();
            foreach (var (p, tb) in fn.sehbr.Items)
                if (fn.sehsi.TryGet(p, out long si) && si < fn.scopes.Count && fn.at.TryGet(fn.scopes[(int)si].begin, out long qb) && fn.at.TryGet(fn.scopes[(int)si].end, out long qe))
                    foreach (var fb in fn.blocks) if (qb <= fb.start && fb.start < qe && B.Has(fb.idx) && B.Has(tb)) exc.SetDefault(fb.idx, () => []).Add(tb);
            void flow(long s, Dict<Val, Set<Def>> st) {
                Dict<Val, Set<Def>> m;
                if (!IN.Has(s)) m = st.Copy();
                else {
                    var o = IN[s];
                    m = new();
                    foreach (var l in set(o.Keys) | set(st.Keys)) m[l] = o.Get(l, U) | st.Get(l, U);
                }
                if (m != IN.Get(s)) {
                    IN[s] = m;
                    if (!work.Contains(s)) work.Add(s);
                }
            }
            while (Py.on(work)) {
                long i = work.Pop();
                var snaps = exc.Has(i) ? new List<Dict<Val, Set<Def>>> { IN[i].Copy() } : null;
                var st = run(B[i], IN[i].Copy(), false, snaps);
                foreach (long s in B[i].succ) flow(s, st);
                if (snaps is not null) { snaps.Add(st); foreach (long h in exc[i]) foreach (var sn in snaps) flow(h, sn); }
            }
            foreach (long i in order) run(B[i], IN.Has(i) ? IN[i].Copy() : new(), true);
            // partial writes read back wider: the rest of the register was cleared before
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "r" && n.T.n is 4 or 8 or -4)
                            foreach (var d in n.d!)
                                if (d.st is not null && d.size is 1 or 2 && ReferenceEquals(d.st.d.Obj, d) && n.T.n != -4)
                                    (d.st.e, d.size) = (cv((2, 4), d.st.e!), 4);
            bitops();
            arity(UND);
            leftover(UND);
            argbytes();
            wide48(UND);
            Dict<long, long> up = new();

            long find(long a) {
                while (up.SetDefault(a, a) != a) {
                    up[a] = up[up[a]];
                    a = up[a];
                }
                return a;
            }

            D = new();
            foreach (var d in pdef) D[d.id] = d;
            foreach (long i in order)
                foreach (var s in B[i].S)
                    if (s.kind == "def") {
                        D[s.dd.id] = s.dd;
                        if (s.altd is Def q) D[q.id] = q;
                    }
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "r") {
                            var L = sorted(n.d!.Where(d => !ReferenceEquals(d, UND) && d.entry != -1), d => d.id);
                            foreach (var d in L.Cut(1)) {
                                long h = find(L[0].id);
                                up[find(d.id)] = h;
                            }
                            n.d = new(L);
                        }
            foreach (var (x, y) in updated(UND).ToList()) up[find(x)] = find(y);
            foreach (var (x, y) in summed(UND, find)) up[find(x)] = find(y);
            foreach (var (x, y) in reloaded(find)) up[find(x)] = find(y);
            W = new();
            foreach (long i in D) W.SetDefault(find(i), () => []).Add(D[i]);
            Dict<long, long> num = new(enumerate(sorted(W)).Select(q => (q.x, q.i)));
            W = new(W.Items.Select(q => (num[q.k], q.v)).ToLst());
            webof = new();
            foreach (var (w, L) in W.Items)
                foreach (var d in L) webof[d.id] = w;
            pweb = new(pdef.Select(d => webof[d.id]));
            (size, cls, xmm) = (new(), new(), new());
            puns();
            vectors();
            widths();
        }

        /// <summary>how many copied ends uncopy() took out</summary>
        public long uncopies;
        /// <summary>an end that stands behind two ways.  FgCodeMotion 10048d90 (second part) puts a copy of the code behind a label in the place of every `jmp` there, when it is at most 20 bytes up to the next return or jump.
        /// Two ends of the same instructions are such copies when one of them works with a register that holds a known constant on its way: in an end of its own the front (constant propagation of the optimizer) would have folded
        /// it.  The second one goes, the first one's way leads to the other: what both read is one variable, set on both ways.  Option uncopy: "0" off, "all" without asking for the constant</summary>
        static readonly int UNCOPYN = env("RC_UNCOPYN") is { Length: > 0 } un ? int.Parse(un) : 0;
        public void uncopy() {
            uncopies = 0; var how = opts.Get("uncopy"); if (how == "0" || fn.eh is not null) return;
            bool rest(rcfn.Ins x) => x.mn is "ret" or "pop" or "jmp" || x.mn is "add" or "lea" && x.ops[0].k == "r" && x.ops[0].reg == "rsp" || x.mn!.StartsWith("mov", StringComparison.Ordinal) && x.ops[0].k == "r" && CALLEE.Has(x.ops[0].reg!) && x.ops[1].k == "m";
            var ends = fn.blocks.Where(b => b.end > b.start && B.Has(b.idx) && ins[b.end - 1].mn is "ret" or "jmp" && b.term is "ret" or "jmp" or "tail").ToList();
            // the register that holds a constant in front of instruction k and is read by one of the instructions k..e before it is written again
            bool known(long start, long k, long e) {
                for (long j = k - 1; j >= start; j--) {
                    var x = ins[j]; if (x.ops.Count != 2 || x.ops[0].k != "r" || !(x.mn == "xor" && x.ops[1].k == "r" && x.ops[1].reg == x.ops[0].reg || x.mn == "mov" && x.ops[1].k == "i")) continue;
                    string r = x.ops[0].reg!; if (range(j + 1, k).Any(q => written(ins[q]).Contains(r))) continue;
                    for (long q = k; q < e; q++) {
                        var y = ins[q]; bool mem = y.ops.Any(o => o.k == "m" && o.@base != r && o.index != r) || y.mn == "mov" && y.ops.Count == 2 && y.ops[0].k == "r";      // a copy into a register: CleanSsaMdSubstConst 1013f7e0 makes it itself
                        if (!(y.mn == "xor" && y.ops.Count == 2 && y.ops[0].k == "r" && y.ops[1].k == "r" && y.ops[0].reg == y.ops[1].reg) && y.ops.Select((o, z) => (o, z)).Any(o => o.o.k == "r" && o.o.reg == r && !(o.z == 0 && (y.mn!.StartsWith("mov", StringComparison.Ordinal) || y.mn is "lea" or "pop")) && !mem
                                || o.o.k == "m" && (o.o.@base == r || o.o.index == r))) return true;
                        if (written(y).Contains(r)) break;
                    }
                }
                return false;
            }
            for (int p = 0; p < ends.Count; p++) for (int q = p + 1; q < ends.Count; q++) {
                var (a, b) = (ends[p], ends[q]); if (a.term != b.term || a.term == "jmp" && a.succ[0] != b.succ[0]) continue;
                long n = 0; while (n < a.end - a.start && n < b.end - b.start && (n == 0 && a.term == "jmp" || ins[a.end - 1 - n].text == ins[b.end - 1 - n].text)) n++;
                while (n > 0 && rest(ins[a.end - n])) n--;
                if (n == 0 || n == a.end - a.start && n == b.end - b.start) continue;
                var (ka, kb) = (a.end - n, b.end - n);
                // test (RC_UNCOPYN=N): without the proof when N or more ends of the function are this same end (the cases of a switch: FgCodeMotion 10048d90 copies one end to every jump, 20.97)
                bool many = UNCOPYN > 0 && ends.Count(e => e.term == a.term && e.end - e.start >= n && range(n).All(j => ins[e.end - 1 - j].text == ins[a.end - 1 - j].text)) >= UNCOPYN;
                if (how != "all" && !many && !known(a.start, ka, a.end) && !known(b.start, kb, b.end)) continue;
                // the blocks that hold the two ends (a conditional move has cut them), and the place where each one starts
                (long, int)? place(long k, long e) { foreach (long i in order) for (int z = 0; z < B[i].S.Count; z++) if (B[i].S[z].k >= k && B[i].S[z].k < e) return (i, z); return null; }
                if (place(ka, a.end) is not (long, int) A || place(kb, b.end) is not (long, int) C || B[A.Item1].S.Skip(A.Item2).Any(s => s.k < ka || s.k >= a.end) || B[C.Item1].S.Skip(C.Item2).Any(s => s.k < kb || s.k >= b.end)) continue;
                var gone = order.Where(i => i != A.Item1 && B[i].S.Count > 0 && B[i].S.All(s => s.k >= ka && s.k < a.end)).ToList();
                // cut in front of the end that stays
                var Q = B[C.Item1]; long at = Q.id;
                if (C.Item2 > 0) {
                    at = max(B.Keys) + 1; var N = new Blk(at); (N.S, N.succ, N.pred, N.term, N.next) = (Q.S.Cut(C.Item2), Q.succ, [Q.id], Q.term, Q.next);
                    foreach (long t in N.succ) B[t].pred = [.. B[t].pred.Select(x => x == Q.id ? at : x)];
                    B[at] = N; order.Insert(order.Index(Q.id) + 1, at); Q.S = Q.S.Cut(null, C.Item2); (Q.succ, Q.term, Q.next) = ([at], "fall", at);
                }
                // and take the other one out
                var F = B[A.Item1]; foreach (long t in F.succ) if (!gone.Contains(t)) B[t].pred = [.. B[t].pred.Where(x => x != F.id)];
                foreach (long g in gone) { foreach (long t in B[g].succ) if (!gone.Contains(t)) B[t].pred = [.. B[t].pred.Where(x => x != g)]; order.Remove(g); B.Del(g); }
                F.S = F.S.Cut(null, A.Item2); (F.succ, F.term, F.next) = ([at], "jmp", at); B[at].pred.Add(F.id);
                uncopies++; ends.RemoveAt(p); p--; break;
            }
        }
        /// <summary>how many widened values wide48() gave a variable of their own</summary>
        public long wide48s;
        /// <summary>`cdqe; test rax, rax` and later `test eax, eax` of the same register, which another way sets as 4 bytes.  A compare of `(8 bytes) x` with a constant takes the 4 bytes of x: OptFuncExpr, run on each tree by
        /// Vectorize_Finish 1009b380, drops the widening once GoptSingleUseCopyProp has put it into the compare, which it does for a value with one reader.  So a compare that is still 8 bytes wide reads a variable of
        /// 8 bytes with a second reader: `s8 w = x; if (w == 0) ..; v = (s4)w`.  Option w48: "0" off</summary>
        void wide48(Def UND) {
            wide48s = 0; if (opts.Get("w48") == "0") return;
            var U = new Dictionary<long, List<(St s, N n)>>();
            foreach (long i in order) foreach (var s in B[i].S) foreach (var n in s.nodes()) if (n.op == "r" && n.d is not null) foreach (var d in n.d) { if (!U.TryGetValue(d.id, out var L)) U[d.id] = L = []; L.Add((s, n)); }
            foreach (long i in order) for (int z = 0; z < B[i].S.Count; z++) {
                var s = B[i].S[z]; if (s.kind != "def" || !s.dd.loc.IsStr || s.dd.size != 8 || s.e is not { op: "cv" } e || e.T.c != 1 || e.T.n != 8 || e.a[0]!.T.n != 4 || e.a[0]!.T.c == 5 || e.a[0]!.op == "c") continue;
                var d = s.dd; if (!U.TryGetValue(d.id, out var R) || !R.Any(u => u.n.d!.Count > 1) || R.Any(u => u.n.d!.Count > 1 && Py.abs(u.n.T.n) is 0 or > 4 || u.n.d!.Any(q => ReferenceEquals(q, UND) || q.entry == -1))) continue;
                if (!R.Any(u => u.n.d!.Count == 1 && u.n.T.n == 8 && u.s.kind == "def" && u.s.dd.loc == "fl" && u.s.e is { op: "fl" } f && ReferenceEquals(f.a[0], u.n) && (f.a.Count == 1 || f.a[1]!.op == "c"))) continue;
                var w = new Def(d.loc, 8, s); s.d = Val.Of(w);
                var low = new N("r", null, (1, 4), d.loc) { d = [w] }; var t = new St("def", Val.Of(d), low, s.k); (d.size, d.st) = (4, t);
                foreach (var u in R) if (u.n.d!.Count == 1) u.n.d = [w];
                B[i].S.Insert(z + 1, t); z++; wide48s++;
            }
        }
        /// <summary>how many variables reloaded() joined with the value they hold</summary>
        public long reloads;
        /// <summary>a variable that is set more than once, each time by a copy of one and the same value, is that value: `mov [rsp+8], rcx; ..; mov rcx, [rsp+8]` is a parameter the allocator has put into its home place
        /// (NColSpillVar stores behind the definition and reads in front of the uses), `mov r9, rdi` on two ways the same argument set up twice.  Nobody writes such a copy, and the optimizer would have put the value in its place
        /// (GoptGlobalCopyProp).  The value: a parameter, or a definition that runs once at most (its block lies in no loop).  Option reld: "0" off</summary>
        IEnumerable<(long, long)> reloaded(Func<long, long> find) {
            reloads = 0; var Z = new List<(long, long)>(); if (opts.Get("reld") == "0") return Z;
            var webs = new Dictionary<long, List<Def>>(); foreach (long i in D) { long w = find(i); if (!webs.TryGetValue(w, out var L)) webs[w] = L = []; L.Add(D[i]); }
            var home = new Dictionary<long, long>(); foreach (long i in order) foreach (var s in B[i].S) if (s.kind == "def") { home[s.dd.id] = i; if (s.altd is Def q) home[q.id] = i; }
            // what a plain copy of the whole register reads
            Def? source(Def d) => d.st is { kind: "def", e: { op: "r" } e } s && ReferenceEquals(s.d.Obj, d) && s.altd is null && e.d is { Count: > 0 } && (e.T.n == d.size || -e.T.n == d.size) ? e.d.First() : null;
            var multi = webs.Where(w => w.Value.Count > 1 && w.Value.Count(d => source(d) is null) <= 1).ToList();
            if (multi.Count == 0) return Z;
            bool loop(long b) { var seen = new HashSet<long>(); var todo = new Stack<long>(B[b].succ); while (todo.Count > 0) { long x = todo.Pop(); if (x == b) return true; if (seen.Add(x)) foreach (long y in B[x].succ) todo.Push(y); } return false; }
            foreach (var root in multi.SelectMany(w => origins(w.Key)).Distinct().ToList()) {
                if (root.entry is null && (!home.TryGetValue(root.id, out long at) || loop(at))) continue;
                // all variables that can only hold the value of root: take out, until nothing changes, those with another source
                var S = new HashSet<long>(webs.Where(w => w.Value.All(d => ReferenceEquals(d, root) || source(d) is { } q && q.size == d.size)).Select(w => w.Key));
                for (bool more = true; more;) more = S.RemoveWhere(w => webs[w].Any(d => !ReferenceEquals(d, root) && !S.Contains(find(source(d)!.id)))) > 0;
                if (!S.Contains(find(root.id))) continue;
                foreach (long w in S) if (webs[w].Count > 1) foreach (var d in webs[w]) if (!ReferenceEquals(d, root)) { long v = find(source(d)!.id); if (v != w) { reloads++; Z.Add((d.id, source(d)!.id)); } }
            }
            return Z;

            // the definitions a variable's value comes from, through copies
            IEnumerable<Def> origins(long w) {
                var seen = new HashSet<long> { w }; var todo = new Stack<long>([w]); var R = new List<Def>();
                while (todo.Count > 0) foreach (var d in webs[todo.Pop()]) if (source(d) is { } q) { if (webs.ContainsKey(find(q.id)) && seen.Add(find(q.id))) todo.Push(find(q.id)); } else R.Add(d);
                return R.Count == 1 ? R : [];
            }
        }
        /// <summary>how many values updated() joined with the variable they were made of</summary>
        public long updates;
        static readonly Set<string> COMMUTE = ["add", "imul", "and", "or", "xor", "addss", "addsd", "mulss", "mulsd"];
        /// <summary>`op x, y` of an operation whose operands may change places: which operand's register takes the result.  The sort of the optimizer (OptFuncExpr, "heavier operand first", OptRebuildTuples) puts a computed or
        /// loaded operand in front of a plain variable, and the two-operand form of Lower works in the register of the first one: `z = x + (y &lt;&lt; 3)` ends in the register of the shift.  Only an update of the SAME variable
        /// ends in x: Opeq 1004dde0, opeq_tuple 1004de80 makes `V = V op rest` of an assignment whose target stands among the operands.  So a result in the register of a plain variable, the other operand worked out for this
        /// place alone, is an assignment to that variable.  Option inpl: "0" off</summary>
        IEnumerable<(long, long)> updated(Def UND) {
            updates = 0; if (opts.Get("inpl") == "0") yield break;
            Dict<long, long> uses = new(); var home = new Dictionary<long, long>();
            foreach (long i in order) foreach (var s in B[i].S) { if (s.kind == "def") home[s.dd.id] = i; foreach (var n in s.nodes()) if (n.op == "r" && n.d is not null) foreach (var d in n.d) uses[d.id] = uses.Get(d.id, 0) + 1; }
            var over = new HashSet<long>();
            foreach (long i in order) { var L = B[i].S; for (int z = 0; z + 1 < L.Count; z++) if (L[z].kind == "def" && L[z].dd.loc == "rax" && L[z].e is { op: "r" } h && h.x.IsStr && h.x != "rax" && h.d is not null && L[z + 1].kind == "ret") foreach (var d in h.d) over.Add(d.id); }
            foreach (long i in order) foreach (var s in B[i].S) {
                if (s.kind != "def" || !s.dd.loc.IsStr || s.k < 0 || s.k >= ins.Count || !COMMUTE.Has(ins[(int)s.k].mn!) || opts.Get("inpl") != "all" && ((string)s.dd.loc!).StartsWith("xmm") || s.dd.st is null || !ReferenceEquals(s.dd.st, s)) continue; var q = ins[(int)s.k];
                if (q.ops.Count != 2 || q.ops[0].k != "r" || q.ops[1].k is not ("r" or "m") || s.e is null || s.e.a.Count != 2) continue;
                // x: the read of the register the result goes to
                N? x = null, y = null; foreach (int j in new[] { 0, 1 }) { var n = s.e.a[j]; if (n is { op: "r" } && n.x == s.dd.loc && n.d is { Count: > 0 }) (x, y) = (n, s.e.a[1 - j]); if (x is not null) break; }
                if (x is null || y is null || x.d!.Any(d => ReferenceEquals(d, UND) || d.entry == -1 || d.size != s.dd.size)) continue;
                // the result is what the function returns, handed over by `mov rax, R`: a value of its own would have been worked out in rax (NColCombineLifetimes 101475b0, the copy to the return register), so its variable lives longer
                if (over.Contains(s.dd.id) && opts.Get("inpl") != "1" && (x.d!.Count > 1 || x.d!.Any(d => d.st is null || uses.Get(d.id, 0) > 1))) { updates++; yield return (s.dd.id, x.d!.First().id); continue; }
                // a plain variable: read somewhere else too, more than one value, a parameter, or made in another block
                if (!(x.d!.Count > 1 || x.d!.Any(d => d.st is null || uses.Get(d.id, 0) > 1 || home.TryGetValue(d.id, out long h) && h != i))) continue;
                // the other operand: an operation of this block that nobody else reads.  A load is none: a memory operand without an address tree weighs as much as a variable, and the allocator folds a load into either side
                if (y.op != "r" || y.x == x.x || y.d is not { Count: 1 }) continue; var d1 = y.d.First();
                if (ReferenceEquals(d1, UND) || d1.st is null || uses.Get(d1.id, 0) != 1 || !home.TryGetValue(d1.id, out long h1) || h1 != i || d1.st.e is null || d1.st.e.op is "r" or "c" or "m" or "call") continue;
                // sums that Lower and Mul2Shift make behind Opeq: the sign bit added to a quotient, a product with a constant out of shifts
                if (d1.st.k >= 0 && d1.st.k < ins.Count && ins[(int)d1.st.k] is { } sh && q.mn == "add" && (sh.mn == "shr" && sh.ops.Count == 2 && sh.ops[1].k == "i" && (sh.ops[1].val & 31) == 31 || sh.mn == "shl")) continue;
                // and the sign word: `(x + (x >> 31 & 15)) >> 4` is x / 16, `(x ^ x >> 31) - (x >> 31)` the amount of x
                bool sign(St t) => t.k >= 0 && t.k < ins.Count && ins[(int)t.k] is { } z && (z.mn is "cdq" or "cqo" || z.mn == "sar" && z.ops.Count == 2 && z.ops[1].k == "i" && (z.ops[1].val & 31) == 31);
                if (sign(d1.st) || d1.st.nodes().Any(n => n.op == "r" && n.d is not null && n.d.Any(e => e.st is not null && sign(e.st)))) continue;
                updates++; yield return (x.d!.First().id, s.dd.id);
            }
        }

        /// <summary>how many variables puns() can leave in memory</summary>
        public long punned;
        /// <summary>frame cells that are variables of the source and no spills.  GrgIdentifyCandidates 100de7e0 asks for every operand on its own whether its place can live in a register: a place written by float
        /// instructions and read by general ones (or the other way round) is two candidates, and they meet in memory although registers are free: `union { float f; int i; }`, `*(int*)&amp;f`.  And a float cell read
        /// back in the same block with no call in between is no spill either (16 xmm registers): its address went into a load, `_mm_load_ss(&amp;x)`.  Such a web becomes an object of the frame of its own (offsets from
        /// PUN upwards), written and read by the type of the access.  Option pun: "0" off, "1" mixed classes only</summary>
        void puns() {
            punned = 0;
            string o = (string)opts.Get("pun", "");
            bool fl(long k) => k >= 0 && k < ins.Count && ins[k].mn is { } m && (m.EndsWith("ss", StringComparison.Ordinal) || m.EndsWith("sd", StringComparison.Ordinal) || m.StartsWith("cvttss", StringComparison.Ordinal) || m.StartsWith("cvttsd", StringComparison.Ordinal));
            Dict<long, Lst<(long b, St s, N n)>> R = new();
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "r" && Py.on(n.d) && n.x.IsTup) R.SetDefault(webof[n.d!.First().id], () => []).Add((i, s, n));
            foreach (var (w, L) in W.Items.ToLst()) {
                if (!all(L, d => d.loc.IsTup && d.st is not null && ReferenceEquals(d.st.d.Obj, d) && d.size == L[0].size) || L[0].size is not (4 or 8) || !R.TryGet(w, out var U) || U.Count == 0) continue;
                long n0 = L[0].size;
                long off = (long)L[0].loc[1];
                if (!all(U, u => u.n.T.n == n0 && u.s.k >= 0 && u.s.k < ins.Count && ins[(int)u.s.k].ops.Any(p => p.k == "m" && soff(p, u.s.k) == off))) continue;      // (a stack argument is read by the callee)
                bool fd = any(L, d => fl(d.st!.k)), id = any(L, d => !fl(d.st!.k) && d.st!.e!.op != "c"), fu = any(U, u => u.n.T.c == 5), iu = any(U, u => u.n.T.c != 5);
                bool near = all(U, u => L.Count == 1 && blk.Opt(L[0].st!.k) == blk.Opt(u.s.k) && !range(L[0].st!.k, u.s.k).Any(k => ins[(int)k].mn == "call"));
                // an integer constant read back as a float is no spilled float (a constant is loaded again from the pool, not from the frame): `union { int i; float f; }`, `_mm_load_ss((float*)&i)` (runs/low/claude/uc/ls.cpp a3, a4, a7)
                bool bits = fu && !iu && !fd && all(L, d => d.st!.e!.op == "c") && opts.Get("punc") != "0";
                if (fu && !iu && !bits) foreach (var d in L) if (d.st!.e is { op: "c" } c && !fl(d.st.k)) d.st.e = new N("f", null, new Ty(5, n0), n0 == 4 ? (double)System.BitConverter.Int32BitsToSingle(unchecked((int)(long)(Int)c.x)) : System.BitConverter.Int64BitsToDouble((long)(Int)c.x));      // the constant's bits, no conversion
                bool mix = fd && iu || id && fu || bits;
                bool back = !mix && fd && fu && !id && !iu && near;
                if (!mix && !back) continue;
                punned += 1;
                if (o == "0" || o == "1" && !mix) continue;
                long at = PUN + 16 * w;
                (objs[at], acc[at]) = (n0, [n0]);
                N cell(long c) => new("m", [null, null], new Ty(c, n0), new Mem(0, 0, null, at));
                foreach (var d in L) {
                    var s = d.st!;
                    (s.kind, s.d, s.x) = ("store", Val.Of(cell(fl(s.k) ? 5 : 1)), default);
                }
                foreach (var u in U) u.n.set(cell(u.n.T.c));
                W.Del(w);
            }
        }
        public const long PUN = 1L << 24;

        /// <summary>xmm registers that hold a whole vector: written or read by packed operations, or joined with such a register
        /// by a copy.  A scalar operation that writes one is the _ss intrinsic, a scalar read of one takes its lowest part</summary>
        // rclow.py:2997
        public void vectors() {
            Dict<long, Val> V = new();
            vweb = Val.Of(V);
            var xm = set(W.Items.Where(q => any(q.v, d => str(d.loc).StartsWith("xmm"))).Select(q => q.k));
            if (!Py.on(xm)) return;
            Lst<St> ST = new(order.SelectMany(i => B[i].S));
            long? web(N n) => n.op == "r" && Py.on(n.d) ? webof[n.d!.First().id] : null;
            bool inxm(long? w) => w is long z && xm.Has(z);
            bool inV(long? w) => w is long z && V.Has(z);
            var own = set(xm.SelectMany(w => W[w]).Select(d => new Id(d)));
            Lst<(St, long)> DF = new(ST.Where(s => s.kind == "def" && own.Has(new Id(s.dd))).Select(s => (s, webof[s.dd.id])));
            Lst<N> PK = new(ST.SelectMany(s => s.nodes()).Where(n => n.op == "in" && n.s.StartsWith("_mm_")));
            foreach (long w in xm)
                foreach (var d in W[w])
                    if (d.entry is not null && d.entry != -1 && @params[d.entry.Value].Item2 is (long, long) p && VCL.Contains(p.Item1)) V[w] = p.Item1;
            foreach (var (s, w) in DF)
                if (VCL.Contains(s.e!.T.c) && s.e.op is not ("r" or "call")) V.SetDefault(w, s.e.T.c);
            Lst<(long, long)> same = new(DF.Where(q => q.Item1.e!.op == "r" && q.Item1.e!.T.n == 16 && inxm(web(q.Item1.e!))).Select(q => (web(q.Item1.e!)!.Value, q.Item2)));

            void close() {
                bool ch = true;
                while (ch) {
                    ch = false;
                    foreach (var (a, b) in same + new Lst<(long, long)>(same.Select(q => (q.Item2, q.Item1))))
                        if (V.Has(a) && !V.Has(b)) (V[b], ch) = (V[a], true);
                    foreach (var (s, w) in DF) {
                        var e = s.e!;
                        if (V.Has(w) && e.T == (5, 4) && (e.op == "b" && SSOP.Has(e.i) || e.op == "in" && SSIN.Has(e.s)) &&
                            inxm(web(e.a[0]!)) && !inV(web(e.a[0]!))) (V[web(e.a[0]!)!.Value], ch) = (12, true);
                        if (!V.Has(w) && e.op == "cv" && e.a[0]!.op == "unbits" && inV(web(e.a[0]!.a[0]!))) (V[w], ch) = (12, true);
                    }
                }
            }

            close();
            foreach (var n in PK)                                      // one float in all four places
                if (n.x == "_mm_shuffle_ps" && n.a[2]!.op == "c" && n.a[2]!.x == 0 && web(n.a[0]!) is not null
                    && web(n.a[0]!) == web(n.a[1]!) && !inV(web(n.a[0]!))) {
                    (n.a, n.x) = (n.a.Cut(null, 1), "_mm_set_ps1");
                    n.a[0]!.T = (5, 4);
                    // `movss t,[literal]; shufps t,t,0` is _mm_load_ps1(&x) with a known x; _mm_set_ps1(literal) is folded to one constant of 16 bytes (runs/low/claude/uc/ls.cpp a5, a6, a9; the printer writes the form)
                    if (opts.Get("ld1") != "0" && W[web(n.a[0]!)!.Value] is { Count: 1 } Q && Q[0].st?.e is { op: "f" } q1 && q1.T == (5, 4)) {
                        n.a[0]!.set(q1.copy());
                        // the statement stands where its first instruction does: the load is free from the beginning, the shuffle waits for it (SchSelectInstrs 100e5600 takes the first of the list among equals)
                        if (opts.Get("ld1") != "1") foreach (long i in order) { var S = B[i].S; long at = S.FindIndex(x => ReferenceEquals(x, Q[0].st)), to = S.FindIndex(x => x.kind == "def" && ReferenceEquals(x.e, n)); if (at >= 0 && to > at + 1) { var q2 = S[to]; S.Del(to); S.Insert(at + 1, q2); } }
                    }
                }
            var @fixed = set(xm.Where(w => any(W[w], d => d.entry is not null && d.entry != -1 &&
                @params[d.entry.Value].Item2 is (long, long) p && p.Item1 == 5)));
            foreach (var n in PK)
                foreach (var c in n.a) {
                    long? w = web(c!);
                    if (inxm(w) && !inV(w) && c!.T.n == 16) {
                        if (@fixed.Has(w!.Value)) {
                            var r = c.copy();
                            r.T = (5, 4);
                            c.set(new N("in", [r], (12, 16), "_mm_set_ss"));
                        } else V[w.Value] = c.T.c != 0 ? c.T.c : 12;
                    }
                }
            foreach (var s in ST)
                if (s.kind == "store" && VCL.Contains(s.dn.T.c) && inxm(web(s.e!))) V.SetDefault(web(s.e!)!.Value, s.dn.T.c);
            close();

            N vec(N a) {
                if (inV(web(a))) {
                    a.T = ((long)V[web(a)!.Value], 16);
                    return a;
                }
                if (a.op == "m" && a.T == (5, 4)) return new N("in", [address(new N("ea", a.a, (0, 8), a.x))], (12, 16), "_mm_load_ss");
                return new N("in", [a], (12, 16), a.T.n == 4 ? "_mm_set_ss" : "_mm_set_sd");
            }

            foreach (var (s, w) in DF) {
                var e = s.e!;
                if (!V.Has(w) || e.op == "call" || e.T.n == 16) continue;
                if (e.op == "f" && e.T.n == 0)
                    s.e = new N("in", [], ((long)V[w], 16), (long)V[w] switch { 12 => "_mm_setzero_ps", 13 => "_mm_setzero_pd", 14 => "_mm_setzero_si128", _ => throw new KeyError(repr(V[w])) });
                else if (e.op == "b" && e.T == (5, 4) && SSOP.Has(e.i))
                    s.e = new N("in", e.a.Select(a => vec(a!)), (12, 16), SSOP[e.i]);
                else if (e.op == "in" && SSIN.Has(e.s))
                    s.e = new N("in", e.a.Select(a => vec(a!)), (12, 16), SSIN[e.s]);
                else if (e.op == "bits")
                    s.e = new N("in", [cv((1, e.T.n), e.a[0]!)], (14, 16), e.T.n == 4 ? "_mm_cvtsi32_si128" : "_mm_cvtsi64_si128");
                else if (e.op == "cv" && e.a[0]!.op == "unbits" && inV(web(e.a[0]!.a[0]!))) {      // (a plain int in the register: scalar)
                    var r = e.a[0]!.a[0]!;
                    r.T = (14, 16);
                    s.e = new N("in", [r], (12, 16), "_mm_cvtepi32_ps");
                } else if (e.T.c == 5) s.e = vec(e);
                else throw new rcfn.Unsupported("vector register written by " + e.op);
                s.dd.size = 16;
            }
            foreach (var s in ST)
                foreach (var n in list(s.nodes()))
                    if (n.op == "in" && n.s is "maxss" or "minss" && n.T == (5, 4))
                        (n.a, n.x) = ([new N("in", n.a.Select(a => vec(a!)), (12, 16), SSIN[n.s])], "_mm_cvtss_f32");
            foreach (var s in ST)
                foreach (var n in list(s.nodes())) {
                    long? w = web(n);
                    if (!inV(w) || n.T.n == 16) continue;
                    var r = new N("r", null, ((long)V[w!.Value], 16), n.x);
                    r.d = n.d;
                    string? nm = n.T == (5, 4) ? "_mm_cvtss_f32" : n.T == (5, 8) ? "_mm_cvtsd_f64" : n.T.n switch { 4 => "_mm_cvtsi128_si32", 8 => "_mm_cvtsi128_si64", _ => null };
                    if (nm is null) throw new rcfn.Unsupported("vector register read as " + str(n.T));
                    (n.op, n.a, n.x, n.d) = ("in", [r], nm, null);
                    if (n.T.c != 5) n.T = (1, n.T.n);
                }
        }

        /// <summary>the flags of one register compared with a constant</summary>
        // rclow.py:3105
        public static bool tests(rclow.N e) {
            var a = e.a;
            return e.op == "fl" && (a.Count == 1 || a[1]!.op == "c") &&
                (a[0]!.op == "r" || a[0]!.op == "b" && a[0]!.x == AND && a[0]!.a[0]!.op == "r" && a[0]!.a[1]!.op == "c");
        }

        /// <summary>the flags of two registers compared: one of them would have been read from memory by the compare itself</summary>
        // rclow.py:3112
        public static bool against(rclow.N e) => e.op == "fl" && e.a.Count == 2 && e.a[0]!.op == "r" && e.a[1]!.op == "r";

        /// <summary>swbase: does the definition put the address of the image into its register?  LoSwitch 10155030 does that for every jump through a table, in a register
        /// of its own; its readers went into the `switch`, so it looks made for nobody.  It is no value of the source: a register that holds it on one way to a call is no argument</summary>
        static bool imagebase(rclow.Def d) => d.st?.e is { op: "ga" } e && e.x == 0x140000000;
        /// <summary>the high half of the product that gives the size of `new T[n]`: only its overflow is asked (cmovo), rdx is a leftover of `mul`</summary>
        bool newsize(rclow.Def d) => d.st is { } s && dec.newsize(s.k);
        /// <summary>does the instruction w do nothing but fill register r, and does no instruction read r from there on until it is written again or a call takes it?  (Not `rep stos`, `mul` and others that leave a value behind.)</summary>
        bool filled(long w, string r) {
            var x = ins[w]; bool zero = x.mn == "xor" && x.ops.Count == 2 && x.ops[1].k == "r" && x.ops[0].k == "r" && x.ops[0].reg == x.ops[1].reg;
            if (x.rep || !(zero || x.mn is "mov" or "lea" or "movzx" or "movsx" or "movsxd" or "movabs") || x.ops[0].k != "r" || x.ops[0].reg != r) return false;
            var todo = new Stack<long>([w + 1]); var seen = new HashSet<long>();
            while (todo.Count > 0) for (long k = todo.Pop(); k < ins.Count && seen.Add(k); k++) {
                var y = ins[k]; if (y.mn == "call") break; if (reads(y).Has(r) && !(y.mn == "xor" && y.ops.Count == 2 && y.ops[1].k == "r" && y.ops[0].k == "r" && y.ops[0].reg == y.ops[1].reg)) return false;
                if (written(y).Contains(r)) break; var b = B0[blk[k]]; if (k == b.end - 1) { foreach (long t in b.succ) todo.Push(B0[t].start); break; }
            }
            return true;
        }
        /// <summary>arguments of calls whose prototype is unknown.  The compiler computes nothing in vain and compares memory
        /// directly, so a register made for nobody, or only tested after its load, is there because the call takes it</summary>
        // rclow.py:3116
        public void arity(rclow.Def UND) {
            Lst<N> C_ = []; Set<Id> ex = []; Dict<long, Lst<St>> rd = new();
            if (opts.Get("undef") != "0" && env("RCOBJ_undef") != "0")
                foreach (long i in order)
                    foreach (var s in B[i].S)
                        foreach (var n in s.nodes())
                            if (n.op == "call") defined(n, UND);
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "call" && Py.on(n.call.more)) {
                            C_.Add(n);
                            ex.Update(n.a.Cut(-n.call.more!.Value).Select(x => new Id(x)));
                        }
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "r" && !ex.Has(new Id(n)) && !turns(s, n))
                            foreach (var d in n.d!) rd.SetDefault(d.id, () => []).Add(s);
            (extra, need, first_) = (new(), 0, new());
            foreach (var c in C_) {
                long m = c.call.more!.Value;
                c.call.more = null;
                long @base = c.a.Count - m;
                var X = c.a.Cut(@base);
                long sure = 0, poss = 0;
                long hole = 0;
                // loaded for a callee that may hand it on to a variadic one (rcsig.live_in): an argument, whatever else reads it
                var onward = onwards.Get(c.call.k) ?? new();
                foreach (var (j, n0) in enumerate(X)) {
                    var n = n0!;
                    long i = c.call.ts.Count + j;
                    if (i < 4 && i >= @params.Count && !scanned.Has(c.call.k) && n.d == new Set<Def> { UND } && fresh(c.call.k, rcfn.ARG_G[i])) {
                        hole = i + 1;                                  // a parameter that is only handed on
                        continue;
                    }
                    if (!Py.on(n.d) || any(n.d!, d => ReferenceEquals(d, UND) || d.entry == -1 || d.entry is null && (d.st is null || d.st.e!.op == "call"))) break;
                    if (on("swbase") && any(n.d!, imagebase)) break;
                    if (any(n.d!, newsize)) break;
                    poss = j + 1;
                    foreach (var d in n.d!) {
                        if (d.entry is not null) continue;
                        var q = rd.Get(d.id) ?? []; var e = d.st!.e!;
                        while (e.op == "cv") e = e.a[0]!;
                        if (i < 4 && onward.Contains(rcfn.ARG_G[i]) || (scanned.Has(c.call.k) ? !Py.on(q) && i < 4 && filled(d.st!.k, rcfn.ARG_G[i]) : !Py.on(q) || e.op == "m" && q.Count == 1 && q[0].kind == "def" && tests(q[0].e!))) {
                            sure = j + 1;
                            need = max(need, hole);
                        }
                    }
                    if (any(n.d!, d => d.entry is long z && added.Contains(z) && !Py.on(rd.Get(d.id)))) sure = j + 1;
                    n.T = n.x.IsTup ? (n.T.c, max(n.d!.Select(d => d.size))) : (0, max(n.d!.Select(d => d.size)) > 4 ? 8 : 4);
                }
                long k = c.call.k;
                if (scanned.Has(k)) poss = sure;
                long low = sure;
                if (opts.Get("hand") != "0")
                    foreach (long j in range(poss - 1, sure - 1, -1)) {      // NColor would have taken another register
                        long i = c.call.ts.Count + j;
                        if (i < 4 && (passes(rcfn.ARG_G[i], k) || sits(rcfn.ARG_G[i], k))) {
                            sure = j + 1;
                            passon += 1;
                            break;
                        }
                    }
                var given = opts.Get($"a{k}", sure);
                long take = min(poss, given.IsStr ? int64((string)given) : (long)given);
                if (poss != 0) {
                    extra[k] = (low, poss);
                    first_[k] = sure;
                }
                c.a = c.a.Cut(null, @base) + X.Cut(null, take);
                c.call.ts = c.call.ts + new Lst<Ty>(X.Cut(null, take).Select(x => x!.T));
            }
        }

        /// <summary>does the read n only turn the loop of a strlen or wcslen (CgiStringLengthMain 10150660: inc, compare, jump)?
        /// CgiStringLength 101508d0 writes no loop for a result nobody takes, so such a read does not count as one</summary>
        // rclow.py:3182
        public bool turns(rclow.St s, rclow.N n) {
            if (loops1 is null) {
                var I = ins; loops1 = new();
                foreach (long j in range(I.Count - 2)) {
                    var (x, y, z) = (I[j], I[j + 1], I[j + 2]);
                    if (x.mn == "inc" && x.ops[0].k == "r" && y.mn == "cmp" && y.ops[0].k == "m" && Py.on(y.ops[0].@base) &&
                        y.ops[0].index == x.ops[0].reg && y.ops[1].k == "i" && y.ops[1].val == 0 &&
                        z.mn == "jne" && z.ops[0].k == "i" && z.ops[0].val == x.addr)
                        foreach (long q in new[] { j, j + 1, j + 2 }) loops1[q] = j;
                }
            }
            long? k = loops1.Opt(s.k);
            return k is not null && any(n.d!, d => d.st is not null && d.st.k == k);
        }

        /// <summary>the last arguments of a known prototype that lie in registers another call has destroyed on one way to this call: the
        /// prototype has too many (in a loop the call itself destroys them)</summary>
        // rclow.py:3196
        public void defined(rclow.N c, rclow.Def UND) {
            var ts = c.call.ts;
            long @base = c.a.Count - ts.Count - (c.call.more ?? 0);
            if (!Py.on(ts) || ts.Count > 4 || c.call.var is not null || c.call.k < 0) return;
            long n = ts.Count;
            while (n != 0 && c.a[@base + n - 1]!.op == "r" && c.a[@base + n - 1]!.d!.Has(UND) &&
                (c.a[@base + n - 1]!.d!.Count > 1 || !fresh(c.call.k, rcfn.ARG_G[n - 1]))) n -= 1;
            if (n < ts.Count) {
                c.a = !Py.on(c.call.more) ? c.a.Cut(null, @base + n) + c.a.Cut(@base + ts.Count) : c.a.Cut(null, @base + n);
                (c.call.ts, c.call.more) = (ts.Cut(null, n), 0);
            }
        }

        /// <summary>is the register r still what the caller left in it at the instruction k?</summary>
        // rclow.py:3211
        public bool fresh(long k, string r) {
            if (!blk.TryGet(k, out var bk)) return false;                 // padding between two blocks belongs to none
            var b = B0[bk];
            return !had[b.idx].Has(r) && !any(range(b.start, k), j => written(ins[j]).Contains(r));
        }

        /// <summary>registers the allocator went past although nothing seems to live in them: parameters that are handed on
        /// (NColor takes rax rcx rdx r8 r9 r10 r11 in this order)</summary>
        // rclow.py:3216
        public Set<long> handed() {
            Set<long> @out = [];
            foreach (long k in loose)
                foreach (long i in range(@params.Count, 4)) {
                    string r = rcfn.ARG_G[i];
                    if (!fresh(k, r)) break;
                    var past = rcfn.VOLATILE.Cut(rcfn.VOLATILE.Index(r) + 1, 7);
                    if (any(range(B0[blk[k]].start, k), j => any(written(ins[j]), q => past.Contains(q)))) @out.Add(i + 1);
                }
            return @out;
        }

        /// <summary>no return value when all that stands in rax at the returns was made for other readers</summary>
        // rclow.py:3230
        public void leftover(rclow.Def UND) {
            var how = opts.Get("ret", "");
            Lst<St> R = new(order.SelectMany(i => B[i].S).Where(s => s.kind == "ret" && s.e is not null));
            maybe = sure = fltret = false;
            if (Py.on(R) && R[0].e!.op == "pair") {
                floats(R, UND);
                R = new(R.Where(s => s.e is not null));
            }
            if (how == "void") {
                foreach (var s in R) s.e = null;
                return;
            }
            if (!Py.on(R) || how == "value" || dec.own_ret != new Tup("?")) return;
            Dict<long, Set<bool>> use = new(); Set<bool> yes = [true];
            // GdfRemoveDeadStores 1009ea20 (and LoptEliminateInductionVariables 1015edb0 for steps): a value that only goes round in its own steps is removed, so a step whose value
            // reaches nothing with an effect is no reader (option acc): `n++` in a loop with n in rax at the return was counted for the caller
            HashSet<long>? real = null;
            if (opts.Get("acc") != "0") {
                real = [];
                var from = new Dict<long, Lst<Def>>(); var todo = new Lst<Def>();
                foreach (long i in order)
                    foreach (var s in B[i].S) {
                        var reads = new Lst<Def>(s.nodes().Where(n => n.op == "r" && !turns(s, n)).SelectMany(n => n.d!));
                        if (s.kind == "def" && !effect(s.e!)) from.SetDefault(s.dd.id, () => []).Extend(reads);
                        else if (s.kind != "ret") todo.Extend(reads);
                    }
                while (todo.Count > 0) if (todo.Pop() is var d && real.Add(d.id) && from.TryGet(d.id, out var more)) todo.Extend(more);
            }
            foreach (long i in order)
                foreach (var s in B[i].S)
                    if (real is null || s.kind != "def" || effect(s.e!) || real.Contains(s.dd.id) || s.altd is not null)
                    foreach (var n in s.nodes())
                        if (n.op == "r" && !turns(s, n))
                            foreach (var d in n.d!) use.SetDefault(d.id, () => []).Add(s.kind == "ret");

            Dict<long, Set<long>> made = new();
            foreach (long i in order)
                foreach (var s in B[i].S)
                    if (s.kind == "def" && use.Has(s.dd.id)) made.SetDefault(s.k, () => []).Add(s.dd.id);

            // 2: made for the returns alone; 1: a value nobody else reads that its instruction leaves in rax anyway
            long own(N n) {
                long q = 0;
                Lst<Def> mine = new(n.d!.Where(d => !ReferenceEquals(d, UND) && d.entry != -1 && (d.entry is not null || use[d.id] == yes)));
                foreach (var d in mine) {
                    var st = d.st;
                    if (st is not null && st.altd is not null && !ReferenceEquals(st.altd, d) && use.Has(st.altd.id)) continue;      // the call's result is the float somebody reads
                    // LgoDeadCode 1007bb90 (the last step of LateGlobalOptimize 1007bac0) takes every instruction away whose register
                    // nobody reads (LgoCanDeleteTup 1007c0f0: use count 0, no side effect, not rsp / the frame register), so a copy into rax without a reader is
                    // read by the exit, and LmdInsertExitLiveOut 10079cd0 (17-23) gives the exit such a reader only when LoReturn 1018d940 (49) has lowered a
                    // `return expr`.  Behind LgoDeadCode only flow passes and MscClean 1013fa90 run: the copies that one can have made are no proof
                    bool copied = st is not null && !effect(st.e!) && (made.Get(st.k)?.Count ?? 0) <= 1 && st.e!.op == "r" && mine.Count < n.d!.Count;
                    if (copied) copied = opts.Get("rcopy") == "0" || leftcopy(st!.k);
                    q = max(q, st is not null && (effect(st.e!) || (made.Get(st.k)?.Count ?? 0) > 1 || copied) ? 1 : 2);
                }
                return q;
            }
            long q = max(R.Select(s => own(s.e!)).ToLst());
            if (q != 0 && opts.Get("vret") != "0") {
                // 3,529 functions with a debug record: a call's or exchange's result beside a way on which rax holds a value made
                // for others, or nothing, belongs to a function without a value (820 of 855); so does any with an undefined way
                // an import whose name says `void` (operator delete) leaves nothing in rax either (option nvoid)
                bool blank = any(R, s => any(s.e!.d!, d => ReferenceEquals(d, UND) || d.entry == -1 || d.st?.e is { op: "call" } c && c.call.t is long t && opts.Get("nvoid") != "0" && rcsig.novalue(t)));
                if (blank || q == 1 && !all(R, s => all(s.e!.d!, d => use[d.id] == yes))) q = 0;
            }
            if (q == 1 && opts.Get("vcall") != "0" && any(R, s => any(s.e!.d!.Where(d => !ReferenceEquals(d, UND) && d.entry is null),
                d => d.st is not null && d.st.e!.op == "in" && use[d.id] == yes)))
                q = 0;                                                 // the old value that `lock cmpxchg` leaves in rax: 36 of 37
            if (q == 1 && opts.Get("dvoid") != "0" && cleaners() is { Count: > 0 } D && any(R, s => s.e!.d!.Any(d => d.st?.e is { op: "call" } c && c.call.t is long t && D.Has(t)))) q = 0;
            if (fltret && opts.Get("fret") != "0") q = 2;              // floats() has seen a value made in xmm0 for the returns alone
            if (q < 2 && any(new Lst<N>(R.Select(s => s.e!)), n => stepped(n) || unfolded(n))) q = 2;
            sure = q == 2;                                             // optimized code computes nothing in vain
            if (q < 2 && opts.Get("exv") != "0" && any(R, s => bare(s)))
                (q, sure) = (2, true);                                 // a bare epilogue right behind a `ret`: a constant stood there
            if (q == 1 && opts.Get("rknown") != "0" && any(order, i => any(B[i].S, s => s.kind == "ret" && s.e is not null && tested(i, s.e))))
                q = 0;                                                 // `return v` where a test settled v would set the constant again
            else if (q == 0 && opts.Get("keep") != "0" && skipsrax(R)) (keeps, q) = (1, 1);
            pastrax = 0;
            if (beyond()) {
                pastrax = 1;
                if (q == 0 && opts.Get("rpast") != "0" && !any(R, s => s.e!.op == "r" && s.e.d!.Has(UND))) (q, sure) = (2, true);
            }
            if (q == 0) {
                maybe = true;
                foreach (var s in R) s.e = null;
            }
        }

        /// <summary>the functions this function's clean-up pieces call: destructors and operator delete (RgnMdMakeStateUnwindMap 101170e0 writes one piece per state), whose type is void.  What such a
        /// call leaves in rax is no result (option dvoid)</summary>
        Set<long> cleaners() {
            Set<long> @out = [];
            if (fn.eh is null || rceh.info(int64(addr, 16)) is not { } x) return @out;
            foreach (var (_, act) in x.states) if (act != 0 && rceh.funclet(act) is { Item1: "obj" or "ptr" or "member" } f && ((string)f.Item3).StartsWith("0x")) @out.Add(int64((string)f.Item3, 16));
            // the destructor may be expanded in the main path: the last thing it does then is the call it ends with (its jump to another function, LoFinalTryCallRetToJmp 1016cba0)
            for (Lst<long> todo = [.. @out]; todo.Count > 0;) {
                long f = todo.Pop(); if (rclow.iat(f)) continue;
                var rf = rcpe.image().runtime_function(f); long n = rf is not null && rcpe.image().@base + rf.Value.Item1 == f ? rf.Value.Item2 - rf.Value.Item1 : 64;
                foreach (var g in rccmp.game(f, n)) {
                    if (g.mn == "jmp" && re.fullmatch(@"0x[0-9a-f]+", g.ops) is not null && int64(g.ops, 16) is long t && (t < f || t >= f + n)) { if (!@out.Has(t)) { @out.Add(t); if (g.addr == f) todo.Add(t); } }
                    if (rf is null && g.mn is "ret" or "jmp" && rf is null) break;
                }
            }
            return @out;
        }

        /// <summary>NColor hands out rax first.  A short-lived value that lies in another scratch register although nothing reads rax any
        /// more on the way to the exits shows that rax was still taken: the function returns what lies there</summary>
        // rclow.py:3300
        public bool beyond() {
            var (F, I) = (fn.blocks, ins);
            var far = F.ToDict(b => b.idx, b => 9L);                   // instructions since the last touch of rax, lowest over the ways in
            foreach (long _ in range(F.Count + 2)) {
                bool ch = false;
                foreach (var b in F) {
                    long n = b.start != 0 ? minOr(b.pred.Select(p => far[p]), 9) : 9;
                    foreach (long k in range(b.start, b.end)) {
                        var x = I[k];
                        n = x.mn == "call" || reads(x).Contains("rax") || written(x).Contains("rax") ? 0 : min(n + 1, 9);
                    }
                    if (n < far[b.idx]) (far[b.idx], ch) = (n, true);
                }
                if (!ch) break;
            }
            var clean = F.ToDict(b => b.idx, b => true);               // from the start of the block on nobody touches rax

            bool quiet(rcfn.Ins x) => x.mn == "ret" || x.mn != "call" && !reads(x).Contains("rax") && !written(x).Contains("rax");
            foreach (long _ in range(F.Count + 2)) {
                bool ch = false;
                foreach (var b in reversed(F)) {
                    bool c = b.term != "tail" && all(range(b.start, b.end), k => quiet(I[k])) && all(b.succ, q => clean[q]);
                    if (c != clean[b.idx]) (clean[b.idx], ch) = (c, true);
                }
                if (!ch) break;
            }
            Lst<string> @fixed = ["shl", "shr", "sar", "rol", "ror", "mul", "imul", "div", "idiv", "cmpxchg", "cqo", "cdq"];
            foreach (var b in F) {
                if (any(range(b.start, b.end), k => @fixed.Contains(I[k].mn) || I[k].rep)) continue;
                long n = b.start != 0 ? minOr(b.pred.Select(p => far[p]), 0) : 0;
                foreach (long k in range(b.start, b.end)) {
                    var x = I[k];
                    n = x.mn == "call" || reads(x).Contains("rax") || written(x).Contains("rax") ? 0 : n + 1;
                    if (n < 1 || x.mn is not ("mov" or "lea" or "movzx" or "movsx" or "movsxd") || x.ops[0].k != "r") continue;
                    string r = x.ops[0].reg!;
                    if (r == "r11" && x.mn == "lea" && x.ops[1].@base == "rsp" && opts.Get("epi11") != "0") continue;     // MdmGenEpilog 100af9f0 restores registers through r11 (MdmWillSaveEpilogBytes 101a0b20)
                    if (r is "rcx" or "rdx" or "r8" or "r9" or "r10" or "r11" && !reads(x).Contains(r) &&
                        b.term != "tail" && all(range(k, b.end), j => quiet(I[j])) && all(b.succ, q => clean[q])) return true;
                }
            }
            return false;
        }

        /// <summary>`mov rax,[M]; lea rcx,[rax+C]; mov [M],rcx; ret`: with no other reader of the old value the sum is `add [M],C`,
        /// and if not, it is made in rax itself; the lea into another register keeps the old value for `return p++`</summary>
        // rclow.py:3344
        public bool stepped(rclow.N n) {
            if (n.op != "r" || n.d!.Count != 1 || opts.Get("inc") == "0") return false;
            var d = n.d.First();
            if (d.st is null || d.st.kind != "def" || d.st.e!.op != "m") return false;
            string M = repr(d.st.e);
            foreach (long i in order)
                foreach (var s in B[i].S)
                    if (s.kind == "def" && !ReferenceEquals(s, d.st) && ins[s.k].mn == "lea" &&
                        any(s.e!.walk(), x => x.op == "r" && x.d!.Has(d)))
                        foreach (var t in B[i].S)
                            if (t.kind == "store" && repr(t.dn) == M && t.e!.op == "r" && t.e.d!.Has(s.dd)) return true;
            return false;
        }

        /// <summary>is the value e that block i returns settled by a test `v == constant` on the only way to the block?  GoptConstantFold /
        /// GoptFindCopyValue put the constant in its place</summary>
        // rclow.py:3362
        public bool tested(long i, rclow.N e) {
            if (e.op != "r") return false;
            var ids = set(e.d!.Select(d => d.id)); Set<long> seen = [];
            while (!seen.Has(i)) {
                seen.Add(i);
                Lst<long> P = new(order.Where(p => goes(p).Contains(i)));
                if (P.Count != 1) return false;
                var b = B[P[0]];
                var s = Py.on(b.S) ? b.S[-1] : null;
                if (s is not null && s.kind == "br" && s.e!.op == "cc" && s.e.s is "e" or "ne" && s.x != b.next &&
                    (s.e.x == "e" ? s.x : b.next) == i && s.e.a[0]!.d!.Count == 1) {
                    var f = s.e.a[0]!.d!.First().st?.e;
                    if (f is not null && f.op == "fl" && f.a[0]!.op == "r" && set(f.a[0]!.d!.Select(d => d.id)) == ids &&
                        (f.a.Count == 1 || f.a[1]!.op == "c")) return true;
                }
                i = P[0];
            }
            return false;
        }

        /// <summary>optimized code computes nothing in vain: a value that is made in xmm0 for the returns alone is the result</summary>
        // rclow.py:3385
        public void floats(Lst<rclow.St> R, rclow.Def UND) {
            Dict<long, Set<bool>> use = new(); Set<bool> yes = [true];
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var q in s.nodes())
                        if (q.op == "r" && !turns(s, q))
                            foreach (var d in q.d!) use.SetDefault(d.id, () => []).Add(s.kind == "ret");

            Lst<Def> made(N n) => new(n.d!.Where(d => !ReferenceEquals(d, UND) && d.entry is null && d.st is not null && d.st.e!.op != "call" &&
                use[d.id] == yes));
            Lst<Def> X = new(R.SelectMany(s => made(s.e!.a[1]!)));
            bool fl = Py.on(X) && !any(R, s => Py.on(made(s.e!.a[0]!))) && (opts.Get("ret", "") == "" || opts.Get("ret", "") == "float") ||
                opts.Get("ret") == "float";
            long n = fl ? maxOr(X.Where(d => d.st!.e!.T.c == 5).Select(d => d.st!.e!.T.n), 0) : 0;                 // 0: only copied or cleared here (movaps, xorps), widths() takes the width of the web
            bool copy = fl && n == 0;
            if (!Py.on(X) && n == 0 && opts.Get("ret", "") == "" && opts.Get("fcall") != "0" &&
                !any(R, s => Py.on(made(s.e!.a[0]!)))) {                 // rax set here for the exits alone: the result is there
                n = passed_on(R, UND);
                fl = n != 0;
            }
            foreach (var s in R) {
                var known = s.e!.x;
                s.e = fl ? s.e.a[1] : Py.on(known) || opts.Get("ret") == "value" ? s.e.a[0] : null;
                if (fl) s.e!.T = (5, n);
            }
            fltret = (Py.on(X) || n > 0) && fl;
            if (fl) ret = (5, copy ? 4 : n);
        }

        /// <summary>every exit hands on the result of a call: where the called functions make it in xmm0 by their own code, it is a
        /// float here too (the exit itself is the same `jmp` or `call` for every type).  Returns its size, 0 = no float</summary>
        // rclow.py:3417
        public long passed_on(Lst<rclow.St> R, rclow.Def UND) {
            Set<long> T = [];
            foreach (var s in R) {
                var e = s.e!.a[1]!;
                Lst<Def> D = e.op == "r" ? new(e.d ?? []) : [];
                if (!Py.on(D) || any(D, d => ReferenceEquals(d, UND) || d.entry is not null || d.st is null || d.st.e!.op != "call" || d.st.e.call.t is null)) return 0;
                T.Update(D.Select(d => d.st!.e!.call.t!.Value));
            }
            Set<long> n = [];
            foreach (long t in sorted(T)) {
                if (!RESULT.Has(t)) {
                    RESULT[t] = 0;                                     // (a function that calls itself)
                    try {
                        if (rctruth.size_of("0x" + Py.x(t)) is long z && 0 < z && z <= 2000) {
                            var r = new Lift("0x" + Py.x(t), new Obj()).ret;
                            RESULT[t] = r is (5, long w) ? w : 0;
                        }
                    } catch (Exception) { }
                }
                n.Add(RESULT[t]);
            }
            return n.Count == 1 ? n.Pop() : 0;
        }

        /// <summary>a load nobody reads is there because the field is volatile, and so are the other reads of that field</summary>
        // rclow.py:3441
        public void unread() {
            scan();
            (vols, vtest, msks, armed, masked) = ([], 0, 0, 0, []);
            volup();
            framevol();
            static ((long, long, Val, long?), long) key(N m) => ((m.mem.s, m.mem.d, m.mem.va, m.mem.so), m.T.n);
            Lst<(St, N)> L = [];
            foreach (long i in order) {
                var S = B[i].S;
                foreach (var (p, s) in enumerate(S)) {
                    if (s.kind != "def" || s.e is null) continue;
                    var m = s.e;
                    var U = use.Get(s.dw) ?? [];
                    if (m.op == "b" && m.x == AND && U.Count == 1 && dfn[s.dw].Count == 1 && !pweb.Contains(s.dw) && ins[s.k].mn == "and" && ins[s.k].ops[0].k == "r" &&
                        U[0].Item3 is { kind: "def" } fl && fl.k == s.k && fl.e!.op == "fl" && fl.e.x == "res" && opts.Get("msk") != "0") {
                        // `and r,C; jcc` with r never read: PpSsaTest 1007ff90 drops a `test r,r` behind the operation that made r and leaves the operation as it is.
                        // A mask with one reader goes into its compare (GoptSingleUseCopyProp 1010c770) and is made `test`: this one had a second reader or
                        // a second definition at that moment, a variable of its own
                        twob.Add(s.dw);
                        masked.Add(s.dw);
                        msks += 1;
                        continue;
                    }
                    if (m.op == "b" && (m.x == AND || m.x == SHR) && m.T.n == 4 && U.Count == 1 && dfn[s.dw].Count == 1 &&
                        !pweb.Contains(s.dw) && U[0].Item1 == i && U[0].Item3.kind == "def" && on("twob")) {
                        var g = U[0].Item3.e!;
                        if (g.op == "fl" && g.x == "cmp" && g.T.n == 4 && ReferenceEquals(g.a[0], U[0].Item4) && g.a[1]!.op == "c" &&
                            0 <= (Int)g.a[1]!.x && (Int)g.a[1]!.x < 128 && bitsof(m) < 8) twob.Add(s.dw);                          // (the same for a mask: the compare would have been narrowed)
                        continue;
                    }
                    while (m.op == "cv") m = m.a[0]!;
                    if (m.op != "m") continue;
                    L.Add((s, m));
                    if (U.Count == 1 && dfn[s.dw].Count == 1 && U[0].Item1 == i && U[0].Item3.kind == "def" &&
                        (tests(U[0].Item3.e!) || against(U[0].Item3.e!) && opts.Get("vt") != "1") &&
                        (use.Get(U[0].Item3.dw)?.Count ?? 0) == 1 && m.T.c != 5 && opts.Get("vt") != "0") {
                        long? q0 = next(range(p + 1, S.Count).Where(j => ReferenceEquals(S[j], U[0].Item3)).Select(j => (long?)j), null);
                        if (q0 is not null && !any(S.Cut(p + 1, q0), x => x.kind != "def" || effect(x.e!))) {
                            var g = U[0].Item3.e!;
                            if (s.e.op == "cv" && s.e.T.n == g.T.n && g.T.n == 4 && m.T.n < 4 && on("twob") && (g.a.Count == 1 || g.a[1]!.op == "c")) {
                                // compared in 4 bytes: SzoResizeCmp 10142bc0 would have made it narrow, and a volatile read as well.
                                // The value had a second reader when SizeOpt ran, which went later: a variable of 4 bytes
                                twob.Add(s.dw);
                                continue;
                            }
                            vtest += 1;                                // it would have been compared in memory
                            vols.Add(key(m));
                        }
                        continue;
                    }
                    if (Py.on(U) || Py.on(fn.sw_ins)) continue;
                    if (opts.Get("fabs") != "0" && m.a[0] is null && m.a[1] is null && Py.on(m.mem.va) && dec.sem.in_rdata(m.mem.va!.Value) &&
                        ins[s.k].mn.Cut(null, 4) is "movs" or "mova" && (ins[s.k].ops[0].reg ?? "None").Contains("xmm"))
                        continue;                                      // the mask of fabs / a negation, loaded in front of a loop: its readers are written
                    string? r = ins[s.k].ops[0].k == "r" ? ins[s.k].ops[0].reg : null;
                    var q = next(S.Cut(p + 1).Where(q => q.e is not null && effect(q.e)), null);
                    if (r is not null && (rcfn.ARG_G.Contains(r) || rcfn.ARG_X.Contains(r)) && q is not null && q.e!.op == "call") {
                        notes.Add($"load into {r} before a call nobody reads");
                        continue;
                    }
                    vols.Add(key(m));
                }
            }
            foreach (var (s, m) in L)
                if (vols.Has(key(m)) && m.a[0] is not null && m.a[1] is null || vols.Has(key(m)) && m.a[0] is null) {
                    var o = ins[s.k].ops; string? k = null;
                    if (opts.Get("volk") != "0" && !Py.on(use.Get(s.dw)) && ReferenceEquals(m, s.e) && o.Count == 2 && o[0].k == "r" &&
                        o[0].reg == "rax" && o[1].k == "m" && o[1].@base == "rax" && !Py.on(o[1].index))
                        k = "k";                                       // a class object: its value was numbered before its address
                    m.set(new N("vol", [m.copy()], m.T, k));
                }
        }

        /// <summary>a store into the frame nobody reads: a volatile local (seen in home slots of parameters; elsewhere it may
        /// be an argument of a call whose prototype is incomplete)</summary>
        // rclow.py:3501
        static readonly bool KEEPS = (System.Environment.GetEnvironmentVariable("RCLOW_keeps") ?? "1") != "0";
        public void framevol() {
            Set<Val> A = opts.Get("fvol") != "0" ? new(order.SelectMany(i => B[i].S).SelectMany(s => s.nodes()).Where(n => n.op == "sa").Select(n => n.x)) : [];
            foreach (long i in order)
                foreach (var s in B[i].S) {
                    if (s.kind != "def" || Py.on(use.Get(s.dw)) || effect(s.e!)) continue;
                    Val loc = next((W.Get(s.dw) ?? []).Where(d => ReferenceEquals(d.st, s)).Select(d => d.loc), default);
                    if (Py.on(A) && loc.IsTup && loc[1].IsInt && any(A, a => (long)a - 8 < (long)loc[1] && (long)loc[1] < (long)a + 8))
                        continue;                                      // its address lives on in a register: an object (__init__ starts again)
                    if (!loc.IsTup || loc[0] != "s" || !loc[1].IsInt) continue;
                    // GdfRemoveDeadStores 1009ea20 takes a dead store to a local away unless its address was taken: one that is still there and is not read
                    // belongs to the object in front of it whose address is used (KEEPS: switch for this part)
                    long n = fdiv(ins[s.k].ops[0].w, 8), at = (long)loc[1]; bool again = KEEPS && wonly.Has(at) && objs.Get(at) == n;
                    // a local written in a `__try` body keeps every store (ProcessEhAliasing 1018acd0, 05.4.6: treated as address-taken): a local of its own (RC_SEH=0: off)
                    if (seh.Contains(at) && !again && (inobj(at) is null || inobj(at) == at && objs.Get(at) == n)) { if (inobj(at) is null) (objs[at], acc[at]) = (n, [n]); }
                    else if (!again && KEEPS && at < 8 && inobj(at) is null) {
                        if (next(sorted(objs.Keys, e => -e).Where(e => e < at), long.MinValue) is not (> long.MinValue and var e0) || fn.eh is not null || at != -fdiv(-(e0 + objs[e0]), n) * n || any(acc, a => a != at && e0 + objs[e0] <= a && a < at + n)) continue;
                        objs[e0] = at + n - e0;
                    }
                    else if (!again) {
                        if (at < 8 || homed.Has(at) || inobj(at) is not null) continue;
                        (objs[at], acc[at]) = (n, [n]);
                    }
                    (s.kind, s.d) = ("store", Val.Of(new N("m", [null, null], (0, n), new Mem(0, 0, null, at))));
                    if (s.e!.T.n != n) s.e = cv((s.e.T.c, n), s.e);
                    if (inobj(at) == at && !seh.Contains(at)) wonly.Add(at);          // a `__try` local is not volatile: its stores stay because the compiler treats it as address-taken
                }
            scan();
        }

        /// <summary>{web: bytes of it that its readers use}.  A conditional move has no 1-byte form: a 1-byte variable is widened for
        /// it (movzx r, r) and the result is 4 bytes, of which only the low one is read again</summary>
        // rclow.py:3523
        public Dict<long, long> demand() {
            Dict<long, long> dem = new();
            foreach (long w in W) dem[w] = 0;
            bool ch = true;

            void walk(N? n, long D) {
                if (n is null) return;
                long m;
                if (n.op == "r") {
                    if (Py.on(n.d)) {
                        long w = webof[n.d!.First().id];
                        if (W[w].Count > 1 && on("cshare") && constheld(n) is not null) return;                                 // a register that holds the constant already (GrgRewriteImmedAsReg 10188c00)
                        m = min(n.T.n != 0 ? Py.abs(n.T.n) : 8, D);
                        if (m > dem[w]) (dem[w], ch) = (m, true);
                    }
                    return;
                }
                m = min(D, n.T.n != 0 ? n.T.n : 8);
                if (n.op == "cv" && n.T.c != 5 && n.a[0]!.T.c != 5 || n.op == "u" && n.T.c != 5 ||
                    n.op == "b" && n.T.c != 5 && (n.x == ADD || n.x == SUB || n.x == AND || n.x == OR || n.x == XOR || n.x == MUL)) {
                    foreach (var c in n.a) walk(c, m);
                } else if (n.op == "b" && n.x == SHL && n.T.c != 5) {
                    walk(n.a[0], m);
                    walk(n.a[1], 8);
                } else if (n.op == "sel") {
                    walk(n.a[0], 16);
                    walk(n.a[1], m);
                    walk(n.a[2], m);
                } else
                    foreach (var c in n.a) walk(c, 16);
            }
            foreach (long _ in range(12)) {
                if (!ch) break;
                ch = false;
                foreach (long i in order)
                    foreach (var s in B[i].S) {
                        bool one = s.kind == "def" && !s.d.IsNone && s.alt.IsNone;
                        foreach (var t in s.trees()) walk(t, one && ReferenceEquals(t, s.e) ? min(s.dd.size, dem[webof[s.dd.id]]) : 16);
                    }
            }
            return dem;
        }

        /// <summary>movzx r32, r8 is how a 1-byte (2-byte) variable is copied: nothing reads more than its n bytes, no conversion
        /// (a constant would be made in the byte register: xor al, al)</summary>
        // rclow.py:3568
        public static bool copies1(rclow.Def d, long n) {
            if (d.st is null || !ReferenceEquals(d.st.d.Obj, d)) return false;
            var e = d.st.e!;
            return e.op == "cv" && e.T.c == 2 && e.a[0]!.T.c is 0 or 1 or 2 && 0 < e.a[0]!.T.n && e.a[0]!.T.n <= n;
        }

        /// <summary>a variable of 4 bytes and its sign extension in one register: `movsxd r10, eax` defines both (the conversion's result
        /// holds the variable in its low half, so the copy of the variable is dropped), other definitions write r10d alone.  Every 8-byte
        /// read must see only extensions; an 8-byte variable would have been written in full by all definitions</summary>
        // rclow.py:3577
        public static bool mixed(Lst<rclow.Def> L, Lst<rclow.N> U) {
            Lst<Def> big = new(L.Where(d => d.size == 8));
            if (!Py.on(big) || any(L, d => d.st is null || !ReferenceEquals(d.st.d.Obj, d))) return false;
            foreach (var d in big) {
                var e = d.st!.e!;
                if (e.op != "cv" || e.T.n != 8 || e.T.c != 1 || e.a[0]!.T.n != 4 || e.a[0]!.T.c == 5) return false;
            }
            var I = set(big.Select(d => new Id(d)));
            return all(U, n => n.T.n is 4 or 8 or -4 or 1 or 2 && (n.T.n != 8 || Py.on(n.d) && all(n.d!, d => I.Has(new Id(d)))));
        }

        /// <summary>`movsxd A, X; ..; mov B, A` where every other reader of A takes no more than X has: PpSsaSignZeroExtendProp 100816e0 widens the only definition D of A to the
        /// width of an extension E: A -> B that reads it (lines 83-109: D becomes the extension of its own source) and E becomes a plain wide move (110-123).  So A is
        /// as wide as X and the extension belongs to B.  No proof: a wide A read through casts by its compares and stores gives the same code (`s8 a = *p; s8 b = a; if ((s4)a == -1)`), so the
        /// other reading is an axis (sext).  One sign excludes the narrow A: a read of k bytes that is still a register copy of its own; NColSubsumption joins a narrow A with the register it
        /// is copied to, a wide one not.  Returns the width of X, 0 = no such web</summary>
        /// <summary>`movsxd A, X` (4 -> 8 bytes, the only definition) with a reader of at most 4 bytes and a reader of 8 that uses the value inside an expression (an address): the same routine,
        /// PpSsaSignZeroExtendProp 100816e0.  A 4-byte variable gets the extension of its reader (the definition becomes the extension, the reader's own one a plain wide copy that is joined),
        /// an 8-byte variable has it from the start.  The bytes differ only in the registers, because the 4-byte variable and its extension are two candidates.  The 4-byte variable is the
        /// first reading (`int n = *p; *(int *)(q + n) = n - 16`), the 8-byte one the axis sx4=0.  Not when X is another variable: `A = x` is a copy, its readers take x's own register (GoptLocalCopyPropagation),
        /// so reads of A's low half mean an 8-byte A; a parameter is no such copy, its entry move from the argument register is the definition that becomes the extension.  Not when a compare of 8 bytes with a constant reads A: that is the test of the unrolled loop for its smallest count, no variable has that reader</summary>
        /// <param name="cmp">the readers that stand directly in a compare with a constant</param>
        public static long narrowed(Lst<rclow.Def> L, Lst<rclow.N> U, Set<Id> whole, Set<Id> cmp) {
            if (L.Count != 1 || L[0].st is null || !ReferenceEquals(L[0].st!.d.Obj, L[0]) || L[0].size != 8) return 0;
            var e = L[0].st!.e!;
            if (e.op != "cv" || e.T.c != 1 || e.T.n != 8 || e.a[0]!.T.n != 4 || e.a[0]!.T.c == 5 || e.a[0]!.op == "c") return 0;
            if (e.a[0]!.op == "r" && !(Py.on(e.a[0]!.d) && all(e.a[0]!.d!, d => d.entry is not null))) return 0;
            if (any(U, n => n.T.n == 8 && cmp.Has(new Id(n)))) return 0;
            if (!any(U, n => n.T.n != 0 && Py.abs(n.T.n) <= 4) || !any(U, n => n.T.n == 8) || any(U, n => n.T.n == 0 || n.T.n == -8)) return 0;
            if (any(U, n => n.T.n != 0 && Py.abs(n.T.n) <= 4 && whole.Has(new Id(n)))) return 0;
            return all(U, n => all(n.d ?? [], d => ReferenceEquals(d, L[0]))) ? 4 : 0;
        }

        public static long widened(Lst<rclow.Def> L, Lst<rclow.N> U, Set<Id> whole) {
            if (L.Count != 1 || L[0].st is null || !ReferenceEquals(L[0].st!.d.Obj, L[0])) return 0;
            var e = L[0].st!.e!;
            if (e.op != "cv" || e.T.c is not (1 or 2) || e.a[0]!.T.c == 5 || e.a[0]!.op == "c") return 0;
            long k = e.a[0]!.T.n;
            if (k is not (1 or 2 or 4) || e.T.n <= k || L[0].size != e.T.n) return 0;
            if (!any(U, n => n.T.n != 0 && Py.abs(n.T.n) <= k)) return 0;
            var big = U.Where(n => n.T.n == 0 || Py.abs(n.T.n) > k).ToLst();
            if (any(U, n => n.T.n != 0 && Py.abs(n.T.n) <= k && whole.Has(new Id(n)))) return 0;
            return Py.on(big) && all(big, n => n.T.n == e.T.n && whole.Has(new Id(n)) && all(n.d ?? [], d => ReferenceEquals(d, L[0]))) ? k : 0;
        }

        /// <summary>the constant that every definition reaching this read puts into the register, None = something else can be in it</summary>
        // rclow.py:3592
        public static long? constheld(rclow.N n) {
            var v = set((n.d ?? []).Where(d => d is not null).Select(d => d.st is not null && ReferenceEquals(d.st.d.Obj, d) && d.st.e!.op == "c" ? d.st.e.x : default));
            return v.Count == 1 && v.Pop() is { IsNone: false } x ? (long)x : null;
        }

        /// <summary>`cmovcc r32, s32` writes 4 bytes for a variable of 1 byte as well (there is no 1-byte form): the source register holds a
        /// constant or a value of n bytes, so nothing speaks for 4</summary>
        // rclow.py:3598
        public static bool moved1(rclow.Def d, long n) {
            var e = d.st is not null && ReferenceEquals(d.st.d.Obj, d) ? d.st.e : null;
            return e is not null && e.op == "r" && Py.on(e.d) && e.T.n == 4 && all(e.d!,
                x => x.st is not null && ReferenceEquals(x.st.d.Obj, x) && (x.st.e!.op == "c" || x.size <= n ||
                                                                            x.st.e.op == "cv" && x.st.e.T.c == 2 && 0 < x.st.e.a[0]!.T.n && x.st.e.a[0]!.T.n <= n));
        }

        /// <summary>cmov2: `mov r32, C; ..; movzx s32, b; cmovcc r32, s32` with only the low byte read later is `c ? b : C` of 1 byte.
        /// QuesTryCMovPattern 100468b0 (l.81-104) makes a 1-byte question with registers of 4 bytes: an arm that is a constant becomes a plain
        /// 4-byte move, any other arm a `movzx`.  So a constant in the full register is no sign of a wider variable when a conditional move
        /// brings a byte into it</summary>
        public static bool byted(rclow.Def d, long n) => n == 1 && moved1(d, n) && any(d.st!.e!.d!, x => x.st!.e!.op != "c");

        /// <summary>one size per web; reads of another size become conversions</summary>
        // rclow.py:3606
        public void widths() {
            static bool own(Def d) => d.st is not null && ReferenceEquals(d.st.d.Obj, d);
            bytes1 = mixs = 0;
            var dem = demand();
            var uses = W.ToDict(w => w, w => new Lst<N>());
            Set<Id> whole = new(order.SelectMany(i => B[i].S).Where(s => s.kind == "def" && s.e is not null && s.e.op == "r").Select(s => new Id(s.e!)));      // `mov B, A` as it stands
            sexts = sx4s = 0;
            Set<Id> cmps = new(order.SelectMany(i => B[i].S).SelectMany(q => q.nodes()).Where(n => n.op == "fl" && n.a.Count == 2 && any(n.a, x => x is not null && x.op == "c")).SelectMany(n => n.a).Where(n => n is not null && n.op == "r").Select(n => new Id(n!)));
            Set<Id> wide = [];                                         // registers compared in 8 bytes with a constant
            foreach (long i in on("cmp8") ? order : [])
                foreach (var s in B[i].S)
                    if (s.kind == "def" && s.e is not null && s.e.op == "fl" && s.e.T.n == 8 && s.e.T.c != 5) {
                        var a = s.e.a;
                        foreach (var (k, n) in enumerate(a)) {
                            var o = a.Count == 2 ? a[1 - k] : null;
                            if (n!.op == "r" && Py.on(n.d) && (o is null || o.op == "c" || o.op == "r" && Py.on(o.d) && constheld(o) is not null)) wide.Add(new Id(n));
                        }
                    }
            foreach (long i in order)
                foreach (var s in B[i].S)
                    foreach (var n in s.nodes())
                        if (n.op == "r") {
                            if (Py.on(n.d)) uses[webof[n.d!.First().id]].Add(n);
                            else (n.op, n.x, n.T) = ("c", 0, (0, max(n.T.n, 4)));                                                // never written: any value will do
                        }
            var xm = set(W.Items.Where(q => any(q.v, d => str(d.loc).StartsWith("xmm"))).Select(q => q.k));
            // floating point: the kind comes from the operation that makes the value, through register copies
            Dict<long, Ty> kind = new();
            foreach (var (w, L) in W.Items)
                foreach (var d in L)
                    if (d.entry is not null && @params[d.entry.Value].Item2 is (5, long) p) kind[w] = p;
            foreach (var (w, c) in vwebs.Items) kind[w] = ((long)c, 16);
            Dict<long, Lst<long>> into = new();                        // web -> webs that take it over whole
            foreach (long i in order)
                foreach (var s in B[i].S)
                    if (s.kind == "def" && s.e!.op == "r" && s.e.T.n == 16 && Py.on(s.e.d) && str(s.dd.loc).StartsWith("xmm"))
                        into.SetDefault(webof[s.e.d!.First().id], () => []).Add(webof[s.dd.id]);
            foreach (long _ in range(8)) {
                bool ch = false;
                foreach (var (w, L) in W.Items) {
                    if (kind.Has(w) || any(L, d => d.loc == "fl")) continue;
                    bool found = false; Ty? t;
                    foreach (var d in L) {
                        var e = d.st?.e;
                        if (e is null || ReferenceEquals(d.st!.altd, d)) continue;
                        t = e.op == "r" && e.T.n == 16 ? kind.TryGet(webof[e.d!.First().id], out var z) ? z : null :
                            e.T.c == 5 && e.T.n != 0 ? e.T : e.op == "m" && e.T.c == 12 ? e.T : null;
                        if (t is not null) {
                            (kind[w], ch) = (t.Value, true);
                            found = true;
                            break;
                        }
                    }
                    if (!found) {
                        t = xm.Has(w) ? next(uses[w].Where(n => n.T.c == 5 && n.T.n != 0).Select(n => (Ty?)n.T), null) : null;
                        if (t is null && xm.Has(w)) t = next((into.Get(w) ?? []).Where(v => kind.Has(v)).Select(v => (Ty?)kind[v]), null);
                        if (t is null && xm.Has(w) && any(uses[w], n => n.T == (0, 8)) && all(L, d => str(d.loc).StartsWith("xmm"))) t = (5, 8);       // `movq r9, xmm3`: a double for a parameter behind `...`
                        if (xm.Has(w) && all(L, d => d.st is not null && d.st.e!.op == "bits")) t = (1, max(L.Select(d => d.size)));      // an integer on its way to a conversion
                        if (t is not null) (kind[w], ch) = (t.Value, true);
                    }
                }
                if (!ch) break;
            }
            // floats of unknown width: `xorps` and the value of the function make a scalar; the kind follows the whole copies both ways
            var open = on("fcopy") ? W.Keys.Where(w => xm.Has(w) && !kind.Has(w) && !any(W[w], d => d.loc == "fl")).ToLst() : [];
            var seeds = new Stack<long>(open.Where(w => any(uses[w], n => n.T == (5, 0)) || any(W[w], d => own(d) && d.st!.e!.op == "f" && d.st.e.T.n == 0)));
            var group = new Dict<long, Lst<long>>();
            foreach (var (a, V) in into.Items) foreach (long v in V) { group.SetDefault(a, () => []).Add(v); group.SetDefault(v, () => []).Add(a); }
            while (seeds.Count > 0) {
                long w = seeds.Pop();
                if (kind.Has(w)) continue;
                kind[w] = (5, 4);
                foreach (long v in group.Get(w) ?? []) if (open.Contains(v) && !kind.Has(v)) seeds.Push(v);
            }
            this.kind = new(kind.Items.Select(q => (q.k, ((long, long))q.v)));
            // a float whose width only its register tells: the value of the function, an argument for a function of unknown prototype.  Null = the width is known from elsewhere
            Action<Ty>? handed(N n) {
                foreach (var s in sts()) {
                    if (s.kind == "ret" && ReferenceEquals(s.e, n)) return dec.own_ret == new Tup("?") ? t => ret = t : null;
                    foreach (var c in s.nodes())
                        if (c.op == "call" && c.a.IndexOf(n) is >= 0 and var i && c.a.Count - i <= c.call.ts.Count) return t => c.call.ts[c.call.ts.Count - (c.a.Count - i)] = t;
                }
                return null;
            }
            bool @long = any(order.SelectMany(i => B[i].S), s => s.kind == "ret" && s.e is not null && s.e.op == "r" && s.e.T.n == 0 &&
                any(s.e.d!, d => d.size == 8 && own(d) && d.st!.e!.op != "call"));                                             // a call's value returned beside it is as long: no extension
            foreach (var (w, L) in W.Items) {
                var U = uses[w];
                if (any(L, d => d.loc == "fl")) {
                    (size[w], cls[w]) = (1, 0);
                    foreach (var n in U) n.x = w;
                    continue;
                }
                if (kind.Has(w) || xm.Has(w)) {
                    var t = kind.Get(w, any(U, n => n.T == (5, 0)) ? (5, 4) : (12, 16));
                    (size[w], cls[w]) = (t.n, t.c);
                    foreach (var d in L)
                        if (own(d) && d.st!.e!.op == "f" && d.st.e.T.n == 0) d.st.e.T = t.c == 5 ? t : (5, 4);
                    foreach (var n in U) {
                        n.x = w;
                        if (n.T == (5, 0) && t.c == 5) (n.T, ret) = (t, t);          // the value of the function: see floats
                        else if (n.T.n == 16 || n.T == t) n.T = t;
                        else if (n.T.n == t.n) n.T = t;                // integer view of a float (movd): see bits
                        else if (n.T.c == 5 && t.c == 5 && handed(n) is { } ty) { n.T = t; ty(t); }
                        else if (t.c == 5 && n.T.c != 5 && n.T.n < t.n && all(L, d => d.loc.IsTup))        // the low part of a float in a cell of the frame: `(byte)u.i` behind `u.f = x`
                            n.set(new N("cv", [new N("r", null, t, w) { d = n.d }], n.T));
                        else if (t == (12, 16) && n.T.c == 5 && n.T.n is 4 or 8) { var r0 = new N("r", null, t, w) { d = n.d }; n.set(new N("in", [n.T.n == 4 ? r0 : new N("in", [r0], (13, 16), "_mm_castps_pd")], n.T, n.T.n == 4 ? "_mm_cvtss_f32" : "_mm_cvtsd_f64")); }       // a lane of a vector read as a number
                        else throw new rcfn.Unsupported($"float register read as {n.T}, holds {t}{(env("RC_SAY") is null ? "" : $": made at {string.Join(" ", L.Select(d => d.st is null ? "entry" : Py.x(ins[d.st.k].addr) + " " + ins[d.st.k].mn))}, read in {string.Join(" ", sts().Where(q => any(q.nodes(), z => ReferenceEquals(z, n))).Select(q => Py.x(ins[q.k].addr) + " " + ins[q.k].mn))}")}");
                    }
                    continue;
                }
                Lst<long> df = new(L.Where(d => own(d) && d.st!.e!.op != "call").Select(d => d.size));
                if (Py.on(df) && all(L.Where(d => d.st is not null), d => d.st!.e!.op is "c" or "call") && any(U, n => n.T.n == 8))
                    df = [8];                                          // a constant that clears the upper half as well
                if (Py.on(df) && dem[w] is 1 or 2 && dem[w] < max(df) && all(L, d => d.entry is null) &&
                    (min(df) <= dem[w] || opts.Get("byte") != "0" && all(L, d => copies1(d, dem[w])) ||
                     on("cmov1") && any(L, d => copies1(d, dem[w])) && all(L, d => copies1(d, dem[w]) || moved1(d, dem[w])) ||
                     on("cmov2") && any(L, d => byted(d, dem[w])) && all(L, d => copies1(d, dem[w]) || moved1(d, dem[w]) || own(d) && d.st!.e!.op == "c"))) {
                    bytes1 += min(df) > dem[w] ? 1 : 0;
                    df = [dem[w]];
                    foreach (var n in on("cshare") ? U : [])
                        if (n.T.n > dem[w] && constheld(n) is not null) (n.op, n.x, n.T, n.d) = ("c", constheld(n), (n.T.c, n.T.n), null);
                    U = new(U.Where(n => n.op == "r"));
                }
                if (Py.on(df) && dem[w] == 4 && min(df) == 8 && U.Count > 1 && on("dem4") &&
                    all(L, d => own(d) && d.st!.e!.op == "b" && (d.st.e.x == SHR || d.st.e.x == SUB || d.st.e.x == ADD || d.st.e.x == MUL || d.st.e.x == DIV || d.st.e.x == AND) &&
                        d.st.e.T.c != 5)) {
                    mixs += 1;
                    df = [4];                                          // (u4)((p - q) >> 3): made in 8 bytes, every reader takes the low 4
                }
                Lst<(long, long)?> pt = new(L.Where(d => d.entry is not null).Select(d => @params[d.entry!.Value].Item2));
                Lst<long> un = new(U.Where(n => n.T.n > 0).Select(n => n.T.n));
                long n0;
                if (Py.on(pt) && pt[0] is (long, long) p0) n0 = max(new Lst<long> { p0.Item2 } + df);
                else if (Py.on(df)) n0 = max(df);
                else n0 = Py.on(un) ? max(un) : @long && any(U, n => n.T.n == 0) ? 8 : 4;
                if (any(L, d => own(d) && d.st!.e!.op == "call") && Py.on(df)) n0 = max(df);
                if (n0 == 4 && Py.on(df) && !Py.on(pt) && any(U, n => wide.Has(new Id(n)))) {
                    // `cmp r64, imm` / `test r64, r64` of a value made in 4 bytes: a conversion at the compare would have been dropped
                    // (the compare has 4 bytes then), so the variable itself has 8
                    n0 = 8;
                    mixs += 1;
                }
                long kw = 0;
                if (!Py.on(pt) && n0 == max(df.Count > 0 ? df : [0])) {
                    if (on("sext") && (kw = widened(L, U, whole)) > 0) sexts += 1;
                    else if (on("sx4") && (kw = narrowed(L, U, whole, cmps)) > 0) { sx4s += 1; if (env("SX_SAY") == "1") print("sx4", w, Py.x(ins[L[0].st!.k].addr), " ".Join(U.Select(n => n.T.n + ":" + (whole.Has(new Id(n)) ? "w" : "") + (cmps.Has(new Id(n)) ? "c" : "")))); }
                }
                if (kw > 0) {
                    var x = L[0].st!.e!;
                    n0 = kw;
                    (L[0].st!.e, L[0].size) = (x.a[0], kw);
                    foreach (var n in U)
                        if (n.T.n > kw) {
                            var r = new N("r", null, (x.T.c, kw), w);
                            r.d = n.d;
                            (n.op, n.a, n.x, n.d, n.T) = ("cv", [r], default, null, (x.T.c, n.T.n));
                        }
                    U = new(U.Where(n => n.op == "r"));
                }
                if (n0 == 8 && !Py.on(pt) && minOr(df, 8) == 4 && on("mixw") && mixed(L, U)) {
                    n0 = 4;
                    mixs += 1;
                    foreach (var d in L)
                        if (own(d) && d.size == 8) (d.st!.e, d.size) = (d.st.e!.a[0], 4);
                    foreach (var n in U)
                        if (n.T.n == 8) {
                            var r = new N("r", null, (1, 4), w);
                            r.d = n.d;
                            (n.op, n.a, n.x, n.d, n.T) = ("cv", [r], default, null, (1, 8));
                        }
                    U = new(U.Where(n => n.op == "r"));
                }
                (size[w], cls[w]) = (n0, 0);
                foreach (var d in L) {
                    if (!own(d)) continue;
                    var e = d.st!.e!;
                    if (e.op == "c") {
                        Int v = e.T.n >= n0 ? (Int)e.x : (Int)e.x & Py.mask(8 * e.T.n);
                        d.st.e = new N("c", null, (0, n0), sx(v, n0));
                    } else if (e.op == "call") e.T = (e.T.c, n0);
                    else if (d.size < n0) d.st.e = cv((2, n0), e);
                    else if (d.size > n0) d.st.e = new N("cv", [e], (0, n0));
                }
                foreach (var n in U) {
                    n.x = w;
                    long m = n.T.n;
                    if (m == -4) {                                     // shift count
                        m = min(4, n0);
                        n.T = (n.T.c, m);
                    } else if (m == 0) {
                        n.T = (n.T.c, n0);
                        continue;
                    }
                    if (m != n0) {
                        var r = new N("r", null, (n.T.c, n0), w);
                        r.d = n.d;
                        (n.op, n.a, n.x, n.d) = ("cv", [r], default, null);
                        if (m > n0) n.T = (2, m);
                    }
                }
            }
            Lst<St> R = new(order.SelectMany(i => B[i].S).Where(s => s.kind == "ret" && s.e is not null && s.e.op == "r"));
            if (dec.own_ret == new Tup("?") && R.Count > 1 && all(R, s => s.e!.T.c is not (5 or 12 or 13 or 14))) {
                long n0 = max(R.Select(s => size[s.e!.i]));
                foreach (var s in R) {                                 // one return type: a narrower value stands in a clean register
                    long w = s.e!.i;
                    var D = W.Get(w) ?? [];
                    if (size[w] < n0 && opts.Get("cret") != "0" && any(D, d => d.st is not null && d.st.e!.op == "call") &&
                        all(D, d => own(d) && d.st!.e!.op is "call" or "c") &&
                        all(uses[w], n => any(R, t => ReferenceEquals(n, t.e)))) {
                        foreach (var d in D) {                         // a narrower call would need an extension of its own behind it
                            var e = d.st!.e!;
                            if (e.op == "c") d.st.e = new N("c", null, (0, n0), sx((Int)e.x & Py.mask(8 * size[w]), n0));
                            else e.T = (e.T.c, n0);
                        }
                        size[w] = n0;
                        foreach (var n in uses[w]) n.T = (n.T.c, n0);
                    }
                    if (size[w] < n0) s.e = new N("cv", [s.e], (2, n0));
                }
            }
            foreach (long i in order) {
                foreach (var s in B[i].S) {
                    if (s.kind == "def") {
                        (s.d, s.x) = (webof[s.dd.id], default);
                        if (s.altd is Def q) s.alt = webof[q.id];
                    }
                    foreach (var t in s.trees()) tidy(t);
                }
                B[i].S = new(B[i].S.Where(s => !(s.kind == "def" && s.alt.IsNone && s.e!.op == "r" && s.e.x == s.d && s.e.T.n == size[s.dw])));
            }
            foreach (long i in order)
                foreach (var s in B[i].S)                              // a call's value: integer or floating point
                    if (s.kind == "def" && s.e!.op == "call" && !s.alt.IsNone) {
                        if (Py.on(uses[(long)s.alt]) && !Py.on(uses[s.dw])) {
                            s.d = s.alt;
                            s.e.T = (cls[s.dw], size[s.dw]);
                        }
                        s.alt = default;
                    }
            defs_of = new();
        }

        // rclow.py:3804
        public static void tidy(rclow.N t) {
            foreach (var c in t.a)
                if (c is not null) tidy(c);
            var n = simp(t);
            if (!ReferenceEquals(n, t)) t.set(n);
        }

        // ---- copies, constants, values with one reader
        // rclow.py:3813
        public void scan() {
            (use, dfn) = (new(), new()); var V = new List<N>();
            foreach (long i in order) {
                var S = B[i].S; for (int p = 0; p < S.Count; p++) {
                    var s = S[p]; if (s.kind == "def") dfn.SetDefault(s.dw, () => []).Add((i, p, s));
                    V.Clear(); s.into(V); foreach (var n in V)
                        if (n.op == "r") use.SetDefault(n.i, () => []).Add((i, p, s, n));
                }
            }
        }

        // rclow.py:3824
        public static bool effect(rclow.N e) {
            if (e.op is "call" or "vol" || e.op == "in" && any(SIDE, q => e.s.StartsWith(q, StringComparison.Ordinal))) return true; for (int i = 0; i < e.a.Count; i++) if (e.a[i] is { } c && effect(c)) return true; return false;
        }

        /// <summary>statements nothing depends on</summary>
        // rclow.py:3827
        public bool dead() {
            Set<long> live = []; Lst<St> todo = [];
            foreach (long i in order)
                foreach (var s in B[i].S)
                    if (s.kind != "def" || effect(s.e!)) todo.Add(s);
            long no = stamp(); foreach (var s in todo) s.mark = no; var V = new List<N>();           // marked: something depends on it
            while (Py.on(todo)) {
                var s = todo.Pop(); V.Clear(); s.into(V);
                foreach (var n in V)
                    if (n.op == "r" && !live.Has(n.i)) {
                        live.Add(n.i);
                        foreach (var (_, _, q) in dfn.Get(n.i) ?? [])
                            if (q.mark != no) {
                                q.mark = no;
                                todo.Add(q);
                            }
                    }
            }
            bool ch = false;
            foreach (long i in order) {
                var b = B[i];
                Lst<St> L = [];
                foreach (var s in b.S)
                    if (s.kind == "def" && !live.Has(s.dw) && effect(s.e!)) {
                        if (s.e!.op == "call") s.e.T = (8, 0);
                        L.Add(new St("eff", default, s.e, s.k));
                        ch = true;
                    } else if (s.kind == "def" && s.mark != no) {
                        ch = true;
                        if (s.e!.op == "m" && !Py.on(fn.sw_ins)) notes.Add($"dead load at {s.k}");
                    } else L.Add(s);
                b.S = L;
            }
            return ch;
        }

        /// <summary>copies and constants put through to the readers</summary>
        // rclow.py:3900
        public bool through() {
            foreach (var (w, D) in dfn.Items) {
                if (D.Count != 1 || pweb.Contains(w) || own1.Contains(w)) continue;
                var s = D[0].Item3;
                var U = use.Get(w) ?? [];
                var e = s.e!;
                if (!Py.on(U)) continue;
                if (PLAIN.Contains(e.op) || e.op == "m" && e.a.Count == 2 && e.a[0] is null && e.a[1] is null && e.T.n == 8 && iat(e.mem.va)) { }
                else if (e.op == "r" && e.x != w) {
                    var v = dfn.Get(e.i) ?? [];
                    if (v.Count + (pweb.Contains(e.i) ? 1 : 0) > 1 || inloop(D[0].Item1)) {
                        var ok = reaching([s], v.Select(q => q.Item3));
                        if (!all(U, u => ok.Has((u.Item1, u.Item2)))) continue;
                    }
                } else continue;
                foreach (var (_, _, q, n) in U) {
                    long c = n.T.c;
                    n.set(e.copy());
                    if (c is 1 or 2 && n.op == "r" && (n.T.c == 0 || n.T.n < 4 && n.T.c != c && on("bsign")))
                        n.T = (c, n.T.n);                              // the reader shows the signedness (movzx: a copy of 1 or 2 bytes)
                }
                drop(s);
                foreach (var (_, _, q, _) in U)
                    foreach (var t in q.trees()) tidy(t);
                return true;
            }
            return false;
        }

        /// <summary>variables that only ever hold one part of a thread-local address, set to it or to each other (put away in the frame and
        /// taken back)</summary>
        // rclow.py:3933
        public bool steady() {
            if (!any(dfn.Values, D => any(D, d => d.Item3.e!.op is "tlsarr" or "tlsidx" or "tlsblk"))) return false;
            Dict<long, long> up = new();

            long top(long w) {
                while (up.Get(w, w) != w) w = up[w];
                return w;
            }
            foreach (var (w, D) in dfn.Items)
                foreach (var (_, _, s) in D)
                    if (s.e!.op == "r") {
                        long h = top(s.e.i);
                        up[top(w)] = h;
                    }
            Dict<long, Dict<string, N>> G = new();
            foreach (var (w, D) in dfn.Items)
                foreach (var (_, _, s) in D)
                    if (s.e!.op != "r") G.SetDefault(top(w), () => new())[repr(s.e)] = s.e;
            var gone = set(pweb.Select(w => top(w)));
            foreach (long w in list(dfn.Keys)) {
                Lst<N> V = new((G.Get(top(w)) ?? new()).Values);
                if (V.Count == 1 && V[0].op is "tlsarr" or "tlsidx" or "tlsblk" && !gone.Has(top(w)) && Py.on(use.Get(w))) {
                    foreach (var (_, _, _, n) in use[w]) n.set(V[0].copy());
                    foreach (var (_, _, q, _) in use[w])
                        foreach (var t in q.trees()) tidy(t);
                    return true;
                }
            }
            return false;
        }

        /// <summary>a constant is put through to a reader when every way to it sets the variable to the same constant.  For floats and zero vectors too (option cfl, "0" off): a source variable that only ever holds one constant is
        /// gone after the optimizer, so a register that is loaded with the same literal in several places (in front of a loop, again behind a call) is the allocator's: GrgIdentifyCandidates 100de7e0 makes the operand
        /// in constant memory a candidate of its own, Enterloads puts its loads where the register is free; GrgAvoidFpConstantLoads 1016ad10 looks at what stays a load</summary>
        // rclow.py:3963; probe: 0x14091ca40 (0.01 loaded in front of the loop and again behind the call)
        public bool consts() {
            bool ch = false, cfl = opts.Get("cfl") != "0"; bool constant(N e) => e.op is "c" or "ga" or "fn" || cfl && (e.op == "f" || e.op == "in" && e.a.Count == 0 && e.s.StartsWith("_mm_setzero", StringComparison.Ordinal));
            foreach (var (w, D) in dfn.Items) {
                if (D.Count < 2 && !pweb.Contains(w)) continue;
                Dict<string, Lst<St>> G = new();
                foreach (var (_, _, s) in D)
                    if (constant(s.e!)) G.SetDefault(repr(s.e), () => []).Add(s);
                foreach (var L in G.Values) {
                    var ok = reaching(L, D.Select(q => q.Item3)); if (L.Count == 1 && !waitwebs.Contains(w) && plainagain(L[0], ok)) waitwebs.Add(w);
                    foreach (var (i, p, s, n) in use.Get(w) ?? []) {
                        if (s.kind is "def" or "ret" && s.e!.op == "cv" && ReferenceEquals(s.e.a[0], n) && B[i].S[-1].kind == "ret" && any(use[w],
                            u => u.Item1 != i && B[u.Item1].S[-1].kind == "ret" && repr(u.Item3.e) == repr(s.e)))
                            continue;                                  // a known constant is never converted: this is the copy of a shared return
                        if (ok.Has((i, p)) && n.op == "r") {
                            n.set(L[0].e!.copy());
                            foreach (var t in s.trees()) tidy(t);
                            ch = true;
                        }
                    }
                }
            }
            return ch;
        }

        /// <summary>is the constant of definition s written as a number somewhere although its register still holds it (ok: the places it reaches alone)?  With ONE definition that every later place knows, CleanSsaMdSubstConst 1013f7e0
        /// puts the register into every `mov` and `cmp` unless PpSsaMdSubstWorthIt 10081ba0 finds it not worth it: so, as a rule, the variable did not get its constant there.  The refused case is not tested for.
        /// Not for a definition of 1 or 2 bytes: the whole register is then a merge (0x52a) of the part and the old rest, and a merge has no value number (CleanSsaMdUpdateSets 100675b0)</summary>
        bool plainagain(St s, Held ok) {
            if (s.e is not { op: "c" } e || ins[s.k].ops.Count == 0 || ins[s.k].ops[0].k != "r") return false; long c = e.i, wide = ins[s.k].ops[0].w / 8; if (wide < 4) return false;
            foreach (long i in order) foreach (var (p, q) in enumerate(B[i].S)) {
                if (!ok.Has((i, p)) || q.k < 0 || q.k >= ins.Count || ReferenceEquals(q, s)) continue; var x = ins[q.k]; if (x.mn is not ("mov" or "cmp") || x.ops.Count != 2 || x.ops[1].k != "i") continue; long n = x.ops[0].w / 8;
                if (n > wide && !(n == 8 && wide == 4 && c >= 0)) continue; long mask = n >= 8 ? -1 : (1L << (int)(8 * n)) - 1; if ((x.ops[1].val & mask) == (c & mask)) return true;
            }
            return false;
        }

        /// <summary>an access at a variable that is itself a sum with an index: the compiler put the sum into the access</summary>
        // rclow.py:3987
        public bool readdress() {
            bool ch = false;
            foreach (var (w, D) in list(dfn.Items)) {
                if (D.Count != 1 || pweb.Contains(w) || D[0].Item3.e!.op != "ea" || D[0].Item3.e!.a[1] is null || Py.on(D[0].Item3.e!.mem.va) ||
                    D[0].Item3.e!.mem.so is not null) continue;
                var s = D[0].Item3;
                var e = s.e!;
                var rg = set(e.walk().Where(n => n.op == "r").Select(n => n.i));
                if (any(e.walk(), n => n.op is not ("r" or "ea" or "b" or "cv" or "c"))) continue;
                var ok = reaching([s], rg.SelectMany(r => dfn.Get(r) ?? []).Select(q => q.Item3));
                foreach (long i in order)
                    foreach (var (p, q) in enumerate(B[i].S)) {
                        if (ReferenceEquals(q, s) || !ok.Has((i, p))) continue;
                        foreach (var n in q.nodes())
                            if (n.op == "m" && n.a[1] is not null && n.mem.s == e.mem.s && !Py.on(n.mem.va) && n.mem.so is null &&
                                repr(n.a[0]) == repr(e.a[0]) && repr(n.a[1]) == repr(e.a[1])) {
                                (n.a, n.x) = ([new N("r", null, e.T, w), null], new Mem(0, n.mem.d - e.mem.d, null, null));
                                ch = true;
                            }
                    }
            }
            return ch;
        }

        /// <summary>a value copied into a variable as soon as it is made: whoever reads the value while the two are equal reads
        /// the variable (the compiler goes the other way: a copy is put through to the register it came from)</summary>
        // rclow.py:4012
        readonly Set<(long, long)> wentback = []; static readonly bool TURN = env("RC_BACKTURN") != "0";
        public bool back() {
            Dict<Set<long>, Lst<St>> P_ = new();
            foreach (var (w, D) in dfn.Items)
                foreach (var (_, _, s) in D)
                    if (s.e!.op == "r" && s.e.x != w && size.Opt(w) == size.Opt(s.e.i)) P_.SetDefault([w, s.e.i], () => []).Add(s);
            foreach (var (pr, G) in P_.Items)
                foreach (long R in sorted(pr)) {
                    long W = next(pr.Where(x => x != R));
                    if (own1.Contains(W) || wentback.Has((W, R)) && TURN) continue;   // the copy has readers of its own (rest()); two variables copied to each other both ways: not back again
                    var gen = set(G.Select(s => new Id(s)));
                    Lst<(long, long, St, N)> U = new((use.Get(R) ?? []).Where(u => !gen.Has(new Id(u.Item3))));
                    if (pweb.Contains(R) || !Py.on(U) || !any(G, s => s.d == W)) continue;
                    var ok = reaching(G, pr.SelectMany(x => dfn.Get(x) ?? []).Select(q => q.Item3));
                    if (!all(U, u => ok.Has((u.Item1, u.Item2)))) continue;
                    foreach (var (_, _, _, n) in U) n.x = W;
                    wentback.Add((R, W)); apart(R, G);
                    return true;
                }
            return false;
        }

        /// <summary>R is read by the copies G alone: every copy with a definition in front of it gets a variable of its own</summary>
        // rclow.py:4037
        public void apart(long R, Lst<rclow.St> G) {
            foreach (long i in order) {
                St? d = null; bool own = false; foreach (var s in B[i].S) if (s.kind == "def" && s.d == R) { own = true; break; } if (!own) continue;
                foreach (var s in B[i].S)
                    if (G.Contains(s) && s.e!.op == "r" && s.e.x == R && d is not null && (dfn.Get(R)?.Count ?? 0) > 1) {
                        long w = max(size.Keys) + 1;
                        foreach (var t in new[] { size, cls, xmm })
                            if (t.Has(R)) t[w] = t[R];
                        if (kind.Has(R)) kind[w] = kind[R];
                        if (ptr is not null && ptr.Has(R)) ptr.Add(w);
                        d.d = w;
                        s.e.x = w;
                        d = null;
                    } else if (s.kind == "def" && s.d == R) d = s;
                    else if (any(s.nodes(), n => n.op == "r" && n.x == R)) d = null;
            }
        }

        // rclow.py:4056
        public bool inloop(long i) {
            if (!_loop.Has(i)) {
                Set<long> seen = []; var todo = B[i].succ.Copy();
                while (Py.on(todo)) {
                    long j = todo.Pop();
                    if (!seen.Has(j)) {
                        seen.Add(j);
                        todo.Extend(B[j].succ);
                    }
                }
                _loop[i] = seen.Has(i);
            }
            return _loop[i];
        }

        // rclow.py:4067
        public void drop(rclow.St s) {
            foreach (long i in order) {
                var L = B[i].S;
                foreach (long p in range(L.Count))
                    if (ReferenceEquals(L[p], s)) {
                        L.Del(p);
                        return;
                    }
            }
        }

        /// <summary>rv: number of the parameter that is the hidden pointer to an object the function returns by value (a0 of a free
        /// function, a1 of a member function): every way returns it, nothing sets it and something is stored through it.  The
        /// compiler knows that object like one of its own: a store through the pointer hits nothing that is read through a
        /// parameter, through a global or, as long as its address goes nowhere else, through any other pointer (probe a7.cpp).
        /// rvsure: the debug record says so.  Without a record the bytes do not say it: the axis `rv` tries it, and `slotof` has the rule
        /// for the loads and stores</summary>
        // rclow.py:4075
        public void hidden() {
            (rv, rvsure, rvout) = (null, false, false);
            if (result() is not long k) return;
            var P = dec.@params; long w = pweb[k];
            rvsure = dec.own_hidden && k < P.Count && P[k][2] == "result";
            if (!rvsure && opts.Get("rv", "") != "1") return;          // (a constructor or operator= returns `this` the same way)
            rv = k;
            long n = 0, m = 0;
            foreach (long i in order)
                foreach (var s in B[i].S) {
                    if (s.kind == "ret" || s.kind == "def" && s.e!.op == "r") continue;
                    n += sum(s.nodes().Select(q => root(q) == w));
                    m += sum(s.nodes().Select(q => q.op == "m" && root(q.a[0]) == w));
                }
            rvout = n > m;
        }
    }
}
